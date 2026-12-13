using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Messaging;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Server.Configuration;
using PulseRPC.Server.Processing.Pipeline;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public sealed class MessageEngineCancellationTests
{
    [Fact]
    public async Task UnauthenticatedNetworkMessage_MustUseMinimalExternalContext()
    {
        const string connectionId = "anonymous-conn-1";
        var dispatcher = new ContextCapturingDispatcher();
        var channelManager = Substitute.For<IServerChannelManager>();
        var transport = Substitute.For<IServerTransport>();
        transport.Id.Returns(connectionId);
        using var channel = new ServerTransportChannel(
            transport,
            NullLogger<ServerTransportChannel>.Instance);
        channelManager.GetChannel(connectionId).Returns(channel);

        await using var engine = new MessageEngine(
            dispatcher,
            Substitute.For<IServiceProvider>(),
            Options.Create(new PulseServerOptions
            {
                MessageWorkerShardCount = 1,
                MessageQueueCapacityPerShard = 16
            }),
            NullLogger<MessageEngine>.Instance,
            channelManager,
            new NoopResponseProcessor());

        await engine.StartAsync();
        engine.RegisterConnection(channel);

        Assert.True(engine.TryEnqueueMessage(
            channel,
            CreatePacket(MessageType.OneWay, Guid.NewGuid(), protocolId: 0x1234)));

        var captured = await dispatcher.ContextReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(CallSourceType.ExternalUser, captured.SourceType);
        Assert.False(captured.HasWildcardPermission);
        Assert.Null(captured.UserId);
    }

    [Fact]
    public async Task CancelFrame_MustCancelInFlightRequestToken()
    {
        var dispatcher = new CapturingDispatcher();
        var channelManager = Substitute.For<IServerChannelManager>();
        var responseProcessor = new NoopResponseProcessor();
        await using var engine = new MessageEngine(
            dispatcher,
            Substitute.For<IServiceProvider>(),
            Options.Create(new PulseServerOptions
            {
                MessageWorkerShardCount = 1,
                MessageQueueCapacityPerShard = 16
            }),
            NullLogger<MessageEngine>.Instance,
            channelManager,
            responseProcessor);

        var channel = CreateChannel();
        var messageId = Guid.NewGuid();

        await engine.StartAsync();
        engine.RegisterConnection(channel);

        Assert.True(engine.TryEnqueueMessage(
            channel,
            CreatePacket(MessageType.Request, messageId, protocolId: 0x1234)));

        var token = await dispatcher.TokenReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(token.IsCancellationRequested);

        Assert.True(engine.TryEnqueueMessage(
            channel,
            CreatePacket(MessageType.Cancel, messageId)));

        await WaitUntilCanceledAsync(token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelFrame_BlockedCallback_MustNotBlockNextFrameOrRepeatedCancel(bool throwFromCallback)
    {
        using var dispatcher = new BlockingCancellationDispatcher(throwFromCallback);
        using var callbackGate = dispatcher.ReleaseCallback;
        var logger = new CancellationLogger();
        var engine = CreateCancellationEngine(dispatcher, logger);
        Task? receive = null;
        try
        {
            await engine.StartAsync();
            var channel = CreateChannel();
            engine.RegisterConnection(channel);
            var messageId = Guid.NewGuid();
            Assert.True(engine.TryEnqueueMessage(channel, CreatePacket(MessageType.Request, messageId, 0x1234)));
            await dispatcher.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));

            // A transport invokes admission synchronously and cannot read its next frame
            // until this returns. A dedicated test thread keeps the old bug from hanging the test.
            receive = Task.Factory.StartNew(() =>
            {
                for (var index = 0; index < 8; index++)
                    Assert.True(engine.TryEnqueueMessage(channel, CreatePacket(MessageType.Cancel, messageId)));
                Assert.True(engine.TryEnqueueMessage(channel, CreatePacket(MessageType.OneWay, Guid.NewGuid(), 0x1234)));
            }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);

            await dispatcher.CallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await receive.WaitAsync(TimeSpan.FromSeconds(1));
            await dispatcher.NextFrameEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, dispatcher.CallbackCount);
            Assert.False(dispatcher.CallbackExited.Task.IsCompleted);
        }
        finally
        {
            dispatcher.ReleaseCallback.Set();
            dispatcher.ReleaseRequest.TrySetResult();
            if (receive is not null) await receive.WaitAsync(TimeSpan.FromSeconds(3));
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(0, engine.PendingRequestCancellationCount);
        Assert.Equal(1, dispatcher.CallbackCount);
        if (throwFromCallback)
        {
            var exception = await logger.CallbackError.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Contains("cancel callback failed", exception.ToString());
            Assert.Equal(1, logger.ErrorCount);
        }
        else Assert.Equal(0, logger.ErrorCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Shutdown_MustJoinBlockedCancellationAndReleaseRequestState(bool dispose)
    {
        using var dispatcher = new BlockingCancellationDispatcher(throwFromCallback: true);
        using var callbackGate = dispatcher.ReleaseCallback;
        var logger = new CancellationLogger();
        var engine = CreateCancellationEngine(dispatcher, logger);
        Task? receive = null;
        try
        {
            await engine.StartAsync();
            var channel = CreateChannel();
            engine.RegisterConnection(channel);
            var messageId = Guid.NewGuid();
            Assert.True(engine.TryEnqueueMessage(channel, CreatePacket(MessageType.Request, messageId, 0x1234)));
            await dispatcher.RequestEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            receive = Task.Factory.StartNew(
                () => engine.TryEnqueueMessage(channel, CreatePacket(MessageType.Cancel, messageId)),
                CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            await dispatcher.CallbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            dispatcher.ReleaseRequest.TrySetResult();

            var shutdown = dispose ? engine.DisposeAsync().AsTask() : engine.StopAsync();
            await Assert.ThrowsAsync<TimeoutException>(() => shutdown.WaitAsync(TimeSpan.FromMilliseconds(100)));
            dispatcher.ReleaseCallback.Set();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(3));
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, engine.PendingRequestCancellationCount);
            Assert.True(dispatcher.CallbackExited.Task.IsCompleted);
            Assert.Equal(1, dispatcher.CallbackCount);
            await logger.CallbackError.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(1, logger.ErrorCount);
        }
        finally
        {
            dispatcher.ReleaseCallback.Set();
            dispatcher.ReleaseRequest.TrySetResult();
            if (receive is not null) await receive.WaitAsync(TimeSpan.FromSeconds(3));
            await engine.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    private static IServerChannel CreateChannel()
    {
        var channel = Substitute.For<IServerChannel>();
        channel.ConnectionId.Returns("conn-1");
        return channel;
    }

    private static MessageEngine CreateCancellationEngine(IMessageDispatcher dispatcher, ILogger<MessageEngine> logger)
        => new(dispatcher, Substitute.For<IServiceProvider>(),
            Options.Create(new PulseServerOptions
            {
                MessageWorkerShardCount = 1,
                MessageQueueCapacityPerShard = 16,
                MaxConcurrentMessagesPerShard = 2,
                MaxConcurrentMessagesPerConnection = 2
            }), logger, Substitute.For<IServerChannelManager>(), new NoopResponseProcessor());

    private static MessagePacketHolder CreatePacket(MessageType type, Guid messageId, ushort protocolId = 0)
    {
        var header = new MessageHeader
        {
            Type = type,
            MessageId = messageId,
            ProtocolId = protocolId,
            ServiceName = string.Empty,
            MethodName = string.Empty,
            Flags = type == MessageType.Request ? MessageFlags.RequireResponse : MessageFlags.None,
            Timestamp = DateTimeOffset.UtcNow.Ticks
        };

        return new MessagePacketHolder(header, Array.Empty<byte>(), "conn-1");
    }

    private static async Task WaitUntilCanceledAsync(CancellationToken token)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!token.IsCancellationRequested)
        {
            await Task.Delay(10, timeoutCts.Token);
        }
    }

    private sealed class CapturingDispatcher : IMessageDispatcher
    {
        public TaskCompletionSource<CancellationToken> TokenReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<MessageProcessedEventArgs>? MessageProcessed;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask<object?> DispatchAsync(
            MessageEnvelope message,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken = default)
        {
            TokenReceived.TrySetResult(cancellationToken);
            return new ValueTask<object?>(WaitForCancellationAsync(cancellationToken));
        }

        public void Dispose()
        {
        }

        private static async Task<object?> WaitForCancellationAsync(CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return null;
        }
    }

    private sealed class BlockingCancellationDispatcher(bool throwFromCallback) : IMessageDispatcher
    {
        private CancellationTokenRegistration _registration;
        private int _callbackCount;
        public int CallbackCount => Volatile.Read(ref _callbackCount);
        public TaskCompletionSource RequestEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CallbackEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CallbackExited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource NextFrameEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRequest { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ManualResetEventSlim ReleaseCallback { get; } = new();
        public event EventHandler<MessageProcessedEventArgs>? MessageProcessed;
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async ValueTask<object?> DispatchAsync(MessageEnvelope message, IServiceProvider serviceProvider,
            CancellationToken cancellationToken = default)
        {
            if (message.Header.Type == MessageType.OneWay)
            {
                NextFrameEntered.TrySetResult();
                return null;
            }
            _registration = cancellationToken.Register(() =>
            {
                Interlocked.Increment(ref _callbackCount);
                CallbackEntered.TrySetResult();
                try
                {
                    ReleaseCallback.Wait();
                    if (throwFromCallback) throw new InvalidOperationException("cancel callback failed");
                }
                finally { CallbackExited.TrySetResult(); }
            });
            RequestEntered.TrySetResult();
            await ReleaseRequest.Task;
            return null;
        }

        public void Dispose()
        {
            _registration.Dispose();
        }
    }

    private sealed class CancellationLogger : ILogger<MessageEngine>
    {
        private int _errorCount;
        public int ErrorCount => Volatile.Read(ref _errorCount);
        public TaskCompletionSource<Exception> CallbackError { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel != LogLevel.Error || exception is null) return;
            Interlocked.Increment(ref _errorCount);
            CallbackError.TrySetResult(exception);
        }
    }

    private sealed class ContextCapturingDispatcher : IMessageDispatcher
    {
        public TaskCompletionSource<(CallSourceType SourceType, bool HasWildcardPermission, string? UserId)> ContextReceived { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event EventHandler<MessageProcessedEventArgs>? MessageProcessed;

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask<object?> DispatchAsync(
            MessageEnvelope message,
            IServiceProvider serviceProvider,
            CancellationToken cancellationToken = default)
        {
            var context = PulseContext.Current;
            ContextReceived.TrySetResult((
                context?.SourceType ?? CallSourceType.InternalService,
                context?.Permissions.Contains("*") == true,
                context?.UserId));
            return new ValueTask<object?>((object?)null);
        }

        public void Dispose()
        {
        }
    }

    private sealed class NoopResponseProcessor : IResponseProcessor
    {
        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask ProcessMessageResultAsync(MessageProcessedEventArgs eventArgs) => ValueTask.CompletedTask;

        public void Dispose()
        {
        }
    }
}
