using OpenVJ.Core.Capture;
using Xunit;

namespace OpenVJ.Tests.Capture;

/// <summary>
/// Pool state machine checks (step-3 §7): the pool is pure, so the invariants the capture and render threads
/// rely on (exactly-one release, overwrite-counted drop, no leak) are provable without a device.
/// </summary>
public sealed class FramePoolTests
{
    [Fact]
    public void ReleaseTwice_IsNoOp()
    {
        FramePool pool = new(2);
        int entry = pool.BeginWrite();
        pool.Publish(entry);
        Assert.Equal(entry, pool.TryAcquire());

        pool.Release(entry);
        pool.Release(entry); // a doubled release must neither throw nor touch another entry

        Assert.Equal(FramePoolEntryState.Free, pool.StateOf(entry));
        Assert.Equal(0L, pool.DroppedFrames);
    }

    [Fact]
    public void PublishOverUnreadEntry_CountsOneDropAndFreesTheOldEntry()
    {
        FramePool pool = new(2);
        int first = pool.BeginWrite();
        pool.Publish(first);

        int second = pool.BeginWrite();
        pool.Publish(second);

        Assert.Equal(1L, pool.DroppedFrames);
        Assert.Equal(2L, pool.PublishedFrames);
        Assert.Equal(second, pool.ReadyEntry);
        Assert.Equal(FramePoolEntryState.Free, pool.StateOf(first));

        // The overwritten entry is reusable: an overwrite frees the slot instead of leaking it.
        Assert.Equal(first, pool.BeginWrite());
    }

    [Fact]
    public void AcquireRelease_PairsEveryPublishedFrame()
    {
        FramePool pool = new(3);

        for (int frame = 0; frame < 6; frame++)
        {
            int entry = pool.BeginWrite();
            Assert.NotEqual(FramePool.NoEntry, entry);
            pool.Publish(entry);

            int acquired = pool.TryAcquire();
            Assert.Equal(entry, acquired);
            pool.Release(acquired);
        }

        Assert.Equal(6L, pool.PublishedFrames);
        Assert.Equal(0L, pool.DroppedFrames);
        Assert.Equal(FramePool.NoEntry, pool.ReadyEntry);

        for (int entry = 0; entry < pool.Depth; entry++)
            Assert.Equal(FramePoolEntryState.Free, pool.StateOf(entry));
    }

    [Fact]
    public void UnknownEntry_IsNoOp()
    {
        FramePool pool = new(2);

        pool.Release(FramePool.NoEntry);
        pool.Release(99);
        pool.Publish(99);
        pool.CancelWrite(99);

        Assert.Null(pool.StateOf(99));
        Assert.Equal(0L, pool.PublishedFrames);
        Assert.Equal(0L, pool.DroppedFrames);
    }

    [Fact]
    public void CancelWrite_ReturnsTheEntryWithoutCountingADrop()
    {
        FramePool pool = new(2);
        int entry = pool.BeginWrite();
        pool.CancelWrite(entry);

        Assert.Equal(FramePoolEntryState.Free, pool.StateOf(entry));
        Assert.Equal(FramePool.NoEntry, pool.ReadyEntry);
        Assert.Equal(0L, pool.DroppedFrames);
    }

    [Fact]
    public void DepthBelowTwo_Throws()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new FramePool(1));
}
