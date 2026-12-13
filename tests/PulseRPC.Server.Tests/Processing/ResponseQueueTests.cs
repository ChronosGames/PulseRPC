using PulseRPC.Server.Processing.Pipeline;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public class ResponseQueueTests
{
    [Fact]
    public void DirectSend_MustOnlyAllocateLaneState()
    {
        var queue = new ResponseQueue(8, 1);
        var response = Response(Guid.NewGuid());
        for (var i = 0; i < 256; i++)
        {
            Assert.True(queue.TryBeginDirectSend(response, out var key));
            queue.CompleteSend(key);
        }
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 1024; i++)
        {
            queue.TryBeginDirectSend(response, out var key);
            queue.CompleteSend(key);
        }
        var bytesPerResponse = (GC.GetAllocatedBytesForCurrentThread() - before) / 1024d;
        Assert.True(bytesPerResponse <= 48, $"Direct admission allocated {bytesPerResponse} B; budget is 48 B.");
        Assert.Equal(0, queue.Count);
    }

    [Fact]
    public async Task QueuedResponse_MustNotBeBypassedByDirectSend()
    {
        var queue = new ResponseQueue(8, 1);
        var first = Response(Guid.NewGuid());
        var second = Response(Guid.NewGuid());
        Assert.True(queue.TryBeginDirectSend(first, out var key));
        Assert.True(queue.TryWrite(second));
        Assert.False(queue.TryBeginDirectSend(first, out _));
        queue.CompleteSend(key);
        Assert.False(queue.TryBeginDirectSend(first, out _));
        var queued = await queue.ReadAsync(CancellationToken.None);
        Assert.Equal(second.MessageId, queued.Response.MessageId);
        queue.CompleteSend(queued.Key);
        Assert.Equal(0, queue.Count);
        Assert.True(queue.TryBeginDirectSend(first, out key));
        queue.CompleteSend(key);
        queue.Complete();
        Assert.False(queue.TryBeginDirectSend(first, out _));
        queue.Clear();
        Assert.Equal(0, queue.Count);
    }

    private static ResponseTask Response(Guid id)
        => new("connection", id, "Hub", "Call", 1, null, true, null, DateTime.UtcNow);
}
