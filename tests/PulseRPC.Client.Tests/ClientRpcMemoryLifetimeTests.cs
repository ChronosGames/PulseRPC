using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.ExceptionServices;
using MemoryPack;
using Moq;
using PulseRPC.Client.Channels;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class ClientRpcMemoryLifetimeTests
{
    [Fact]
    public void LegacySerializationBuffer_MustRemainArrayBufferWriter()
    {
        using var channel = CreateChannel(CreateTransport().Object);
        var buffer = channel.RentSerializationBuffer();
        try { Assert.IsType<ArrayBufferWriter<byte>>(buffer); }
        finally { channel.ReturnSerializationBuffer(buffer); }
    }

    [Fact]
    public async Task TypedInvocation_MustPreserveRequestUntilSendCompletes_AndWaitForResponse()
    {
        var transport = CreateTransport();
        var send = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> outgoing = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) => { outgoing = data; return send.Task; });
        using var channel = CreateChannel(transport.Object);
        var call = InvokeTypedAsync<(int, string), string>(channel, "GameHub", 0x1234, (42, "move")).AsTask();
        var header = ReadHeader(outgoing);
        var bodyOffset = 4 + BinaryPrimitives.ReadInt32LittleEndian(outgoing.Span);
        Assert.Equal("GameHub", header.ServiceName);
        Assert.Equal((ushort)0x1234, header.ProtocolId);
        Assert.Equal((42, "move"), MemoryPackSerializer.Deserialize<(int, string)>(outgoing.Span[bodyOffset..]));
        Assert.False(call.IsCompleted);
        send.SetResult(true);
        Assert.False(call.IsCompleted);
        var frame = TransportChannelDispatchTests.Frame(MessageType.Response, header.MessageId, header.ProtocolId,
            MemoryPackSerializer.Serialize("accepted"));
        transport.Raise(value => value.DataReceived += null, new TransportDataEventArgs(frame, frame.Length));
        Assert.Equal("accepted", await call.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, channel.Statistics.MessagesSent);
    }

    [Fact]
    public async Task TypedResponse_MustKeepOwnerUntilOriginalContextDeserializesIt()
    {
        var transport = CreateTransport();
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                messageId = ReadHeader(data).MessageId;
                return Task.FromResult(true);
            });
        using var channel = CreateChannel(transport.Object);
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        Task<ContextAwareReply> call;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            call = InvokeTypedAsync<int, ContextAwareReply>(channel, "GameHub", 1, 42).AsTask();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        var owner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            MemoryPackSerializer.Serialize(new ContextAwareReply { Value = "owned response" })));
        DeliverOwned(channel, owner);
        Assert.Equal(0, owner.DisposeCount);
        Assert.False(call.IsCompleted);
        await context.Posted.Task.WaitAsync(TimeSpan.FromSeconds(2));
        var contextThread = Environment.CurrentManagedThreadId;
        context.RunOne();
        var reply = await call.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(context, reply.DeserializedContext);
        Assert.Equal(contextThread, reply.DeserializedThread);
        Assert.Equal(1, owner.DisposeCount);
        Assert.All(owner.Bytes, value => Assert.Equal((byte)0xcc, value));
        Assert.Equal("owned response", reply.Value);
    }

    [Fact]
    public async Task RawResponse_MustRemainIndependentAfterTransportOwnerIsReturned()
    {
        var transport = CreateTransport();
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                messageId = ReadHeader(data).MessageId;
                return Task.FromResult(true);
            });
        using var channel = CreateChannel(transport.Object);
        var call = channel.InvokeHubRawAsync("GameHub", 1, new byte[] { 42 }).AsTask();
        var owner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            new byte[] { 1, 2, 3 }));
        DeliverOwned(channel, owner);
        Assert.Equal(1, owner.DisposeCount);
        Assert.Equal(new byte[] { 1, 2, 3 }, (await call.WaitAsync(TimeSpan.FromSeconds(2))).ToArray());
    }

    [Fact]
    public async Task MalformedTypedResponse_MustFailOnlyItsRequest_AndReturnOwner()
    {
        var transport = CreateTransport();
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                messageId = ReadHeader(data).MessageId;
                return Task.FromResult(true);
            });
        using var channel = CreateChannel(transport.Object);
        var broken = InvokeTypedAsync<int, int>(channel, "GameHub", 1, 42).AsTask();
        var brokenOwner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            new byte[] { 1 }));
        DeliverOwned(channel, brokenOwner);
        await Assert.ThrowsAsync<MemoryPackSerializationException>(() => broken.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, brokenOwner.DisposeCount);

        var next = InvokeTypedAsync<int, int>(channel, "GameHub", 1, 43).AsTask();
        var goodOwner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            MemoryPackSerializer.Serialize(44)));
        DeliverOwned(channel, goodOwner);
        Assert.Equal(44, await next.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(1, goodOwner.DisposeCount);
    }

    [Fact]
    public async Task CustomChannelFallback_MustKeepRequestAliveUntilRawCallCompletes()
    {
        var channel = new Mock<IHubAddressedClientChannel>();
        channel.Setup(value => value.RentSerializationBuffer(It.IsAny<int>()))
            .Returns(() => new ArrayBufferWriter<byte>());
        var response = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> outgoing = default;
        channel.Setup(value => value.InvokeHubRawAsync("GameHub", 2,
                It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((string _, ushort _, ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                outgoing = data;
                return new ValueTask<ReadOnlyMemory<byte>>(response.Task);
            });
        var call = InvokeTypedAsync<int, string>(channel.Object, "GameHub", 2, 42).AsTask();
        Assert.Equal(42, MemoryPackSerializer.Deserialize<int>(outgoing.Span));
        Assert.False(call.IsCompleted);
        response.SetResult(MemoryPackSerializer.Serialize("fallback"));
        Assert.Equal("fallback", await call.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task CustomChannelFallback_MustDeserializeOnOriginalContext()
    {
        var channel = new Mock<IHubAddressedClientChannel>();
        var response = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.Setup(value => value.InvokeHubRawAsync("GameHub", 2,
                It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns(new ValueTask<ReadOnlyMemory<byte>>(response.Task));
        var context = new PumpContext();
        var previous = SynchronizationContext.Current;
        Task<ContextAwareReply> call;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            call = InvokeTypedAsync<int, ContextAwareReply>(channel.Object, "GameHub", 2, 42).AsTask();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        response.SetResult(MemoryPackSerializer.Serialize(new ContextAwareReply { Value = "fallback" }));
        await Task.WhenAny(context.Posted.Task, call).WaitAsync(TimeSpan.FromSeconds(2));
        var contextThread = Environment.CurrentManagedThreadId;
        if (context.Posted.Task.IsCompleted) context.RunOne();
        var reply = await call.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Same(context, reply.DeserializedContext);
        Assert.Equal(contextThread, reply.DeserializedThread);
    }

    [Fact]
    public async Task ResponseBeforeFailedSend_MustReturnPublishedOwner()
    {
        var transport = CreateTransport();
        var send = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                messageId = ReadHeader(data).MessageId;
                return send.Task;
            });
        using var channel = CreateChannel(transport.Object);
        var call = InvokeTypedAsync<int, int>(channel, "GameHub", 1, 42).AsTask();
        var owner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            MemoryPackSerializer.Serialize(43)));
        DeliverOwned(channel, owner);
        Assert.Equal(0, owner.DisposeCount);
        send.SetResult(false);
        await Assert.ThrowsAsync<IOException>(() => call.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(0, channel.Statistics.MessagesSent);
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task CancelledTypedRequest_MustReturnLateResponseOwner()
    {
        var transport = CreateTransport();
        Guid messageId = default;
        transport.Setup(value => value.SendAsync(It.IsAny<ReadOnlyMemory<byte>>(), It.IsAny<CancellationToken>()))
            .Returns((ReadOnlyMemory<byte> data, CancellationToken _) =>
            {
                var header = ReadHeader(data);
                if (header.Type == MessageType.Request) messageId = header.MessageId;
                return Task.FromResult(true);
            });
        using var channel = CreateChannel(transport.Object);
        using var cancellation = new CancellationTokenSource();
        var call = InvokeTypedAsync<int, int>(channel, "GameHub", 1, 42, cancellation.Token).AsTask();
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(2)));
        var owner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Response, messageId, 1,
            MemoryPackSerializer.Serialize(43)));
        DeliverOwned(channel, owner);
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task PublicAsyncReceiver_MustRetainIndependentMemoryAfterOwnedFrameIsReturned()
    {
        var transport = CreateTransport();
        using var channel = CreateChannel(transport.Object);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        ReadOnlyMemory<byte> retained = default;
        using var registration = channel.RegisterAsyncEventHandler(1, (data, _) =>
        {
            retained = data;
            completed.TrySetResult();
            return default;
        });
        var owner = new PoisoningOwner(TransportChannelDispatchTests.Frame(MessageType.Event, Guid.NewGuid(), 1,
            new byte[] { 1, 2, 3 }));
        DeliverOwned(channel, owner);
        Assert.Equal(1, owner.DisposeCount);
        await completed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new byte[] { 1, 2, 3 }, retained.ToArray());
    }

    private static Mock<IClientTransport> CreateTransport()
    {
        var transport = new Mock<IClientTransport>();
        transport.SetupGet(value => value.Id).Returns("typed-memory");
        transport.SetupGet(value => value.IsConnected).Returns(true);
        return transport;
    }

    private static TransportChannel CreateChannel(IClientTransport transport)
        => new(transport, PulseRPCSerializerProvider.Instance,
            new ChannelRuntimeOptions { HeartbeatInterval = TimeSpan.Zero });

    private static MessageHeader ReadHeader(ReadOnlyMemory<byte> frame)
        => MemoryPackSerializer.Deserialize<MessageHeader>(
            frame.Span.Slice(4, BinaryPrimitives.ReadInt32LittleEndian(frame.Span)))!;

    private static ValueTask<TResponse> InvokeTypedAsync<TRequest, TResponse>(
        IClientChannel channel, string hub, ushort protocolId, TRequest request, CancellationToken token = default)
    {
        var helper = typeof(TransportChannel).Assembly.GetType("PulseRPC.Client.ClientRpc");
        Assert.NotNull(helper);
        var method = helper.GetMethod("InvokeAsync", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        object? result;
        try
        {
            result = method.MakeGenericMethod(typeof(TRequest), typeof(TResponse))
                .Invoke(null, new object?[] { channel, hub, protocolId, request, token });
        }
        catch (TargetInvocationException exception) when (exception.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
            throw;
        }
        return (ValueTask<TResponse>)result!;
    }

    private static void DeliverOwned(TransportChannel channel, PoisoningOwner owner)
    {
        var method = typeof(TransportChannel).GetMethod("OnOwnedTransportDataReceived", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.NotNull(method);
        object?[] arguments = { (ReadOnlyMemory<byte>)owner.Memory, owner };
        try { method.Invoke(channel, arguments); }
        finally { (arguments[1] as IMemoryOwner<byte>)?.Dispose(); }
    }

    private sealed class PoisoningOwner(byte[] bytes) : IMemoryOwner<byte>
    {
        public byte[] Bytes { get; } = bytes;
        public Memory<byte> Memory => Bytes;
        public int DisposeCount { get; private set; }

        public void Dispose()
        {
            DisposeCount++;
            Bytes.AsSpan().Fill(0xcc);
        }
    }

    private sealed class PumpContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        internal TaskCompletionSource Posted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Post(SendOrPostCallback callback, object? state)
        {
            _callbacks.Enqueue((callback, state));
            Posted.TrySetResult();
        }

        internal void RunOne()
        {
            Assert.True(_callbacks.TryDequeue(out var work));
            var previous = Current;
            try { SetSynchronizationContext(this); work.Callback(work.State); }
            finally { SetSynchronizationContext(previous); }
        }
    }
}

[MemoryPackable]
public partial class ContextAwareReply
{
    public string Value { get; set; } = string.Empty;
    [MemoryPackIgnore] public SynchronizationContext? DeserializedContext { get; private set; }
    [MemoryPackIgnore] public int DeserializedThread { get; private set; }

    [MemoryPackOnDeserialized]
    private void RecordContext()
    {
        DeserializedContext = SynchronizationContext.Current;
        DeserializedThread = Environment.CurrentManagedThreadId;
    }
}
