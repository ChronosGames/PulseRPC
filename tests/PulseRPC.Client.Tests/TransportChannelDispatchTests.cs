using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using MemoryPack;
using Moq;
using PulseRPC.Client.Channels;
using PulseRPC.Client.Tests.Helpers;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Client.Tests;

#pragma warning disable CS0618 // Exercise the internal channel with bounded test deadlines.

public sealed class TransportChannelDispatchTests
{
    [Fact]
    public async Task ReceiverQueueOverflow_MustAbortConnectionAndFailPendingCalls()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { MessageQueueCapacity = 1, HeartbeatInterval = TimeSpan.Zero });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = channel.RegisterEventHandlerAsync(1, async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        });
        using var stop = new CancellationTokenSource();
        var request = channel.InvokeHubRawAsync("GameHub", 2, new byte[] { 1 }, stop.Token).AsTask();
        try
        {
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1));
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1));
            Assert.Equal(1, transport.AbortCount);
            await Assert.ThrowsAsync<IOException>(() => request.WaitAsync(TimeSpan.FromSeconds(1)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => channel.ConnectAsync("localhost", 1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => channel.InvokeHubRawAsync("GameHub", 2, new byte[] { 1 })
                .AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
        }
        finally
        {
            release.TrySetResult();
            stop.Cancel();
        }
    }

    [Fact]
    public async Task HeartbeatReply_MustNotWaitForReceiverCallback()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { HeartbeatInterval = TimeSpan.Zero });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = channel.RegisterEventHandlerAsync(1, async (_, _) =>
        {
            entered.SetResult();
            await release.Task;
        });
        try
        {
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var pingId = Guid.NewGuid();
            transport.Receive(Frame(MessageType.Ping, pingId, 0));
            var pong = await Task.Run(() => transport.WaitForSentFrame(500));
            Assert.NotNull(pong);
            Assert.Equal(MessageType.Pong, ReadHeader(pong).Type);
            Assert.Equal(pingId, ReadHeader(pong).MessageId);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task AsyncEvent_MustFinishBeforeNextEvent_WithoutDelayingResponses()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { MessageQueueCapacity = 1, HeartbeatInterval = TimeSpan.Zero });
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = channel.RegisterEventHandlerAsync(1, async (data, _) =>
        {
            if (data.Span[0] == 1) { entered.SetResult(); await release.Task; }
            else second.SetResult();
        });
        try
        {
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 1 }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 2 }));
            var request = channel.InvokeHubRawAsync("GameHub", 2, new byte[] { 1 }).AsTask();
            var sent = transport.WaitForSentFrame()!;
            transport.Receive(Frame(MessageType.Response, ReadHeader(sent).MessageId, 2, new byte[] { 42 }));
            Assert.Equal(new byte[] { 42 }, (await request.WaitAsync(TimeSpan.FromSeconds(1))).ToArray());
            Assert.False(second.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
        await second.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverCallback_MustRunOnRegisteredContext(bool reverseRequest)
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance);
        var context = new CallbackContext();
        var invoked = new TaskCompletionSource<SynchronizationContext?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = reverseRequest
            ? channel.RegisterRequestHandler(1, (_, _) =>
            {
                invoked.TrySetResult(SynchronizationContext.Current);
                return new ValueTask<ReadOnlyMemory<byte>>(new byte[] { 1 });
            }, context)
            : channel.RegisterEventHandlerAsync(1, (_, _) =>
            {
                invoked.TrySetResult(SynchronizationContext.Current);
                return default;
            }, context);
        transport.Receive(Frame(reverseRequest ? MessageType.ReverseRequest : MessageType.Event, Guid.NewGuid(), 1));
        await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(invoked.Task.IsCompleted);
        context.RunOne();
        Assert.Same(context, await invoked.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task DisposingChannel_MustCancelCallbackStillQueuedOnGameThread()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance);
        var context = new CallbackContext();
        var invoked = false;
        using var subscription = channel.RegisterEventHandlerAsync(1, (_, _) => { invoked = true; return default; }, context);
        transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1));
        await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Run(channel.Dispose).WaitAsync(TimeSpan.FromSeconds(2));
        context.RunOne();
        Assert.False(invoked);
    }

    [Fact]
    public async Task AsyncReceiver_MustResumeOnRegisteredContextBeforeNextEvent()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance);
        var context = new CallbackContext();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new List<int>();
        using var subscription = channel.RegisterEventHandlerAsync(1, async (data, _) =>
        {
            Assert.Same(context, SynchronizationContext.Current);
            if (data.Span[0] == 1)
            {
                observed.Add(1);
                await release.Task;
                Assert.Same(context, SynchronizationContext.Current);
                observed.Add(2);
            }
            else { observed.Add(3); completed.SetResult(); }
        }, context);
        transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 1 }));
        await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        context.RunOne();
        transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 2 }));
        Assert.Equal(new[] { 1 }, observed);
        release.SetResult();
        await context.PumpUntilAsync(completed.Task);
        Assert.Equal(new[] { 1, 2, 3 }, observed);
    }

    [Fact]
    public async Task RequestDeadline_MustIncludeTransportSend()
    {
        var transport = new Mock<IClientTransport>();
        transport.SetupGet(x => x.Id).Returns("blocked-send");
        transport.Setup(x => x.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ReadOnlyMemory<byte> _, CancellationToken token) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
                return true;
            });
        using var channel = new TransportChannel(transport.Object, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { DefaultTimeout = TimeSpan.FromMilliseconds(50), HeartbeatInterval = TimeSpan.Zero });
        var error = await Assert.ThrowsAsync<TimeoutException>(() => channel.InvokeHubRawAsync("GameHub", 1, new byte[] { 1 })
            .AsTask().WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Contains("sending", error.Message);
    }

    [Fact]
    public async Task ReverseHandlerAwaitingForwardCall_MustNotBlockItsResponse()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { MessageProcessingConcurrency = 1, HeartbeatInterval = TimeSpan.Zero });
        using var stop = new CancellationTokenSource();
        using var handler = channel.RegisterRequestHandler(1, async (_, _) =>
            await channel.InvokeHubRawAsync("GameHub", 2, new byte[] { 1 }, stop.Token));
        var reverseId = Guid.NewGuid();
        try
        {
            transport.Receive(Frame(MessageType.ReverseRequest, reverseId, 1));
            var request = await Task.Run(() => transport.WaitForSentFrame());
            Assert.NotNull(request);
            transport.Receive(Frame(MessageType.Response, ReadHeader(request).MessageId, 2, new byte[] { 42 }));

            var reply = await Task.Run(() => transport.WaitForSentFrame(1000));
            Assert.NotNull(reply);
            Assert.Equal(reverseId, ReadHeader(reply).MessageId);
            Assert.Equal(MessageType.Response, ReadHeader(reply).Type);
        }
        finally
        {
            stop.Cancel();
        }
    }

    [Fact]
    public async Task DefaultEventDispatch_MustPreserveConnectionOrder()
    {
        using var transport = new MockClientTransport();
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { HeartbeatInterval = TimeSpan.Zero });
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var observed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var value = 0;
        using var subscription = channel.RegisterEventHandler(1, data =>
        {
            if (data.Span[0] == 1)
            {
                entered.TrySetResult();
                release.Wait(TimeSpan.FromSeconds(3));
                value = 1;
            }
            else observed.TrySetResult(value);
        });
        try
        {
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 1 }));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            transport.Receive(Frame(MessageType.Event, Guid.NewGuid(), 1, new byte[] { 2 }));
            await Task.Delay(100);
            Assert.False(observed.Task.IsCompleted);
        }
        finally
        {
            release.Set();
        }
        Assert.Equal(1, await observed.Task.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task RejectedCommandSend_MustReportLocalFailure()
    {
        using var transport = new MockClientTransport { SendResult = false };
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance);
        await Assert.ThrowsAsync<IOException>(() => channel.SendHubCommandAsync("GameHub", 1, new byte[] { 1 }).AsTask());
    }

    [Fact]
    public async Task RejectedRequestSend_MustFailWithoutWaitingForResponseTimeout()
    {
        using var transport = new MockClientTransport { SendResult = false };
        using var channel = new TransportChannel(transport, PulseRPCSerializerProvider.Instance);
        await Assert.ThrowsAsync<IOException>(() => channel.InvokeHubRawAsync("GameHub", 1, new byte[] { 1 })
            .AsTask().WaitAsync(TimeSpan.FromSeconds(1)));
    }

    internal static byte[] Frame(MessageType type, Guid id, ushort protocolId, byte[]? body = null)
    {
        var header = MemoryPackSerializer.Serialize(new MessageHeader
        {
            Type = type, MessageId = id, ProtocolId = protocolId, ServiceName = "GameHub", MethodName = string.Empty
        });
        var frame = new byte[4 + header.Length + (body?.Length ?? 0)];
        BinaryPrimitives.WriteInt32LittleEndian(frame, header.Length);
        header.CopyTo(frame, 4);
        body?.CopyTo(frame, 4 + header.Length);
        return frame;
    }

    private static MessageHeader ReadHeader(byte[] frame)
        => MemoryPackSerializer.Deserialize<MessageHeader>(frame.AsSpan(4, BinaryPrimitives.ReadInt32LittleEndian(frame)))!;

    private sealed class CallbackContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Enqueue((callback, state));
            Posted.TrySetResult();
        }

        public void RunOne()
        {
            Assert.True(_callbacks.TryDequeue(out var work));
            var previous = Current;
            try { SetSynchronizationContext(this); work.Callback(work.State); }
            finally { SetSynchronizationContext(previous); }
        }

        public async Task PumpUntilAsync(Task completed)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            while (!completed.IsCompleted)
            {
                if (!_callbacks.IsEmpty) RunOne();
                else await Task.Delay(1, timeout.Token);
            }
            await completed;
        }
    }
}
#pragma warning restore CS0618
