using OpenVJ.Core.Inference;
using Xunit;

namespace OpenVJ.Tests.Inference;

/// <summary>
/// Depth-1 mailbox checks (step-4 §4): the channel is pure state, so newest-wins and the single drop are
/// provable without threads, timers or the native runtime.
/// </summary>
public sealed class SingleSlotChannelTests
{
    [Fact]
    public void PublishThenTake_RoundTripsTheValue()
    {
        SingleSlotChannel<int> channel = new();

        Assert.True(channel.TryPublish(7));
        Assert.True(channel.TryTake(out int taken));
        Assert.Equal(7, taken);
        Assert.Equal(0L, channel.Dropped);

        // Reusing a slot a reader emptied is a normal publish, not a drop.
        Assert.True(channel.TryPublish(9));
        Assert.Equal(0L, channel.Dropped);
    }

    [Fact]
    public void SecondPublishWithoutTake_CountsOneDropAndKeepsTheNewest()
    {
        SingleSlotChannel<long> channel = new();

        Assert.True(channel.TryPublish(1L));
        Assert.False(channel.TryPublish(2L)); // the unread value is replaced, not queued

        Assert.Equal(1L, channel.Dropped);
        Assert.True(channel.TryTake(out long taken));
        Assert.Equal(2L, taken);
    }

    [Fact]
    public void TakeOnEmpty_ReturnsFalse()
    {
        SingleSlotChannel<int> channel = new();

        Assert.False(channel.TryTake(out int taken));

        Assert.Equal(0, taken);
        Assert.Equal(0L, channel.Dropped);
    }
}
