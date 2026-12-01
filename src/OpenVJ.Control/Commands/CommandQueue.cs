namespace OpenVJ.Control.Commands;

/// <summary>
/// Multi-producer / single-consumer lock-free command ring (spec §2.3.5): the UI thread and MIDI callbacks
/// enqueue without blocking or allocating, and the render loop drains at the frame boundary. A full ring drops the
/// incoming command and counts it, because a lost parameter tick beats a stalled show.
/// <para>
/// Per-slot sequence numbers guard concurrent producers against exposing partially written payloads or
/// overwriting slots before the single consumer drains them.
/// </para>
/// </summary>
public sealed class CommandQueue
{
    /// <summary>Ring depth: a slider drag plus a MIDI fader storm fits far inside 1024 commands per frame.</summary>
    public const int DefaultCapacity = 1024;

    private readonly FrameCommand[] _items;
    private readonly long[] _sequences;
    private readonly TimeProvider _time;
    private long _head;
    private long _tail;
    private long _dropped;

    public CommandQueue()
        : this(DefaultCapacity, null)
    {
    }

    public CommandQueue(TimeProvider timeProvider)
        : this(DefaultCapacity, timeProvider)
    {
    }

    public CommandQueue(int capacity, TimeProvider? timeProvider = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);
        _items = new FrameCommand[capacity];
        _sequences = new long[capacity];
        for (int i = 0; i < capacity; i++)
            _sequences[i] = i;
        _time = timeProvider ?? TimeProvider.System;
    }

    public int Capacity => _items.Length;

    /// <summary>
    /// [Query] Refused enqueue ATTEMPTS so far. A caller that retries on a full ring inflates this without
    /// losing a command; the MIDI path calls TryEnqueue once per event, where the two are identical.
    /// </summary>
    public long DroppedTotal => Volatile.Read(ref _dropped);

    /// <summary>
    /// [Command] MPSC producer side, lock-free and zero-allocation. False means the ring is full and this
    /// command was dropped; the drop is counted, never thrown.
    /// </summary>
    public bool TryEnqueue(in FrameCommand command)
    {
        int length = _items.Length;
        SpinWait spin = default;
        while (true)
        {
            long head = Volatile.Read(ref _head);
            int slot = (int)(head % length);
            long seq = Volatile.Read(ref _sequences[slot]);
            long diff = seq - head;
            if (diff == 0)
            {
                if (Interlocked.CompareExchange(ref _head, head + 1, head) != head)
                    continue;

                FrameCommand stamped = command.EnqueuedTimestamp == 0
                    ? command with { EnqueuedTimestamp = _time.GetTimestamp() }
                    : command;
                _items[slot] = stamped;
                // Publish after writing payload so the single consumer never reads a half-written command.
                Volatile.Write(ref _sequences[slot], head + 1);
                return true;
            }

            if (diff < 0)
            {
                Interlocked.Increment(ref _dropped);
                return false;
            }

            // Another producer claimed `head` or advanced `_head` before publishing; wait cleanly.
            spin.SpinOnce();
        }
    }

    /// <summary>
    /// [Command] Single-consumer side: copies up to <c>destination.Length</c> commands in FIFO order and returns
    /// how many. 0 means empty (or waiting for an in-flight producer slot to publish); short destinations leave the
    /// remainder queued for the next drain.
    /// </summary>
    public int Drain(Span<FrameCommand> destination)
    {
        long tail = _tail;
        int length = _items.Length;
        int count = 0;
        while (count < destination.Length)
        {
            long index = tail + count;
            int slot = (int)(index % length);
            if (Volatile.Read(ref _sequences[slot]) != index + 1)
                break;

            destination[count] = _items[slot];
            Volatile.Write(ref _sequences[slot], index + length);
            count++;
        }

        if (count > 0)
            Volatile.Write(ref _tail, tail + count);
        return count;
    }
}
