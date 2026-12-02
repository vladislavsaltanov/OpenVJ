using Microsoft.Extensions.Time.Testing;
using OpenVJ.Control.Commands;
using Xunit;

namespace OpenVJ.Tests.Control;

/// <summary>
/// Control queue (spec §2.3.5): the producer must never block, never throw, and never silently lose a command it
/// reported as accepted. Order is FIFO because a slider drag applied out of order would jump.
/// </summary>
public sealed class CommandQueueTests
{
    private static FrameCommand Param(int slot, int index, float value)
        => new(CommandKind.SetParam, slot, index, value, float.NaN);

    [Fact]
    public void DefaultCapacity_Is1024()
        => Assert.Equal(1024, new CommandQueue().Capacity);

    [Fact]
    public void Drain_EmptyRing_ReturnsZero()
    {
        CommandQueue queue = new(4);
        FrameCommand[] buffer = new FrameCommand[4];

        Assert.Equal(0, queue.Drain(buffer));
        Assert.Equal(0, queue.DroppedTotal);
    }

    [Fact]
    public void Enqueue_ThenDrain_KeepsFifoOrderAndPayload()
    {
        CommandQueue queue = new(8);
        for (int i = 0; i < 3; i++)
            Assert.True(queue.TryEnqueue(Param(1, i, i + 0.5f)));

        FrameCommand[] buffer = new FrameCommand[8];
        Assert.Equal(3, queue.Drain(buffer));

        for (int i = 0; i < 3; i++)
        {
            Assert.Equal(CommandKind.SetParam, buffer[i].Kind);
            Assert.Equal(1, buffer[i].Slot);
            Assert.Equal(i, buffer[i].ParamIndex);
            Assert.Equal(i + 0.5f, buffer[i].Value);
        }

        Assert.Equal(0, queue.Drain(buffer));
    }

    [Fact]
    public void WrapAround_AfterAFullDrain_KeepsFifoOrder()
    {
        CommandQueue queue = new(4);
        FrameCommand[] buffer = new FrameCommand[4];

        for (int round = 0; round < 5; round++)
        {
            for (int i = 0; i < 4; i++)
                Assert.True(queue.TryEnqueue(Param(round, i, round * 10 + i)));

            Assert.Equal(4, queue.Drain(buffer));
            for (int i = 0; i < 4; i++)
                Assert.Equal(round * 10 + i, buffer[i].Value);
        }

        Assert.Equal(0, queue.DroppedTotal);
    }
    [Fact]
    public void FullQueue_DropsCountsAndNeverThrows()
    {
        CommandQueue queue = new(2);

        Assert.True(queue.TryEnqueue(Param(0, 0, 1f)));
        Assert.True(queue.TryEnqueue(Param(0, 1, 2f)));
        Assert.False(queue.TryEnqueue(Param(0, 2, 3f)));
        Assert.False(queue.TryEnqueue(Param(0, 3, 4f)));
        Assert.Equal(2, queue.DroppedTotal);

        FrameCommand[] buffer = new FrameCommand[2];
        Assert.Equal(2, queue.Drain(buffer));
        Assert.Equal(1f, buffer[0].Value);
        Assert.Equal(2f, buffer[1].Value);
    }

    [Fact]
    public void ShortDestination_LeavesTheRestQueued()
    {
        CommandQueue queue = new(8);
        for (int i = 0; i < 5; i++)
            Assert.True(queue.TryEnqueue(Param(0, i, i)));

        FrameCommand[] buffer = new FrameCommand[2];
        Assert.Equal(2, queue.Drain(buffer));
        Assert.Equal(0f, buffer[0].Value);
        Assert.Equal(1f, buffer[1].Value);

        Assert.Equal(2, queue.Drain(buffer));
        Assert.Equal(2f, buffer[0].Value);
        Assert.Equal(3f, buffer[1].Value);

        Assert.Equal(1, queue.Drain(buffer));
        Assert.Equal(4f, buffer[0].Value);
    }

