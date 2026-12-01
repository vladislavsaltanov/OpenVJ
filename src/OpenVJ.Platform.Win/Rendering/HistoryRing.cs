namespace OpenVJ.Platform.Win.Rendering;

/// <summary>
/// Pure index bookkeeping for the history ring (spec §6.2.4: sixteen frames, each one frame older). It owns no
/// texture — <see cref="SkiaRenderBackend"/> keeps the refs — so the wrap-around order and the size rules are
/// pinned by a headless test instead of by a rendered frame.
/// History 0 is the frame the shell publishes as current input; 1..capacity are the committed frames, newest
/// first, and anything outside that range is rejected.
/// </summary>
internal sealed class HistoryRing
{
    /// <summary>Ring depth from spec §6.2.4: sixteen frames, about 0.26 s at 60 Hz.</summary>
    public const int DefaultCapacity = 16;

    private readonly int _capacity;
    private int _head;
    private int _count;
    private int _width;
    private int _height;

    public HistoryRing(int capacity = DefaultCapacity)
    {
        if (capacity <= 0)
            throw new ArgumentOutOfRangeException(nameof(capacity), capacity, "A history ring needs at least one slot.");

        _capacity = capacity;
    }

    public int Capacity => _capacity;

    /// <summary>[Query] Committed frames still addressable, <c>0..Capacity</c>.</summary>
    public int Count => _count;

    /// <summary>
    /// [Query] Returns the next write slot without advancing the ring: the caller copies into the returned index
    /// first and calls <see cref="CommitWrite"/> only after the copy succeeds, so a failed copy can never publish a
    /// stale or uninitialized slot.
    /// </summary>
    public int ReserveWriteSlot() => _head;

    /// <summary>
    /// [Command] Publishes the slot returned by <see cref="ReserveWriteSlot"/> as the newest committed frame.
    /// </summary>
    public void CommitWrite()
    {
        _head = _head + 1 == _capacity ? 0 : _head + 1;
        if (_count < _capacity)
            _count++;
    }

    /// <summary>
    /// [Query] Slot holding <paramref name="framesAgo"/> frames back, where 1 is the newest committed frame.
    /// False for 0 (the caller owns the current input), for a frame that was never committed and for anything
    /// beyond the capacity — the out index is then -1, never an out-of-range slot.
    /// </summary>
    public bool TrySlotFor(int framesAgo, out int index)
    {
        index = -1;
        if (framesAgo < 1 || framesAgo > _count)
            return false;

        int back = _head - framesAgo;
        index = back >= 0 ? back : back + _capacity;
        return true;
    }

    /// <summary>[Command] Forgets the content and the remembered size (resize, session teardown).</summary>
    public void Reset()
    {
        _head = 0;
        _count = 0;
        _width = 0;
        _height = 0;
    }

    /// <summary>[Query] True when the committed frames were recorded at exactly this size.</summary>
    public bool Matches(int width, int height)
        => width > 0 && height > 0 && _width == width && _height == height;

    /// <summary>
    /// [Command] Records the frame size. A different size invalidates every committed frame — a ring read must
    /// never hand out a texture of the previous geometry — so <c>true</c> means "content dropped, free the
    /// textures"; the same size keeps the ring warm (<c>false</c>).
    /// </summary>
    public bool Remember(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (Matches(width, height))
            return false;

        _width = width;
        _height = height;
        _head = 0;
        _count = 0;
        return true;
    }
}
