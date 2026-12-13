using System.Collections.Concurrent;
using PulseRPC.Shared.Kcp;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class KcpSendFlushTests
{
    [Fact]
    public void SendFlush_BetweenTicks_MustPreservePeriodicDeadlineAndUnexpiredSegments()
    {
        var packets = new List<byte[]>();
        using var core = new KcpCore(1, (packet, _) => packets.Add(packet));
        core.NoDelay(1, 10, 2, true);
        Assert.Equal(0, core.Send(new byte[] { 1 }));
        core.Update(100);
        Assert.Equal(110u, core.Check(100));

        Assert.Equal(0, core.Send(new byte[] { 2 }));
        core.FlushPendingSend(101);

        Assert.Equal(110u, core.Check(101));
        Assert.Equal(2, packets.Count);
        Assert.Equal(new byte[] { 1 }, packets[0][KcpSegmentHeader.HeaderSize..]);
        Assert.Equal(new byte[] { 2 }, packets[1][KcpSegmentHeader.HeaderSize..]);
        core.Update(109);
        core.Update(110);
        Assert.Equal(2, packets.Count);
    }

    [Fact]
    public async Task SendFlush_DuringOutput_MustRetainRequestWithoutOverlappingCallbacks()
    {
        var packets = new ConcurrentQueue<byte[]>();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var active = 0;
        var overlap = 0;
        using var core = new KcpCore(1, (packet, _) =>
        {
            if (Interlocked.Increment(ref active) != 1) Interlocked.Exchange(ref overlap, 1);
            try
            {
                packets.Enqueue(packet);
                if (packets.Count == 1)
                {
                    entered.TrySetResult();
                    Assert.True(release.Wait(TimeSpan.FromSeconds(5)));
                }
            }
            finally { Interlocked.Decrement(ref active); }
        });
        core.NoDelay(1, 10, 2, true);
        Assert.Equal(0, core.Send(new byte[] { 1 }));
        var first = Task.Run(() => core.FlushPendingSend(0));
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, core.Send(new byte[] { 2 }));
            core.FlushPendingSend(1);
            Assert.Equal(1u, core.Check(1));
        }
        finally
        {
            release.Set();
            await first.WaitAsync(TimeSpan.FromSeconds(5));
        }

        core.Update(2);
        Assert.Equal(2, packets.Count);
        Assert.Equal(new byte[] { 1, 2 }, packets.Select(packet => packet[KcpSegmentHeader.HeaderSize]));
        Assert.Equal(0, overlap);
    }
}
