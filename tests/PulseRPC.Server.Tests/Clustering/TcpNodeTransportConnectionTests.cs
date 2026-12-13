using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Channels;
using FluentAssertions;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class TcpNodeTransportConnectionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AskFrameAsync_CancelledResponseWait_MustIgnoreLateReplyAndPreserveNextRequest(bool requestTimeout)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(3));
        using var connection = new TcpNodeTransportConnection(client,
            requestTimeout ? TimeSpan.FromMilliseconds(300) : TimeSpan.FromSeconds(3), 1, NullLogger.Instance);
        using var caller = new CancellationTokenSource();
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = accepted.GetStream();
        await CompleteServerHandshakeAsync(stream);
        await connect;

        var first = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var pending = connection.AskFrameAsync(first, caller.Token).AsTask();
        Assert.True(MessagePacket.TryReadFrom(await ReadWirePayloadAsync(stream), out var firstPacket));
        var firstId = firstPacket.Header.MessageId;
        if (!requestTimeout) caller.Cancel();
        var error = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(3)));
        if (requestTimeout) Assert.IsType<TimeoutException>(error);
        else Assert.Equal(caller.Token, Assert.IsAssignableFrom<OperationCanceledException>(error).CancellationToken);

        var lateReplyObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DataReceived += (_, args) =>
        {
            if (MessagePacket.TryReadFrom(args.Data.Span, out var packet) && packet.Header.MessageId == firstId)
                lateReplyObserved.TrySetResult();
        };
        var second = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1,
            ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var next = connection.AskFrameAsync(second, CancellationToken.None).AsTask();
        Assert.True(MessagePacket.TryReadFrom(await ReadWirePayloadAsync(stream), out var secondPacket));
        var secondId = secondPacket.Header.MessageId;
        var late = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = firstId };
        await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(late), new byte[] { 1 }));
        await lateReplyObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(next.IsCompleted);

        var response = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = secondId };
        await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(response), new byte[] { 42 }));
        Assert.Equal(new byte[] { 42 }, (await next.WaitAsync(TimeSpan.FromSeconds(3))).ToArray());
        caller.Cancel();
        Assert.True(connection.IsConnected);
        await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("TIMEOUT", "origin type\norigin stack")]
    [InlineData("GAME_CUSTOM_FAILURE", "opaque details")]
    [InlineData("FUTURE_CODE", null)]
    public async Task AskFrameAsync_RemoteErrorMustRetainReceivedCodeMessageAndDetails(string code, string? details)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(3));
        using var connection = new TcpNodeTransportConnection(client, TimeSpan.FromSeconds(3), 1, NullLogger.Instance);
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = accepted.GetStream();
        await CompleteServerHandshakeAsync(stream);
        await connect;

        var request = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1, ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var pending = connection.AskFrameAsync(request, CancellationToken.None).AsTask();
        var sent = await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(MessagePacket.TryReadFrom(sent, out var packet));
        var response = new MessageHeader(MessageType.Error, "Test", "Call") { MessageId = packet.Header.MessageId };
        const string message = "Original remote error; no prefix or error-code guessing.";
        var payload = MemoryPackSerializer.Serialize(ErrorResponse.Create(code, message, details));
        await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(response), payload));

        var failure = await Record.ExceptionAsync(() => pending);
        var remote = Assert.IsType<PulseRemoteException>(failure);
        Assert.Equal(code, remote.ErrorCode);
        Assert.Equal(message, remote.Message);
        Assert.Equal(details, remote.ErrorDetails);
        await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AskFrameAsync_MalformedRemoteErrorRemainsProtocolFailure_AndConnectionCanBeReused(bool nullPayload)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(3));
        using var connection = new TcpNodeTransportConnection(client, TimeSpan.FromSeconds(3), 1, NullLogger.Instance);
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = accepted.GetStream();
        await CompleteServerHandshakeAsync(stream);
        await connect;

        var request = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1, ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
        var pending = connection.AskFrameAsync(request, CancellationToken.None).AsTask();
        var sent = await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(MessagePacket.TryReadFrom(sent, out var packet));
        var messageId = packet.Header.MessageId;
        var invalidPayload = nullPayload ? MemoryPackSerializer.Serialize<ErrorResponse?>(null) : new byte[] { 4 };
        var response = new MessageHeader(MessageType.Error, "Test", "Call") { MessageId = messageId };
        await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(response), invalidPayload));

        var failure = await Record.ExceptionAsync(() => pending);
        Assert.IsType<InvalidOperationException>(failure);
        Assert.IsNotType<PulseRemoteException>(failure);
        if (!nullPayload) Assert.NotNull(failure!.InnerException);

        var next = connection.AskFrameAsync(request, CancellationToken.None).AsTask();
        await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(3));
        var success = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = messageId };
        await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(success), new byte[] { 42 }));
        Assert.Equal(new byte[] { 42 }, (await next.WaitAsync(TimeSpan.FromSeconds(3))).ToArray());
        await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
    }

    private static async Task<byte[]> ReadWirePayloadAsync(NetworkStream stream)
    {
        var header = new byte[FrameHeader.Size];
        await ReadExactlyAsync(stream, header);
        var payload = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2, 4))];
        await ReadExactlyAsync(stream, payload);
        return payload;
    }

    [Fact]
    public async Task ConnectAsync_InternalHandshakeDeadline_MustSurfaceTimeoutException()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromMilliseconds(100));

        var connectTask = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var accepted = await listener.AcceptTcpClientAsync();

        var act = async () => await connectTask;

        await act.Should().ThrowAsync<TimeoutException>();
    }

    [Fact]
    public async Task ConnectAsync_CallerCancellation_MustRemainOperationCanceled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var connectTask = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, cancellation.Token);
        using var accepted = await listener.AcceptTcpClientAsync();
        var act = async () => await connectTask;

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task ReceiveFrame_ExactlyReceiveBufferSize_MustNotBeOverwrittenByNextFrame()
    {
        const int bodyLength = 128;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(2), receiveBufferSize: bodyLength);
        var firstReceived = new TaskCompletionSource<ReadOnlyMemory<byte>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveCount = 0;
        client.DataReceived += (_, args) =>
        {
            if (Interlocked.Increment(ref receiveCount) == 1)
            {
                firstReceived.TrySetResult(args.Data);
            }
            else
            {
                secondReceived.TrySetResult();
            }
        };

        var connectTask = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var accepted = await listener.AcceptTcpClientAsync();
        using var stream = accepted.GetStream();
        await CompleteServerHandshakeAsync(stream);
        await connectTask;

        await WriteFrameAsync(stream, Enumerable.Repeat((byte)0x11, bodyLength).ToArray());
        var first = await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await WriteFrameAsync(stream, Enumerable.Repeat((byte)0x22, bodyLength).ToArray());
        await secondReceived.Task.WaitAsync(TimeSpan.FromSeconds(2));

        first.ToArray().Should().OnlyContain(value => value == 0x11);
    }

    private static TcpNodeClient CreateClient(TimeSpan connectTimeout, int receiveBufferSize = 1024,
        TimeSpan? sendTimeout = null, int sendQueueCapacity = 4)
        => new(
            $"test-{Guid.NewGuid():N}",
            new TcpTransportOptions
            {
                RecvBufferSize = receiveBufferSize,
                SendBufferSize = 1024,
                SendQueueCapacity = sendQueueCapacity,
                MaxPacketSize = 4096,
                NoDelay = true,
                SendTimeout = sendTimeout ?? TimeSpan.FromSeconds(10),
            },
            connectTimeout,
            NullLogger.Instance);

    [Fact]
    public async Task Dispose_WhileWriteIsCompleting_MustPreserveOriginalWriteFailure()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        {
            var failure = new IOException("Controlled write failure after connection closure.");
            var send = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));

            client.Dispose();
            client.Dispose();
            blockedStream.Completion.SetException(failure);

            var observed = await Record.ExceptionAsync(async () =>
                await send.WaitAsync(TimeSpan.FromSeconds(2)));
            observed.Should().BeSameAs(failure);
            (await client.SendAsync(new byte[] { 2 })).Should().BeFalse();
        }
    }

    [Fact]
    public async Task Dispose_WhileQueuedWriteIsCancelled_MustPreserveCallerCancellation()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var cancellation = new CancellationTokenSource())
        {
            var active = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var queued = client.SendAsync(new byte[] { 2 }, cancellation.Token);
            queued.IsCompleted.Should().BeFalse();

            try
            {
                // Establish caller cancellation before close; once close has completed the queued
                // operation, later caller cancellation cannot retroactively change its result.
                cancellation.Cancel();
                client.Dispose();

                var observed = await Record.ExceptionAsync(async () =>
                    await queued.WaitAsync(TimeSpan.FromSeconds(2)));
                observed.Should().BeAssignableTo<OperationCanceledException>()
                    .Which.CancellationToken.Should().Be(cancellation.Token);
            }
            finally
            {
                blockedStream.Completion.TrySetException(new IOException("Controlled cleanup."));
                await Record.ExceptionAsync(async () => await active.WaitAsync(TimeSpan.FromSeconds(2)));
            }
        }
    }

    private static async Task<(TcpNodeClient, TcpClient, NetworkStream, BlockedWriteStream)>
        CreateBlockedWriterAsync(TimeSpan? sendTimeout = null, int sendQueueCapacity = 4)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var client = CreateClient(TimeSpan.FromSeconds(2), sendTimeout: sendTimeout, sendQueueCapacity: sendQueueCapacity);
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        var peer = await listener.AcceptTcpClientAsync();
        await CompleteServerHandshakeAsync(peer.GetStream());
        await connect;

        // Keep the real connection and handshake, but control exactly when the active write unwinds.
        var streamField = typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var socketField = typeof(TcpTransport).GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var original = (NetworkStream)streamField.GetValue(client)!;
        var blocked = new BlockedWriteStream((Socket)socketField.GetValue(client)!);
        streamField.SetValue(client, blocked);
        return (client, peer, original, blocked);
    }

    [Fact]
    public async Task Dispose_QueuedWriteWithoutCallerCancellation_MustExitBeforeActiveWrite()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        {
            var active = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var queued = client.SendAsync(new byte[] { 2 });
            queued.IsCompleted.Should().BeFalse();
            try
            {
                client.Dispose();
                (await queued.WaitAsync(TimeSpan.FromSeconds(2))).Should().BeFalse();
                active.IsCompleted.Should().BeFalse("closing a queued write must not depend on the active write exiting");
            }
            finally
            {
                blockedStream.Completion.TrySetException(new IOException("Controlled cleanup."));
                await Record.ExceptionAsync(async () => await active.WaitAsync(TimeSpan.FromSeconds(2)));
            }
        }
    }

    [Fact]
    public async Task Dispose_ActiveWrite_MustRetainLifetimeResourcesUntilWriteExits()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        {
            var lifetime = GetLifetime(client);
            var active = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var close = client.CloseAsync();
            try
            {
                close.IsCompleted.Should().BeFalse();
                client.CloseAsync().Should().BeSameAs(close);
                lifetime.IsCancellationRequested.Should().BeTrue();
                Record.Exception(() => _ = lifetime.Token).Should().BeNull();
            }
            finally
            {
                blockedStream.Completion.TrySetException(new IOException("Controlled cleanup."));
                await Record.ExceptionAsync(async () => await active.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            await close.WaitAsync(TimeSpan.FromSeconds(2));
            Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
        }
    }

    [Fact]
    public async Task Dispose_FromReceiveCallback_MustNotWaitForItself()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(2));
        var returned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.DataReceived += (_, _) =>
        {
            client.Dispose();
            returned.TrySetResult();
        };
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var peer = await listener.AcceptTcpClientAsync();
        await CompleteServerHandshakeAsync(peer.GetStream());
        await connect;

        await WriteFrameAsync(peer.GetStream(), new byte[] { 1 });

        await returned.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Theory]
    [InlineData(ConnectionState.Connecting)]
    [InlineData(ConnectionState.Connected)]
    public async Task Dispose_FromConnectCallback_MustRetainLifetimeUntilConnectExits(ConnectionState closeAt)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient(TimeSpan.FromSeconds(2));
        var callbackInvoked = false;
        Exception? accessError = null;
        client.StateChanged += (_, args) =>
        {
            if (args.CurrentState != closeAt)
                return;
            callbackInvoked = true;
            client.Dispose();
            accessError = Record.Exception(() => _ = GetLifetime(client).Token);
        };

        var failure = await Record.ExceptionAsync(async () =>
            await client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None)
                .WaitAsync(TimeSpan.FromSeconds(2)));

        callbackInvoked.Should().BeTrue();
        accessError.Should().BeNull();
        failure.Should().BeAssignableTo<OperationCanceledException>();
        await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
        Record.Exception(() => _ = GetLifetime(client).Token).Should().BeOfType<ObjectDisposedException>();
    }

    private static CancellationTokenSource GetLifetime(TcpNodeClient client)
        => (CancellationTokenSource)typeof(TcpTransport)
            .GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    [Fact]
    public async Task SendAsync_PendingWriteDeadline_MustAbortAndObserveWriteBeforeReturning()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync(TimeSpan.FromMilliseconds(100));
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        {
            var lifetime = GetLifetime(client);
            var token = lifetime.Token;
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => closed.TrySetResult());
            var active = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                await closed.Task.WaitAsync(TimeSpan.FromSeconds(2));
                active.IsCompleted.Should().BeFalse("the original write still owns the frame buffer");
                Record.Exception(() => _ = lifetime.Token).Should().BeNull();
                blockedStream.Completion.SetCanceled(token);
                var observed = await Record.ExceptionAsync(async () =>
                    await active.WaitAsync(TimeSpan.FromSeconds(2)));
                observed.Should().BeOfType<TimeoutException>();
            }
            finally
            {
                blockedStream.Completion.TrySetException(new IOException("Controlled cleanup."));
                await Record.ExceptionAsync(async () => await active.WaitAsync(TimeSpan.FromSeconds(2)));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseAsync_MustWaitForCancellationCallbacksAndExposeTheirFailure(bool throwFromCallback)
    {
        using var client = CreateClient(TimeSpan.FromSeconds(2));
        var lifetime = GetLifetime(client);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("Controlled cancellation callback failure.");
        using var registration = lifetime.Token.Register(() =>
        {
            entered.TrySetResult();
            release.Wait();
            if (throwFromCallback)
                throw failure;
        });
        var close = client.CloseAsync();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            close.IsCompleted.Should().BeFalse();
            Record.Exception(() => _ = lifetime.Token).Should().BeNull();
        }
        finally
        {
            release.Set();
        }
        var observed = await Record.ExceptionAsync(async () => await close.WaitAsync(TimeSpan.FromSeconds(2)));
        if (throwFromCallback)
            observed.Should().BeOfType<AggregateException>().Which.InnerExceptions.Should().Contain(failure);
        else
            observed.Should().BeNull();
        Record.Exception(() => _ = lifetime.Token).Should().BeOfType<ObjectDisposedException>();
    }

    [Fact]
    public async Task SendAsync_QueueDeadline_MustNotCloseConnectionOrLeakWritePermit()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync(TimeSpan.FromMilliseconds(100));
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        {
            var writePermit = (Channel<byte>)typeof(TcpNodeClient)
                .GetField("_writePermit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            await writePermit.Reader.ReadAsync();
            try
            {
                var failure = await Record.ExceptionAsync(async () =>
                    await client.SendAsync(new byte[] { 1 }).WaitAsync(TimeSpan.FromSeconds(2)));
                failure.Should().BeOfType<TimeoutException>();
                GetLifetime(client).IsCancellationRequested.Should().BeFalse();
                blockedStream.Entered.Task.IsCompleted.Should().BeFalse();
            }
            finally
            {
                Assert.True(writePermit.Writer.TryWrite(0));
            }
            blockedStream.Completion.SetResult();
            (await client.SendAsync(new byte[] { 2 }).WaitAsync(TimeSpan.FromSeconds(2))).Should().BeTrue();
            await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task SendAsync_CallerCancelsActiveWrite_MustFinishFrameWithoutClosingConnection()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var cancellation = new CancellationTokenSource())
        {
            var active = client.SendAsync(new byte[] { 1 }, cancellation.Token);
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            cancellation.Cancel();
            active.IsCompleted.Should().BeFalse();
            GetLifetime(client).IsCancellationRequested.Should().BeFalse();
            blockedStream.Completion.SetResult();
            (await active.WaitAsync(TimeSpan.FromSeconds(2))).Should().BeTrue();
            await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Theory]
    [InlineData(100, 5000, false)]
    [InlineData(100, 5000, true)]
    [InlineData(5000, 100, false)]
    [InlineData(5000, 100, true)]
    [InlineData(0, 100, false)]
    [InlineData(0, 100, true)]
    public async Task AskFrameAsync_QueuedWrite_UsesEarlierDeadlineWithoutLeakingPermit(
        int requestTimeoutMs, int sendTimeoutMs, bool serialized)
    {
        var (client, peer, originalStream, blockedStream) =
            await CreateBlockedWriterAsync(TimeSpan.FromMilliseconds(sendTimeoutMs));
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var connection = new TcpNodeTransportConnection(client,
            TimeSpan.FromMilliseconds(requestTimeoutMs), 1, NullLogger.Instance))
        {
            var writePermit = (Channel<byte>)typeof(TcpNodeClient)
                .GetField("_writePermit", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;
            await writePermit.Reader.ReadAsync();
            try
            {
                var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1,
                    ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
                Assert.True(MessagePacket.TryReadFrom(frame, out var request));
                var header = new MessageHeader { Type = MessageType.Request, MessageId = request.Header.MessageId };
                var pending = serialized
                    ? connection.AskSerializedFrameAsync(header, (writer, _) => writer.Write(frame), CancellationToken.None).AsTask()
                    : connection.AskFrameAsync(frame, CancellationToken.None).AsTask();
                Assert.Same(pending, await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(2))));
                Assert.IsType<TimeoutException>(await Record.ExceptionAsync(() => pending));
                Assert.False(blockedStream.Entered.Task.IsCompleted);
                Assert.True(connection.IsConnected);
            }
            finally
            {
                Assert.True(writePermit.Writer.TryWrite(0));
            }
            blockedStream.Completion.TrySetResult();
            Assert.True(await client.SendAsync(new byte[] { 2 }).WaitAsync(TimeSpan.FromSeconds(2)));
            await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(0, client.SendMemoryBudget.UsedBytes);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AskFrameAsync_DeadlineMustNotWaitForAnActiveWriteToFinish(bool requestTimeout, bool serialized)
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var cancellation = new CancellationTokenSource())
        using (var connection = new TcpNodeTransportConnection(client,
            requestTimeout ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(5), 1, NullLogger.Instance))
        {
            var frame = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1,
                ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
            Assert.True(MessagePacket.TryReadFrom(frame, out var request));
            var header = new MessageHeader(MessageType.Request, "Test", "Call") { MessageId = request.Header.MessageId };
            var pending = serialized
                ? connection.AskSerializedFrameAsync(header, (writer, _) => writer.Write(frame), cancellation.Token).AsTask()
                : connection.AskFrameAsync(frame, cancellation.Token).AsTask();
            try
            {
                await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                if (!requestTimeout) cancellation.Cancel();
                Assert.Same(pending, await Task.WhenAny(pending, Task.Delay(TimeSpan.FromSeconds(1))));
                var failure = await Record.ExceptionAsync(() => pending);
                if (requestTimeout) Assert.IsType<TimeoutException>(failure);
                else Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
                Assert.False(blockedStream.Completion.Task.IsCompleted);
                Assert.True(connection.IsConnected);
                var heldFrame = blockedStream.Buffer.ToArray();
                frame.AsSpan().Fill(0xEE);
                Assert.Equal(heldFrame, blockedStream.Buffer.ToArray());
            }
            finally
            {
                blockedStream.Completion.TrySetResult();
                await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
            }

            var nextFrame = NodeWireProtocol.BuildFrame(MessageType.Request, "Test", 1,
                ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);
            Assert.True(MessagePacket.TryReadFrom(nextFrame, out var packet));
            var response = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = packet.Header.MessageId };
            var next = connection.AskFrameAsync(nextFrame, CancellationToken.None).AsTask();
            await WriteFrameAsync(peer.GetStream(), EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(response), new byte[] { 42 }));
            Assert.Equal(new byte[] { 42 }, (await next.WaitAsync(TimeSpan.FromSeconds(2))).ToArray());
            await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
    }

    [Fact]
    public async Task GetSessionAsync_FailedOldConnectionCleanup_MustNotPoisonReplacement()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var transport = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        await transport.GetSessionAsync(ThreeNodeTcpTopology.NodeC, timeout.Token);
        var peers = (IDictionary)typeof(TcpNodeTransport)
            .GetField("_peers", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(transport)!;
        var state = peers[ThreeNodeTcpTopology.NodeC]!;
        var current = state.GetType().GetField("Current")!;
        var peer = current.GetValue(state)!;
        var old = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        var client = (TcpNodeClient)typeof(TcpNodeTransportConnection)
            .GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(old)!;
        using var registration = GetLifetime(client).Token.Register(() =>
            throw new InvalidOperationException("Controlled old-generation cleanup failure."));
        var cleanupFailure = await Record.ExceptionAsync(async () =>
            await old.CloseAsync().WaitAsync(timeout.Token));
        cleanupFailure.Should().BeOfType<AggregateException>();

        await transport.GetSessionAsync(ThreeNodeTcpTopology.NodeC, timeout.Token);

        current.GetValue(state).Should().NotBeSameAs(peer);
        (await topology.InvokeAsync("replacement", timeout.Token))
            .Should().Be("replacement|node-a>node-b>node-c");
    }

    [Fact]
    public async Task SendAsync_CompletedWrite_MustNotWaitForTheNextWriter()
    {
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync();
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var releaseNextWrite = new ManualResetEventSlim())
        {
            var nextWriteEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            blockedStream.OnWrite = count =>
            {
                if (count != 2) return;
                nextWriteEntered.TrySetResult();
                releaseNextWrite.Wait();
            };
            var first = client.SendAsync(new byte[] { 1 });
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var second = client.SendAsync(new byte[] { 2 });
            try
            {
                blockedStream.Completion.SetResult();
                await nextWriteEntered.Task.WaitAsync(TimeSpan.FromSeconds(2));
                Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(1)));
            }
            finally
            {
                releaseNextWrite.Set();
                await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(2));
                await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(2));
            }
        }
    }

    [Fact]
    public async Task SendAsync_QueuedBurstWithCancellation_MustDrainEachSurvivorOnceAndReturnOwnership()
    {
        const int count = 1024;
        var (client, peer, originalStream, blockedStream) = await CreateBlockedWriterAsync(sendQueueCapacity: count);
        using (client)
        using (peer)
        using (originalStream)
        using (blockedStream)
        using (var cancellation = new CancellationTokenSource())
        {
            var sends = new Task<bool>[count];
            sends[0] = client.SendAsync(BitConverter.GetBytes(0));
            await blockedStream.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
            try
            {
                for (var index = 1; index < count; index++)
                    sends[index] = client.SendAsync(BitConverter.GetBytes(index),
                        index % 2 == 0 ? cancellation.Token : CancellationToken.None);
                cancellation.Cancel();
                for (var index = 2; index < count; index += 2)
                {
                    var failure = await Record.ExceptionAsync(() => sends[index].WaitAsync(TimeSpan.FromSeconds(2)));
                    Assert.Equal(cancellation.Token, Assert.IsAssignableFrom<OperationCanceledException>(failure).CancellationToken);
                }
                Assert.Single(blockedStream.Frames);
                blockedStream.Completion.SetResult();
                Assert.True(await sends[0].WaitAsync(TimeSpan.FromSeconds(5)));
                for (var index = 1; index < count; index += 2)
                    Assert.True(await sends[index].WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.Equal(Enumerable.Range(0, count).Where(index => index == 0 || index % 2 != 0),
                    blockedStream.Frames.Select(frame => BitConverter.ToInt32(frame, FrameHeader.Size)).Order());
                Assert.Equal(0, client.SendMemoryBudget.UsedBytes);
                Assert.Equal(count, typeof(TcpNodeClient)
                    .GetField("_availableWriteSlots", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client));
                Assert.True(await client.SendAsync(new byte[] { 42 }).WaitAsync(TimeSpan.FromSeconds(2)));
            }
            finally
            {
                blockedStream.Completion.TrySetResult();
                await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class BlockedWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ReadOnlyMemory<byte> Buffer { get; private set; }
        public List<byte[]> Frames { get; } = new();
        public Action<int>? OnWrite { get; set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Buffer = buffer;
            Frames.Add(buffer.ToArray());
            OnWrite?.Invoke(Frames.Count);
            Entered.TrySetResult();
            return new ValueTask(Completion.Task);
        }
    }

    private static async Task CompleteServerHandshakeAsync(NetworkStream stream)
    {
        var requestHeader = new byte[FrameHeader.Size];
        await ReadExactlyAsync(stream, requestHeader);
        var bodyLength = BinaryPrimitives.ReadInt32LittleEndian(requestHeader.AsSpan(2, 4));
        var requestBody = new byte[bodyLength];
        await ReadExactlyAsync(stream, requestBody);
        var request = HandshakeMessage.FromBytes(requestBody);

        var response = HandshakeResponse.WithExtensions(
            accepted: true,
            serverProtocolVersion: ProtocolConstants.CurrentProtocolVersion,
            reason: null,
            extensions: request.Extensions).ToBytes();
        await WriteFrameAsync(
            stream,
            response,
            ProtocolConstants.HandshakeMessageId,
            ProtocolConstants.HandshakeResponseFlag);
    }

    private static async Task WriteFrameAsync(
        NetworkStream stream,
        byte[] body,
        ushort messageId = 0,
        ushort flags = 0)
    {
        var frame = new byte[FrameHeader.Size + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2), body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), messageId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), flags);
        body.CopyTo(frame, FrameHeader.Size);
        await stream.WriteAsync(frame);
    }

    private static async Task ReadExactlyAsync(NetworkStream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset));
            if (read == 0)
            {
                throw new IOException("测试连接在读取完整帧前关闭。");
            }

            offset += read;
        }
    }
}