    [Fact]
    public void TryEnqueue_StampsEnqueuedTimestampFromTimeProvider()
    {
        FakeTimeProvider time = new();
        CommandQueue queue = new(time);
        long t1 = time.GetTimestamp();
        Assert.True(queue.TryEnqueue(Param(0, 0, 0.25f)));

        time.Advance(TimeSpan.FromMilliseconds(15));
        long t2 = time.GetTimestamp();
        Assert.True(queue.TryEnqueue(Param(0, 1, 0.75f)));

        FrameCommand[] buffer = new FrameCommand[2];
        Assert.Equal(2, queue.Drain(buffer));
        Assert.Equal(t1, buffer[0].EnqueuedTimestamp);
        Assert.Equal(t2, buffer[1].EnqueuedTimestamp);
    }

    [Fact]
    public void ProducerAndConsumer_TenThousandCommands_ArriveInOrderWithNoLoss()
    {
        const int total = 10_000;
        CommandQueue queue = new(256);
        List<float> received = new(total);
        Exception? consumerFailure = null;

        Thread consumer = new(() =>
        {
            try
            {
                FrameCommand[] buffer = new FrameCommand[64];
                while (received.Count < total)
                {
                    int drained = queue.Drain(buffer);
                    for (int i = 0; i < drained; i++)
                        received.Add(buffer[i].Value);

                    if (drained == 0)
                        Thread.SpinWait(4);
                }
            }
            catch (Exception exception)
            {
                consumerFailure = exception;
            }
        }) { IsBackground = true };

        consumer.Start();

        for (int i = 0; i < total; i++)
        {
            FrameCommand command = Param(2, 3, i);
            while (!queue.TryEnqueue(command))
                Thread.SpinWait(4); // capacity 256 is enough, so a full ring only means the consumer is behind
        }

        Assert.True(consumer.Join(TimeSpan.FromSeconds(10)), "the consumer did not finish draining");
        Assert.Null(consumerFailure);
        // DroppedTotal counts REFUSED ATTEMPTS, not lost commands: this producer retries on a full ring, so the
        // only thing that matters here is that nothing was lost and the order held.
        Assert.Equal(total, received.Count);
        for (int i = 0; i < total; i++)
            Assert.Equal(i, received[i]);
    }

    [Fact]
    public void MultipleProducers_ConcurrentEnqueue_DeliveredWithoutLoss()
    {
        const int producers = 4;
        const int perProducer = 2_000;
        CommandQueue queue = new(256);
        int[] counts = new int[producers * perProducer];
        Exception? consumerFailure = null;
        int totalReceived = 0;

        Thread consumer = new(() =>
        {
            try
            {
                FrameCommand[] buffer = new FrameCommand[64];
                while (Volatile.Read(ref totalReceived) < producers * perProducer)
                {
                    int drained = queue.Drain(buffer);
                    for (int i = 0; i < drained; i++)
                    {
                        int id = buffer[i].Slot * perProducer + (int)buffer[i].Value;
                        Interlocked.Increment(ref counts[id]);
                        Interlocked.Increment(ref totalReceived);
                    }

                    if (drained == 0)
                        Thread.SpinWait(4);
                }
            }
            catch (Exception exception)
            {
                consumerFailure = exception;
            }
        }) { IsBackground = true };

        consumer.Start();

        Barrier barrier = new(producers);
        Thread[] workers = new Thread[producers];
        for (int p = 0; p < producers; p++)
        {
            int producerId = p;
            workers[p] = new Thread(() =>
            {
                barrier.SignalAndWait();
                for (int i = 0; i < perProducer; i++)
                {
                    FrameCommand cmd = Param(producerId, 0, i);
                    while (!queue.TryEnqueue(cmd))
                        Thread.SpinWait(2);
                }
            }) { IsBackground = true };
            workers[p].Start();
        }

        for (int p = 0; p < producers; p++)
            Assert.True(workers[p].Join(TimeSpan.FromSeconds(10)));
        Assert.True(consumer.Join(TimeSpan.FromSeconds(10)));
        Assert.Null(consumerFailure);
        Assert.Equal(producers * perProducer, totalReceived);
        Assert.All(counts, c => Assert.Equal(1, c));
    }
}
