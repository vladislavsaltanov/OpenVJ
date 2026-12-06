using OpenVJ.Platform.Win.Encode;
using Xunit;

namespace OpenVJ.Tests.Encode;

public sealed class EncoderSubmitWorkerTests
{
    [Fact]
    public void TryStop_WhenWorkerOutlivesTimeout_ReturnsFalse_AndAllowsLaterJoinOnceUnblocked()
    {
        using ManualResetEventSlim entered = new(false);
        using ManualResetEventSlim release = new(false);
        int videoCalls = 0;

        EncoderSubmitWorker worker = new(
            slotCapacity: 4,
            audioCapacity: 8,
            isMuxerReady: () => false,
            submitVideo: (_, _) =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(5));
                Interlocked.Increment(ref videoCalls);
            },
            submitAudio: _ => { },
            onVideoDropped: () => { },
            onAudioDropped: () => { });

        worker.Start("test-encoder-worker-timeout");
        Assert.True(worker.TryEnqueueVideo(0, 100));
        Assert.True(entered.Wait(TimeSpan.FromSeconds(2)));

        // First stop times out while worker is blocked: must report false and stay alive so caller skips native teardown.
        Assert.False(worker.TryStop(30));
        Assert.True(worker.IsAlive);

        // Once the blocked operation completes, a follow-up stop joins cleanly and clears IsAlive.
        release.Set();
        Assert.True(worker.TryStop(2000));
        Assert.False(worker.IsAlive);
        Assert.Equal(1, Volatile.Read(ref videoCalls));

        // Enqueueing after stop must be rejected.
        Assert.False(worker.TryEnqueueVideo(1, 200));
        Assert.False(worker.TryEnqueueAudio(new AudioJob([1, 2], 100, 100)));
    }

    [Fact]
    public void Worker_InterleavesAudioBeforeLaterVideo_AndFlushesTailOnStop()
    {
        List<string> events = [];
        object gate = new();
        bool muxerReady = false;

        EncoderSubmitWorker worker = new(
            slotCapacity: 4,
            audioCapacity: 8,
            isMuxerReady: () => Volatile.Read(ref muxerReady),
            submitVideo: (slot, ts) =>
            {
                lock (gate)
                    events.Add($"V{slot}@{ts}");
                if (slot == 0)
                    Volatile.Write(ref muxerReady, true);
            },
            submitAudio: job =>
            {
                lock (gate)
                    events.Add($"A@{job.TimestampHns}");
            },
            onVideoDropped: () => { },
            onAudioDropped: () => { });

        // Queue audio before muxer is ready; video frame 0 makes muxer ready, then audio@50 runs before video@100.
        Assert.True(worker.TryEnqueueVideo(0, 0));
        Assert.True(worker.TryEnqueueAudio(new AudioJob([1], 50, 20)));
        Assert.True(worker.TryEnqueueVideo(1, 100));
        Assert.True(worker.TryEnqueueAudio(new AudioJob([2], 200, 20)));

        worker.Start("test-encoder-worker-order");
        Assert.True(worker.TryStop(2000));
        worker.FlushRemainingAudio(job =>
        {
            lock (gate)
                events.Add($"F@{job.TimestampHns}");
        });

        Assert.Equal("V0@0", events[0]);
        Assert.Contains("A@50", events);
        Assert.True(events.IndexOf("A@50") < events.IndexOf("V1@100"));
        Assert.Contains(events, e => e is "A@200" or "F@200");
    }
}
