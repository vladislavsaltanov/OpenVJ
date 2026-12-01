namespace OpenVJ.Control.Commands;

/// <summary>
/// Single-producer / single-consumer command ring (spec §2.3.5): the UI thread or a MIDI callback enqueues, the
/// render loop drains at the frame boundary. The producer never blocks and never throws — a full ring drops the
/// command and counts it, because a lost parameter tick beats a stalled show.
/// <para>
/// The producer owns <c>_head</c>, the consumer owns <c>_tail</c>; both move monotonically, so a slot is never
/// reused while the consumer still reads it. Counters are 64-bit to keep the wrap point out of reach.
/// </para>
/// </summary>
public sealed class CommandQueue
{
    /// <summary>Ring depth: a slider drag plus a MIDI fader storm fits far inside 1024 commands per frame.</summary>
    public const int DefaultCapacity = 1024;

    private readonly FrameCommand[] _items;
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
        _time = timeProvider ?? TimeProvider.System;
    }

    public int Capacity => _items.Length;

    /// <summary>
    /// [Query] Refused enqueue ATTEMPTS so far. A caller that retries on a full ring inflates this without
    /// losing a command; the MIDI path calls TryEnqueue once per event, where the two are identical.
    /// </summary>
    public long DroppedTotal => Volatile.Read(ref _dropped);

    /// <summary>
    /// [Command] Producer side, lock-free and non-blocking. False means the ring is full and this command was
    /// dropped; the drop is counted, never thrown.
    /// </summary>
    public bool TryEnqueue(in FrameCommand command)
    {
        // Only the producer writes _head, so a plain read is enough; _tail is published by the consumer.
        long head = _head;
        if (head - Volatile.Read(ref _tail) >= _items.Length)
        {
            Interlocked.Increment(ref _dropped);
            return false;
        }

        FrameCommand stamped = command.EnqueuedTimestamp == 0
            ? command with { EnqueuedTimestamp = _time.GetTimestamp() }
            : command;
        _items[(int)(head % _items.Length)] = stamped;
        Volatile.Write(ref _head, head + 1); // publish the payload before the index that exposes it
        return true;
    }

    /// <summary>
    /// [Command] Consumer side: copies up to <c>destination.Length</c> commands in FIFO order and returns how many.
    /// 0 means the ring is empty; a short destination leaves the rest queued for the next drain.
    /// </summary>
    public int Drain(Span<FrameCommand> destination)
    {
        long tail = _tail;
        long available = Volatile.Read(ref _head) - tail;
        if (available <= 0)
            return 0;

        int count = available < destination.Length ? (int)available : destination.Length;
        int length = _items.Length;
        for (int i = 0; i < count; i++)
            destination[i] = _items[(int)((tail + i) % length)];

        Volatile.Write(ref _tail, tail + count); // release the slots only after the copy
        return count;
    }
}
