using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using OpenVJ.Core.Midi;

namespace OpenVJ.Platform.Win.Midi;

/// <summary>
/// WinMM MIDI input for the modulation path (spec §12.5, §12.6): one device is opened with
/// <c>midiInOpen</c> in <c>CALLBACK_FUNCTION</c> mode, WinMM's own callback thread parses the packed status byte and
/// publishes one <see cref="MidiMessage"/> into a preallocated ring, and the render thread drains that ring at the
/// frame boundary. The callback only writes and returns: it never allocates, never throws and never blocks.
/// <para>
/// Degrade, never fail: no device, no matching port name or a failed open is logged once and leaves
/// <see cref="IsRunning"/> false, so every MIDI route reads "not seen" and the show keeps running.
/// </para>
/// <para>
/// No thread of its own, unlike the WASAPI source: WinMM needs no apartment and no message pump, it delivers
/// callbacks on a thread it owns for the device, and <c>midiInReset</c>/<c>midiInClose</c> tear that delivery down —
/// so there is no callback thread of ours to join.
/// </para>
/// <para>
/// ponytail: WinMM is the Win10 path (spec §12.5). Windows MIDI Services/UMP is the Win11 upgrade and implements
/// <see cref="IMidiIn"/> behind this same contract; the ring and the message model below do not change.
/// </para>
/// </summary>
public sealed partial class WinMmMidiSource : IMidiIn
{
    /// <summary>CALLBACK_FUNCTION: <c>dwCallback</c> is a function pointer, not a window or an event handle.</summary>
    private const uint CallbackFunction = 0x00030000;

    /// <summary>MIM_DATA: one short channel message, packed into <c>dwParam1</c>.</summary>
    private const uint MessageData = 0x03C3;

    /// <summary>MIM_MOREDATA: the same payload, delivered instead of buffered when a callback runs late.</summary>
    private const uint MessageMoreData = 0x03CC;

    /// <summary>MMSYSERR_NOERROR: every WinMM entry below reports success as zero.</summary>
    private const uint NoError = 0;

    /// <summary>MAXPNAMELEN: the WCHAR name field of <see cref="MidiInCaps"/>.</summary>
    private const int MaxPortNameLength = 32;

    // Power of two, so the ring index is a mask. Sized for a burst of a few hundred events between two frames; the
    // producer drops the newest message rather than overwriting history the frame has not read yet.
    private const int RingCapacity = 256;
    private const long RingMask = RingCapacity - 1;

    private readonly MidiMessage[] _ring = new MidiMessage[RingCapacity];
    private readonly TimeProvider _time;
    private readonly double _nanosecondsPerTick;
    private readonly long _origin;

    // Producer side (WinMM's callback thread): the count is read and advanced on that one thread only, and the
    // fence on both ends publishes a written slot before the drain side counts it.
    private long _produced;

    // Consumer side (render thread) only.
    private long _consumed;

    private nint _handle;
    private GCHandle _instanceRoot;
    private volatile bool _running;
    private bool _disposed;

    /// <param name="time">Clock for the message timestamps; replaceable so a test can drive them.</param>
    public WinMmMidiSource(TimeProvider? time = null)
    {
        _time = time ?? TimeProvider.System;
        _origin = _time.GetTimestamp();

        // A degenerate clock frequency would divide by zero in the callback; fall back to one tick per nanosecond.
        long frequency = _time.TimestampFrequency;
        _nanosecondsPerTick = frequency > 0 ? 1_000_000_000.0 / frequency : 1.0;
    }

    /// <summary>
    /// [Query] True while a device is open and delivering. False also means "there was no usable port": the source
    /// degrades to silence instead of failing the start.
    /// </summary>
    public bool IsRunning => _running;

    /// <summary>
    /// [Query] Input port names in device order, which is the order <see cref="Start"/> matches against. Empty when
    /// WinMM reports no input device at all.
    /// </summary>
    public static IReadOnlyList<string> ListPorts()
    {
        uint count = MidiInGetNumDevs();
        if (count == 0)
            return Array.Empty<string>();

        int devices = (int)count;
        string[] names = new string[devices];
        for (uint deviceId = 0; deviceId < devices; deviceId++)
        {
            string name = ReadPortName(deviceId);
            names[deviceId] = name.Length > 0 ? name : $"(MIDI input {deviceId})";
        }

        return names;
    }

    /// <summary>
    /// [Command] Opens the first port whose name contains <paramref name="portName"/> (device 0 when it is null or
    /// empty) and starts delivery. Nothing here throws: a missing device, no matching name or a failed open is
    /// logged and leaves <see cref="IsRunning"/> false.
    /// </summary>
    public void Start(string? portName = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_handle != 0)
            return; // already open: a second start would leak the first device

