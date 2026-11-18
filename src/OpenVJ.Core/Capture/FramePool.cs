namespace OpenVJ.Core.Capture;

/// <summary>Entry lifecycle of the capture pool (step-3 §3): Free -> Writing -> Ready -> Reading -> Free.</summary>
public enum FramePoolEntryState
{
    Free,
    Writing,
    Ready,
    Reading,
}

/// <summary>
/// Pure NV12 pool state machine: no GPU types, no allocation on transitions, deterministic, so headless
/// tests drive it directly. Both capture (writer) and render (reader) threads go through it; the gate is
/// taken once per frame per side and doubles as the publication barrier for the writer's frame metadata.
/// </summary>
public sealed class FramePool
{
    /// <summary>Returned by <see cref="BeginWrite"/> and <see cref="TryAcquire"/> when no entry qualifies.</summary>
    public const int NoEntry = -1;

    private readonly object _gate = new();
    private readonly FramePoolEntryState[] _states;
    private int _ready = NoEntry;
    private long _publishedFrames;
    private long _droppedFrames;

    public FramePool(int depth)
    {
        // One entry cannot overlap capture and render, so a depth of 1 would serialise both sides.
        if (depth < 2)
            throw new ArgumentOutOfRangeException(nameof(depth), depth, "A capture pool needs at least two entries.");

        _states = new FramePoolEntryState[depth];
    }

    public int Depth => _states.Length;

    /// <summary>[Query] Entry currently published for the reader, or <see cref="NoEntry"/>.</summary>
    public int ReadyEntry
    {
        get
        {
            lock (_gate)
                return _ready;
        }
    }

    /// <summary>[Query] Frames that reached the reader.</summary>
    public long PublishedFrames
    {
        get
        {
            lock (_gate)
                return _publishedFrames;
        }
    }

    /// <summary>[Query] Frames overwritten while still unread.</summary>
    public long DroppedFrames
    {
        get
        {
            lock (_gate)
                return _droppedFrames;
        }
    }

    /// <summary>[Query] Entry state, or null when the index does not belong to this pool.</summary>
    public FramePoolEntryState? StateOf(int entry)
    {
        lock (_gate)
            return IsEntry(entry) ? _states[entry] : null;
    }

    /// <summary>[Command] Claims a free entry for writing; returns <see cref="NoEntry"/> when saturated.</summary>
    public int BeginWrite()
    {
        lock (_gate)
        {
            for (int i = 0; i < _states.Length; i++)
            {
                if (_states[i] != FramePoolEntryState.Free)
                    continue;

                _states[i] = FramePoolEntryState.Writing;
                return i;
            }

            return NoEntry;
        }
    }

    /// <summary>
    /// [Command] Publishes a written entry. An older entry that the reader never acquired is recycled and
    /// counted as a drop, so an overwrite can never leak an entry. Misuse (unknown or not-writing entry)
    /// is a no-op: the capture side must never throw into the frame path.
    /// </summary>
    public void Publish(int entry)
    {
        lock (_gate)
        {
            if (!IsEntry(entry) || _states[entry] != FramePoolEntryState.Writing)
                return;

            if (_ready != NoEntry)
            {
                _states[_ready] = FramePoolEntryState.Free;
                _droppedFrames++;
            }

            _states[entry] = FramePoolEntryState.Ready;
            _ready = entry;
            _publishedFrames++;
        }
    }

    /// <summary>[Command] Returns a failed write to the pool without publishing it (no drop counted).</summary>
    public void CancelWrite(int entry)
    {
        lock (_gate)
        {
            if (IsEntry(entry) && _states[entry] == FramePoolEntryState.Writing)
                _states[entry] = FramePoolEntryState.Free;
        }
    }

    /// <summary>[Command] Hands the newest ready entry to the reader; returns <see cref="NoEntry"/> when empty.</summary>
    public int TryAcquire()
    {
        lock (_gate)
        {
            if (_ready == NoEntry)
                return NoEntry;

            int entry = _ready;
            _ready = NoEntry;
            _states[entry] = FramePoolEntryState.Reading;
            return entry;
        }
    }

    /// <summary>[Command] Ends the read phase. Double release and unknown slots are no-ops (step-3 §2).</summary>
    public void Release(int entry)
    {
        lock (_gate)
        {
            if (!IsEntry(entry) || _states[entry] != FramePoolEntryState.Reading)
                return;

            _states[entry] = FramePoolEntryState.Free;
        }
    }

    private bool IsEntry(int entry) => (uint)entry < (uint)_states.Length;
}
