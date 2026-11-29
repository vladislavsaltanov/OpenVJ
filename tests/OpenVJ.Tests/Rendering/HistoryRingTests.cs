using OpenVJ.Platform.Win.Rendering;
using Xunit;

namespace OpenVJ.Tests.Rendering;

/// <summary>
/// Pins the history-ring index rules (spec §6.2.4) without a GPU: the backend copies pixels, this class decides
/// which slot a "N frames ago" read maps to. History 0 is the caller's current input, 1 is the newest committed
/// frame, and a resize must never leave a read pointing at the previous geometry.
/// </summary>
public sealed class HistoryRingTests
{
    [Fact]
    public void Advance_HandsOutSlotsInWriteOrder()
    {
        HistoryRing ring = new(4);

        Assert.Equal(0, ring.Advance());
        Assert.Equal(1, ring.Advance());
        Assert.Equal(2, ring.Advance());
        Assert.Equal(3, ring.Advance());
        Assert.Equal(4, ring.Capacity);
        Assert.Equal(4, ring.Count);
    }

    [Fact]
    public void TrySlotFor_OneIsTheNewestCommittedFrame()
    {
        HistoryRing ring = new(4);
        ring.Advance();
        int newest = ring.Advance();

        Assert.True(ring.TrySlotFor(1, out int first));
        Assert.Equal(newest, first);
        Assert.True(ring.TrySlotFor(2, out int second));
        Assert.Equal(0, second);
        Assert.False(ring.TrySlotFor(3, out _)); // only two frames were ever committed
    }

    [Fact]
    public void TrySlotFor_RejectsTheCurrentInputAndAnythingBeyondTheRing()
    {
        HistoryRing ring = new();
        for (int i = 0; i < HistoryRing.DefaultCapacity; i++)
            ring.Advance();

        Assert.False(ring.TrySlotFor(0, out _)); // history 0 is the caller's current input, not a ring slot
        Assert.False(ring.TrySlotFor(-1, out _));
        Assert.False(ring.TrySlotFor(HistoryRing.DefaultCapacity + 1, out _));

        Assert.True(ring.TrySlotFor(HistoryRing.DefaultCapacity, out int oldest));
        Assert.Equal(0, oldest);
    }

    [Fact]
    public void TrySlotFor_StopsAtTheOldestCommittedFrame()
    {
        HistoryRing ring = new(8);
        ring.Advance();

        Assert.True(ring.TrySlotFor(1, out _));
        Assert.False(ring.TrySlotFor(2, out _));
    }

    [Fact]
    public void Reset_DropsTheContentAndTheRememberedSize()
    {
        HistoryRing ring = new(4);
        ring.Remember(1280, 720);
        ring.Advance();

        ring.Reset();

        Assert.Equal(0, ring.Count);
        Assert.False(ring.TrySlotFor(1, out _));
        Assert.False(ring.Matches(1280, 720));
    }

    [Fact]
    public void Remember_ReportsASizeChange_AndKeepsTheRingOnTheSameSize()
    {
        HistoryRing ring = new(4);
        Assert.True(ring.Remember(1280, 720)); // first record: there is no content to keep
        ring.Advance();

        Assert.False(ring.Remember(1280, 720)); // same geometry: the committed frame survives
        Assert.True(ring.TrySlotFor(1, out _));

        Assert.True(ring.Remember(1920, 1080)); // resize: every committed frame is stale
        Assert.False(ring.TrySlotFor(1, out _));
    }

    [Fact]
    public void Matches_RejectsAnotherGeometry()
    {
        HistoryRing ring = new(4);
        Assert.False(ring.Matches(1280, 720)); // nothing remembered yet

        ring.Remember(1280, 720);

        Assert.True(ring.Matches(1280, 720));
        Assert.False(ring.Matches(1280, 1080));
        Assert.False(ring.Matches(1920, 720));
        Assert.False(ring.Matches(0, 0));
    }

    [Fact]
    public void WrapAround_AddressesTheLastCapacityFramesAfterOverflow()
    {
        const int capacity = 4;
        HistoryRing ring = new(capacity);
        for (int i = 0; i < capacity * 3 + 1; i++)
            ring.Advance();

        // Thirteen writes into four slots leave the head on slot 1, so 1..4 map to 0, 3, 2, 1.
        Assert.True(ring.TrySlotFor(1, out int newest));
        Assert.Equal(0, newest);
        Assert.True(ring.TrySlotFor(2, out int second));
        Assert.Equal(3, second);
        Assert.True(ring.TrySlotFor(3, out int third));
        Assert.Equal(2, third);
        Assert.True(ring.TrySlotFor(4, out int oldest));
        Assert.Equal(1, oldest);

        Assert.False(ring.TrySlotFor(5, out _)); // only the last four frames stay addressable
        Assert.Equal(capacity, ring.Count);
    }

    [Fact]
    public void Advance_NeverLeavesTheCapacityRange()
    {
        HistoryRing ring = new(3);
        for (int i = 0; i < 10; i++)
            Assert.InRange(ring.Advance(), 0, 2);
    }

    [Fact]
    public void Capacity_MustBePositive()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new HistoryRing(0));
    }
}