        TryOpen(portName);
    }

    /// <summary>
    /// [Query] Copies the queued messages into <paramref name="destination"/> (see <see cref="IMidiIn"/>). The
    /// producer never laps the consumer, so a pending count above the ring capacity cannot occur; the clamp below is
    /// the belt to that brace.
    /// </summary>
    public int DrainMessages(Span<MidiMessage> destination)
    {
        if (destination.IsEmpty)
            return 0;

        long produced = Volatile.Read(ref _produced);
        long pending = produced - _consumed;
        if (pending <= 0)
            return 0;

        int count = (int)Math.Min(pending, destination.Length);
        for (int i = 0; i < count; i++)
            destination[i] = _ring[(int)((_consumed + i) & RingMask)];

        Volatile.Write(ref _consumed, _consumed + count);
        return count;
    }

    /// <summary>
    /// [Command] Stops and closes the device. The order is the documented one — stop delivery, flush the queued
    /// callbacks, close the device — and the instance root is released last, because a callback that still runs would
    /// otherwise resolve a freed handle.
    /// </summary>
    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _running = false;

        nint handle = _handle;
        _handle = 0;
        if (handle == 0)
            return; // never opened: no device and no root to release

        LogFailure(MidiInStop(handle), "stop");
        LogFailure(MidiInReset(handle), "reset");
        LogFailure(MidiInClose(handle), "close");

        if (_instanceRoot.IsAllocated)
            _instanceRoot.Free();
    }

    // [Command] Device pick and open, on the caller's thread. Every failure path frees what it took and returns
    // false instead of throwing: a MIDI controller is optional, the show is not.
    private unsafe void TryOpen(string? portName)
    {
        uint deviceCount = MidiInGetNumDevs();
        if (deviceCount == 0)
        {
            Trace.WriteLine("[midi] no input device is present; MIDI sources stay silent.");
            return;
        }

        if (!TryFindDevice(deviceCount, portName, out uint deviceId))
        {
            Trace.WriteLine($"[midi] no input port matches \"{portName}\"; MIDI sources stay silent.");
            return;
        }

        // The instance travels as dwInstance: the callback is a static root, so it needs the object to reach the
        // ring. A GCHandle is the only allocation on this path, and it happens once per start.
        GCHandle root = GCHandle.Alloc(this, GCHandleType.Normal);
        nint callback = (nint)(delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nint, void>)&OnMidiIn;
        uint opened = MidiInOpen(out nint handle, deviceId, callback, GCHandle.ToIntPtr(root), CallbackFunction);
        if (opened != NoError)
        {
            root.Free();
            Trace.WriteLine($"[midi] could not open device {deviceId} (MMRESULT {opened}); MIDI sources stay silent.");
            return;
        }

        // Published before the device can call back, so a message arriving during the start already finds its state.
        _handle = handle;
        _instanceRoot = root;
        uint started = MidiInStart(handle);
        if (started != NoError)
        {
            _handle = 0;
            _instanceRoot = default;
            LogFailure(MidiInReset(handle), "reset");
            LogFailure(MidiInClose(handle), "close");
            root.Free();
            Trace.WriteLine($"[midi] could not start device {deviceId} (MMRESULT {started}); MIDI sources stay silent.");
            return;
        }

        _running = true;
        Trace.WriteLine($"[midi] listening on \"{ReadPortName(deviceId)}\".");
    }

    // [Query] Device id of the first port whose name contains the requested text; device 0 when nothing is named.
    private static bool TryFindDevice(uint deviceCount, string? portName, out uint deviceId)
    {
        if (string.IsNullOrEmpty(portName))
        {
            deviceId = 0;
            return true;
        }

        for (uint candidate = 0; candidate < deviceCount; candidate++)
        {
            if (!ReadPortName(candidate).Contains(portName, StringComparison.OrdinalIgnoreCase))
                continue;

            deviceId = candidate;
            return true;
        }

        deviceId = 0;
        return false;
    }

    // [Query] MIDIINCAPSW name field, empty when the caps of that index cannot be read.
    private static unsafe string ReadPortName(uint deviceId)
    {
        MidiInCaps caps = default;
        uint result = MidiInGetDevCaps(deviceId, (nint)(&caps), (uint)sizeof(MidiInCaps));
        if (result != NoError)
            return string.Empty;

        // A local of an unmanaged type is already fixed, so its buffer address needs no fixed statement.
        char* name = caps.Name;
        return MemoryMarshal.CreateReadOnlySpanFromNullTerminated(name).ToString();
    }

    // [Command] The WinMM callback. Runs on WinMM's thread: it only parses and publishes, and a throw would unwind
    // into native code, so everything is caught here (§12.6: no allocation, no block, no exception).
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static void OnMidiIn(nint device, uint message, nint instance, nint data, nint timestamp)
    {
        try
        {
            if (message is not (MessageData or MessageMoreData))
                return;
            if (instance == 0)
                return;
            if (GCHandle.FromIntPtr(instance).Target is not WinMmMidiSource source)
                return;

            source.Publish((uint)data);
        }
        catch (Exception failure)
        {
            // A freed root or a torn message must never cross back into WinMM.
            Trace.WriteLine($"[midi] callback dropped a message: {failure.GetType().Name}: {failure.Message}");
        }
    }

    // [Command] Parses the packed status byte of one short message and publishes the mapped kinds. Runs on the
    // callback thread, so it touches nothing but the ring and the clock.
    private void Publish(uint packed)
    {
        byte status = (byte)packed;
        if (status < 0x80)
            return; // a system or realtime byte carries no channel voice data

        int command = status & 0xF0;
        int channel = status & 0x0F;
        int first = (int)((packed >> 8) & 0x7F);
        int second = (int)((packed >> 16) & 0x7F);
        long timestamp = TimestampNanoseconds();

        switch (command)
        {
            case 0x80:
                Enqueue(MidiKind.NoteOff, channel, first, 0, timestamp);
                return;
            case 0x90:
                // MIDI 1.0: a note-on at velocity 0 is a note-off, and every controller sends it that way.
                Enqueue(second == 0 ? MidiKind.NoteOff : MidiKind.NoteOn, channel, first, second, timestamp);
                return;
            case 0xB0:
                Enqueue(MidiKind.ControlChange, channel, first, second, timestamp);
                return;
            case 0xC0:
                Enqueue(MidiKind.ProgramChange, channel, first, first, timestamp);
                return;
            case 0xD0:
                Enqueue(MidiKind.ChannelPressure, channel, 0, first, timestamp);
                return;
            case 0xE0:
                Enqueue(MidiKind.PitchBend, channel, 0, first | (second << 7), timestamp);
                return;
            default:
                return; // poly key pressure and system messages are outside the mapped set
        }
    }

    // [Command] One slot, then the fence that publishes it. WinMM serializes callbacks for a device on one thread,
    // so the count needs no compare-and-swap; the volatile/interlocked pair is what the drain side must see.
    private void Enqueue(MidiKind kind, int channel, int number, int value, long timestamp)
    {
        long produced = Volatile.Read(ref _produced);
        if (produced - Volatile.Read(ref _consumed) >= RingCapacity)
            return; // the frame boundary is stalled: drop the newest event rather than overwrite unread ones

        _ring[(int)(produced & RingMask)] = new MidiMessage(timestamp, kind, channel, number, value);
        Interlocked.Increment(ref _produced);
    }

    // [Query] Monotone nanoseconds since construction, on the TimeProvider the source was given, so every adapter
    // publishes one time base (WinMM's own dwParam2 is a device-relative millisecond count).
    private long TimestampNanoseconds()
    {
        long ticks = _time.GetTimestamp() - _origin;
        if (ticks <= 0)
            return 0;

        return (long)(ticks * _nanosecondsPerTick);
    }

    private static void LogFailure(uint result, string operation)
    {
        if (result == NoError)
            return;

        Trace.WriteLine($"[midi] {operation} failed with MMRESULT {result}.");
    }

    // WinMM is the Win10 path and every entry is declared here rather than generated: midiInOpen's callback is an
    // untyped DWORD_PTR (mmeapi.h has no function-pointer typedef), so there is no generated shape to call it
    // through, and the open flags, the caps layout and the callback convention belong next to each other. Same
    // precedent as the hand-declared CoCreateInstance in WasapiLoopbackSource.
    [LibraryImport("winmm.dll", EntryPoint = "midiInGetNumDevs")]
    private static partial uint MidiInGetNumDevs();

    [LibraryImport("winmm.dll", EntryPoint = "midiInGetDevCapsW")]
    private static partial uint MidiInGetDevCaps(uint deviceId, nint caps, uint size);

    [LibraryImport("winmm.dll", EntryPoint = "midiInOpen")]
    private static partial uint MidiInOpen(out nint handle, uint deviceId, nint callback, nint instance, uint flags);

    [LibraryImport("winmm.dll", EntryPoint = "midiInStart")]
    private static partial uint MidiInStart(nint handle);

    [LibraryImport("winmm.dll", EntryPoint = "midiInStop")]
    private static partial uint MidiInStop(nint handle);

    [LibraryImport("winmm.dll", EntryPoint = "midiInReset")]
    private static partial uint MidiInReset(nint handle);

    [LibraryImport("winmm.dll", EntryPoint = "midiInClose")]
    private static partial uint MidiInClose(nint handle);

    /// <summary>
    /// MIDIINCAPSW (mmeapi.h), 72 bytes: wMid, wPid, vDriverVersion and a NUL-terminated 32-WCHAR product name. The
    /// name stays a fixed buffer so it is read at a fixed offset with no marshaller in the path.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct MidiInCaps
    {
        public ushort ManufacturerId;
        public ushort ProductId;
        public uint DriverVersion;
        public fixed char Name[MaxPortNameLength];
    }
}
