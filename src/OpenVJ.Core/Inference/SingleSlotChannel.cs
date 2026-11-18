namespace OpenVJ.Core.Inference;

/// <summary>
/// Pure depth-1 mailbox (step-4 §1): newest wins, no threads, no timers, no allocation in steady state. It
/// mirrors FramePool's single-gate discipline, so the producer (inference worker) never waits for the consumer
/// (render loop) and an unread item can never leak.
/// </summary>
public sealed class SingleSlotChannel<T> where T : struct
{
    private readonly object _gate = new();
    private T _slot;
    private bool _full;
    private long _dropped;

    /// <summary>[Query] Items overwritten before a reader took them.</summary>
    public long Dropped
    {
        get
        {
            lock (_gate)
                return _dropped;
        }
    }

    /// <summary>
    /// [Command] Publishes an item, replacing an unread one. Returns false when that replacement happened (the
    /// drop is counted and the new item is still the one a reader gets), true when the slot was empty.
    /// </summary>
    public bool TryPublish(T item)
    {
        lock (_gate)
        {
            bool replaced = _full;
            _slot = item;
            _full = true;
            if (replaced)
                _dropped++;

            return !replaced;
        }
    }

    /// <summary>[Command] Hands the slot to the reader; false when nothing was published.</summary>
    public bool TryTake(out T item)
    {
        lock (_gate)
        {
            if (!_full)
            {
                item = default;
                return false;
            }

            item = _slot;
            // Clear the slot so a consumed payload (and any array it references) is not pinned until the next publish.
            _slot = default;
            _full = false;
            return true;
        }
    }
}
