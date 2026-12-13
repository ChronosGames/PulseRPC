using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Messaging;
using PulseRPC.Server.Configuration;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Server.Processing.Pipeline;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Channels;

public sealed class ServerOwnedReceiveTests
{
    [Fact]
    public async Task DerivedTcpTransport_PreservesItsInterfaceDataReceivedImplementation()
    {
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        using var peer = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var accepted = listener.AcceptAsync();
        await peer.ConnectAsync(listener.LocalEndPoint!).WaitAsync(TimeSpan.FromSeconds(5));
        var transport = new PublicEventTcpTransport(await accepted.WaitAsync(TimeSpan.FromSeconds(5)));
        using var channel = new ServerTransportChannel(transport);
        MessagePacketHolder? observed = null;
        channel.MessageParsed += (_, args) => observed = args.MessagePacket;
        using var frame = Frame([41, 42, 43]);

        transport.Publish(frame.Memory);

        Assert.NotNull(observed);
        using (observed)
            Assert.Equal(new byte[] { 41, 42, 43 }, observed.Payload.ToArray());
        channel.Dispose();
        Assert.Equal(1, transport.SubscribeCount);
        Assert.Equal(1, transport.UnsubscribeCount);
    }

    [Fact]
    public async Task Holder_AdoptsExactSlice_AndReturnsOwnerOnce()
    {
        var owner = new TrackingOwner([10, 20, 30, 40, 50]);
        var holder = CreateHolder(owner, 1, 3);
        Assert.Equal(new byte[] { 20, 30, 40 }, holder.Payload.ToArray());
        owner.Memory.Span[2] = 99;
        Assert.Equal(99, holder.Payload.Span[1]);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(holder.Dispose)));
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public void Holder_InvalidSlice_DoesNotTakeOwnership()
    {
        using var owner = new TrackingOwner([1, 2, 3]);
        var error = Assert.Throws<TargetInvocationException>(() => CreateHolder(owner, 2, 2));
        Assert.IsType<ArgumentOutOfRangeException>(error.InnerException);
        Assert.Equal(0, owner.DisposeCount);
    }

    [Fact]
    public async Task ActiveHandler_RetainsReceiveOwnerUntilActualCompletion_AfterDisconnect()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var dispatcher = new ControlledDispatcher();
        await using var engine = CreateEngine(manager, dispatcher);
        await engine.StartAsync();
        var channel = Assert.IsType<ServerTransportChannel>(manager.AddChannel(new TransportStub()));
        var owner = Frame([1, 2, 3, 4]);
        try
        {
            Assert.True(Deliver(channel, owner));
            await dispatcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, owner.DisposeCount);
            Assert.True(manager.RemoveChannel(channel.Id));
            await dispatcher.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(0, owner.DisposeCount);
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, dispatcher.Payload.ToArray());
            dispatcher.Release.TrySetResult();
            await owner.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, owner.DisposeCount);
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }
    }

    [Fact]
    public void PublicParsedObserver_ReceivesCopyIndependentFromReceiveOwner()
    {
        using var channel = new ServerTransportChannel(new TransportStub());
        MessagePacketHolder? observed = null;
        channel.MessageParsed += (_, args) => observed = args.MessagePacket;
        var owner = Frame([6, 7, 8]);
        Assert.False(Deliver(channel, owner));
        Assert.Equal(1, owner.DisposeCount);
        Assert.NotNull(observed);
        using (observed)
            Assert.Equal(new byte[] { 6, 7, 8 }, observed.Payload.ToArray());
    }

    [Fact]
    public async Task ManagerObserver_ForcesCopy_WhileEngineConsumesAsynchronously()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var dispatcher = new ControlledDispatcher();
        await using var engine = CreateEngine(manager, dispatcher);
        var observed = 0;
        manager.ChannelMessageParsed += (_, args) =>
        {
            observed++;
            args.MessagePacket.Dispose();
        };
        await engine.StartAsync();
        var channel = Assert.IsType<ServerTransportChannel>(manager.AddChannel(new TransportStub()));
        var owner = Frame([11, 12, 13]);
        try
        {
            Assert.False(Deliver(channel, owner));
            await dispatcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, observed);
            Assert.Equal(1, owner.DisposeCount);
            Assert.Equal(new byte[] { 11, 12, 13 }, dispatcher.Payload.ToArray());
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }
    }

    [Fact]
    public async Task ManagerObservers_KeepTheirOrder_AndFailureDoesNotInvalidateEngineOwner()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var dispatcher = new ControlledDispatcher();
        await using var engine = CreateEngine(manager, dispatcher);
        var order = new List<int>();
        manager.ChannelMessageParsed += (_, _) =>
        {
            order.Add(1);
            throw new InvalidOperationException("observer failed");
        };
        manager.ChannelMessageParsed += (_, args) =>
        {
            order.Add(2);
            args.MessagePacket.Dispose();
        };
        manager.ChannelMessageParsed += (_, _) => order.Add(3);
        await engine.StartAsync();
        var channel = Assert.IsType<ServerTransportChannel>(manager.AddChannel(new TransportStub()));
        var owner = Frame([14, 15, 16]);
        try
        {
            Assert.False(Deliver(channel, owner));
            await dispatcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(new[] { 1, 2, 3 }, order);
            Assert.Equal(1, owner.DisposeCount);
            Assert.Equal(new byte[] { 14, 15, 16 }, dispatcher.Payload.ToArray());
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }
    }

    [Fact]
    public void PublicRawObserver_RetainsStableSnapshotAfterReceiveOwnerReturns()
    {
        using var channel = new ServerTransportChannel(new TransportStub());
        ReadOnlyMemory<byte> observed = default;
        channel.DataReceived += (_, args) => observed = args.Data;
        var owner = Frame([21, 22]);
        var expected = owner.Memory.ToArray();
        Deliver(channel, owner);
        Assert.Equal(1, owner.DisposeCount);
        Assert.Equal(expected, observed.ToArray());
    }

    [Fact]
    public void PublicRawSnapshot_IsCapturedBeforeInternalConsumerReleasesOwner()
    {
        using var channel = new ServerTransportChannel(new TransportStub());
        channel.OwnedMessageReceiverProvider = () =>
            (IServerChannel _, ref MessagePacketHolder? holder) =>
            {
                holder!.Dispose();
                holder = null;
            };
        ReadOnlyMemory<byte> observed = default;
        channel.DataReceived += (_, args) => observed = args.Data;
        var owner = Frame([24, 25]);
        var expected = owner.Memory.ToArray();
        Assert.True(Deliver(channel, owner));
        Assert.Equal(1, owner.DisposeCount);
        Assert.Equal(expected, observed.ToArray());
    }

    [Fact]
    public void InternalReceiverThrowingBeforeHandoff_ReturnsOwnerOnce()
    {
        using var channel = new ServerTransportChannel(new TransportStub());
        channel.OwnedMessageReceiverProvider = () =>
            (IServerChannel _, ref MessagePacketHolder? holder) =>
                throw new InvalidOperationException("receiver failed");
        var owner = Frame([26, 27]);
        Assert.True(Deliver(channel, owner));
        Assert.Equal(1, owner.DisposeCount);
    }

    [Fact]
    public async Task PublicParsedObserver_DisposalDoesNotInvalidateEngineCopy()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var dispatcher = new ControlledDispatcher();
        await using var engine = CreateEngine(manager, dispatcher);
        await engine.StartAsync();
        var channel = Assert.IsType<ServerTransportChannel>(manager.AddChannel(new TransportStub()));
        channel.MessageParsed += (_, args) => args.MessagePacket.Dispose();
        var owner = Frame([28, 29]);
        try
        {
            Assert.False(Deliver(channel, owner));
            await dispatcher.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, owner.DisposeCount);
            Assert.Equal(new byte[] { 28, 29 }, dispatcher.Payload.ToArray());
        }
        finally
        {
            dispatcher.Release.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InvalidOrClosedChannel_ReturnsUnclaimedOwnerOnce(bool closed)
    {
        using var channel = new ServerTransportChannel(new TransportStub());
        var parsed = 0;
        channel.MessageParsed += (_, _) => parsed++;
        if (closed) channel.Dispose();
        var owner = closed ? Frame([31, 32]) : new TrackingOwner([0, 0, 0, 0]);
        Assert.False(Deliver(channel, owner));
        Assert.Equal(1, owner.DisposeCount);
        Assert.Equal(0, parsed);
    }

    private static MessagePacketHolder CreateHolder(TrackingOwner owner, int offset, int length)
    {
        var constructor = typeof(MessagePacketHolder).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic, null,
            [typeof(MessageHeader), typeof(IMemoryOwner<byte>), typeof(int), typeof(int), typeof(string)], null);
        Assert.NotNull(constructor);
        return (MessagePacketHolder)constructor.Invoke([
            new MessageHeader(MessageType.OneWay, "Test", "Call"), owner, offset, length, "owned"]);
    }

    // Reflection keeps these regression tests buildable before the internal receive path exists.
    // Like TcpTransport, the publisher owns the finally until the synchronous receiver clears ref owner.
    private static bool Deliver(ServerTransportChannel channel, TrackingOwner owner)
    {
        var method = typeof(ServerTransportChannel).GetMethod(
            "OnOwnedTransportDataReceived", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        object?[] arguments = [(ReadOnlyMemory<byte>)owner.Memory, owner];
        try
        {
            method.Invoke(channel, arguments);
            return arguments[1] is null;
        }
        finally
        {
            (arguments[1] as IMemoryOwner<byte>)?.Dispose();
        }
    }

    private static TrackingOwner Frame(byte[] payload)
    {
        var header = new MessageHeader(MessageType.OneWay, "Test", "Call")
        {
            MessageId = Guid.NewGuid(), Flags = MessageFlags.None
        };
        var packet = new MessagePacket(header, payload);
        var buffer = new byte[packet.EstimateSize()];
        var written = packet.WriteTo(buffer);
        return new TrackingOwner(buffer.AsSpan(0, written).ToArray());
    }

    private static MessageEngine CreateEngine(ServerChannelManager manager, ControlledDispatcher dispatcher)
        => new(dispatcher, Substitute.For<IServiceProvider>(), Options.Create(new PulseServerOptions
        {
            MessageWorkerShardCount = 1,
            MessageQueueCapacityPerShard = 4,
            MaxConcurrentMessagesPerShard = 1,
            MaxConcurrentMessagesPerConnection = 1
        }), NullLogger<MessageEngine>.Instance, manager, new NoopResponseProcessor());

    private sealed class TrackingOwner(byte[] buffer) : IMemoryOwner<byte>
    {
        private int _disposeCount;
        public Memory<byte> Memory => buffer;
        public int DisposeCount => Volatile.Read(ref _disposeCount);
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            Array.Fill(buffer, (byte)0xCC);
            Disposed.TrySetResult();
        }
    }

    private sealed class ControlledDispatcher : IMessageDispatcher
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReadOnlyMemory<byte> Payload { get; private set; }
        public event EventHandler<MessageProcessedEventArgs>? MessageProcessed;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public async ValueTask<object?> DispatchAsync(MessageEnvelope message, IServiceProvider serviceProvider,
            CancellationToken cancellationToken = default)
        {
            Payload = message.Payload;
            using var registration = cancellationToken.Register(() => Canceled.TrySetResult());
            Entered.TrySetResult();
            await Release.Task;
            return null;
        }
        public void Dispose() { }
    }

    private sealed class NoopResponseProcessor : IResponseProcessor
    {
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask ProcessMessageResultAsync(MessageProcessedEventArgs eventArgs) => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class PublicEventTcpTransport(Socket socket)
        : TcpServerTransport(Guid.NewGuid().ToString(), socket), IServerTransport
    {
        private event EventHandler<TransportDataEventArgs>? InterfaceDataReceived;
        public int SubscribeCount { get; private set; }
        public int UnsubscribeCount { get; private set; }
        event EventHandler<TransportDataEventArgs>? ITransport.DataReceived
        {
            add { InterfaceDataReceived += value; SubscribeCount++; }
            remove { InterfaceDataReceived -= value; UnsubscribeCount++; }
        }
        public void Publish(ReadOnlyMemory<byte> data)
            => InterfaceDataReceived?.Invoke(this, new TransportDataEventArgs(data));
    }

    private sealed class TransportStub : IServerTransport
    {
        public string Id { get; } = Guid.NewGuid().ToString();
        public TransportType Type => TransportType.TCP;
        public bool IsConnected => true;
        public ConnectionState State => ConnectionState.Connected;
        public EndPoint LocalEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 0);
        public EndPoint RemoteEndPoint { get; } = new IPEndPoint(IPAddress.Loopback, 1);
        public event EventHandler<TransportStateEventArgs>? StateChanged;
        public event EventHandler<TransportDataEventArgs>? DataReceived;
        public Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
            => Task.FromResult(true);
        public Task CloseAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public void Dispose() { }
    }
}
