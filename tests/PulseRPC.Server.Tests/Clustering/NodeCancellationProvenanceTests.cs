using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public class NodeCancellationProvenanceTests
{
    [Fact]
    public async Task RequestDeadline_RacingCallerCancellation_MustNotExposeOwnedLinkedToken()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient();
        var deadline = TimeSpan.FromMilliseconds(100);
        using var connection = new TcpNodeTransportConnection(client, deadline, 1, NullLogger.Instance);
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var stream = peer.GetStream();
        await CompleteServerHandshakeAsync(stream).WaitAsync(TimeSpan.FromSeconds(5));
        await connect.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            // Bounded behavioral race coverage, not a deterministic reproduction of
            // cancellation changing between two adjacent exception-filter reads.
            for (var iteration = 0; iteration < 16; iteration++)
            {
                using var caller = new CancellationTokenSource();
                var started = Stopwatch.GetTimestamp();
                var request = CreateRequest();
                var pending = connection.AskFrameAsync(request, caller.Token).AsTask();
                Assert.Equal(request, await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(5)));
                var remaining = deadline - Stopwatch.GetElapsedTime(started)
                    + TimeSpan.FromMilliseconds(iteration % 3 - 1);
                caller.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
                var error = await Record.ExceptionAsync(() => pending.WaitAsync(TimeSpan.FromSeconds(5)));
                AssertCallerCancellationOrDeadline(error, caller.Token);
            }

            // Every raced request must return its sole pending permit, without closing
            // the already-written connection or replaying a timed-out frame.
            var next = CreateRequest();
            var nextCall = connection.AskFrameAsync(next, CancellationToken.None).AsTask();
            Assert.Equal(next, await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(MessagePacket.TryReadFrom(next, out var packet));
            var header = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = packet.Header.MessageId };
            await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(header), new byte[] { 42 }));
            Assert.Equal(new byte[] { 42 }, (await nextCall.WaitAsync(TimeSpan.FromSeconds(5))).ToArray());
        }
        finally
        {
            await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task ConnectDeadline_RacingCallerCancellation_MustNotExposeOwnedLinkedToken()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var deadline = TimeSpan.FromMilliseconds(200);
        for (var iteration = 0; iteration < 8; iteration++)
        {
            using var client = CreateClient(deadline);
            using var caller = new CancellationTokenSource();
            var started = Stopwatch.GetTimestamp();
            var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, caller.Token);
            using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await ReadWirePayloadAsync(peer.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
            var remaining = deadline - Stopwatch.GetElapsedTime(started)
                + TimeSpan.FromMilliseconds(iteration % 3 - 1);
            caller.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            try
            {
                var error = await Record.ExceptionAsync(() => connect.WaitAsync(TimeSpan.FromSeconds(5)));
                AssertCallerCancellationOrDeadline(error, caller.Token);
            }
            finally
            {
                await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private static void AssertCallerCancellationOrDeadline(Exception? error, CancellationToken callerToken)
    {
        if (error is TimeoutException timeout)
        {
            // A watchdog timeout is not an acceptable substitute for the owner's deadline.
            Assert.IsAssignableFrom<OperationCanceledException>(timeout.InnerException);
            return;
        }

        var canceled = Assert.IsAssignableFrom<OperationCanceledException>(error);
        Assert.Equal(callerToken, canceled.CancellationToken);
    }

    [Fact]
    public async Task ClientHandshake_CallerCancellation_PreservesCallerToken()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient();
        using var caller = new CancellationTokenSource();
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, caller.Token);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await ReadWirePayloadAsync(peer.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));

        caller.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => connect.WaitAsync(TimeSpan.FromSeconds(5)));
        await client.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(caller.Token, error.CancellationToken);
        Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
    }

    [Fact]
    public async Task SentRequest_CallerCancellation_PreservesCallerTokenAndConnectionRemainsUsable()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = CreateClient();
        using var connection = new TcpNodeTransportConnection(client, TimeSpan.FromSeconds(30), 1, NullLogger.Instance);
        using var caller = new CancellationTokenSource();
        var connect = client.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, CancellationToken.None);
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var stream = peer.GetStream();
        await CompleteServerHandshakeAsync(stream).WaitAsync(TimeSpan.FromSeconds(5));
        await connect.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var request = CreateRequest();
            var pending = connection.AskFrameAsync(request, caller.Token).AsTask();
            Assert.Equal(request, await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(5)));
            caller.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => pending.WaitAsync(TimeSpan.FromSeconds(5)));

            // A canceled response wait must release its only pending slot, without replaying
            // the first request or closing a connection that has already written a full frame.
            var next = CreateRequest();
            var nextCall = connection.AskFrameAsync(next, CancellationToken.None).AsTask();
            Assert.Equal(next, await ReadWirePayloadAsync(stream).WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(MessagePacket.TryReadFrom(next, out var packet));
            var header = new MessageHeader(MessageType.Response, "Test", "Call") { MessageId = packet.Header.MessageId };
            await WriteFrameAsync(stream, EnvelopeRelay.WriteFrame(ReadOnlyEnvelopeHeader.FromHeader(header), new byte[] { 42 }));
            Assert.Equal(new byte[] { 42 }, (await nextCall.WaitAsync(TimeSpan.FromSeconds(5))).ToArray());

            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
        }
        finally
        {
            await connection.CloseAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetSession_CallerCancellation_PreservesCallerTokenAcrossOwnedLinks(bool waitForPeerGate)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        await using var transport = new TcpNodeTransport(
            new FixedResolver(endpoint), Substitute.For<INodeAuthenticator>(),
            Options.Create(new ClusterTopologyOptions { LocalNodeId = "local" }),
            Options.Create(new TcpNodeTransportOptions
            {
                SecurityMode = NodeTransportSecurityMode.InsecureDevelopment,
                ConnectTimeout = TimeSpan.FromSeconds(30),
                RequestTimeout = TimeSpan.FromSeconds(30),
            }), NullLogger<TcpNodeTransport>.Instance);
        using var firstCaller = new CancellationTokenSource();
        using var waitingCaller = new CancellationTokenSource();
        var first = transport.GetSessionAsync("remote", firstCaller.Token).AsTask();
        using var peer = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await ReadWirePayloadAsync(peer.GetStream()).WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            var testedCaller = waitForPeerGate ? waitingCaller : firstCaller;
            var tested = waitForPeerGate
                ? transport.GetSessionAsync("remote", testedCaller.Token).AsTask()
                : first;
            Assert.False(tested.IsCompleted);
            testedCaller.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => tested.WaitAsync(TimeSpan.FromSeconds(5)));

            Assert.Equal(testedCaller.Token, error.CancellationToken);
            Assert.IsAssignableFrom<OperationCanceledException>(error.InnerException);
            if (waitForPeerGate) Assert.False(first.IsCompleted);
        }
        finally
        {
            firstCaller.Cancel();
            await Record.ExceptionAsync(() => first.WaitAsync(TimeSpan.FromSeconds(5)));
        }
    }

    private static byte[] CreateRequest() => NodeWireProtocol.BuildFrame(
        MessageType.Request, "Test", 1, ReadOnlyMemory<byte>.Empty, MessageFlags.RequireResponse);

    private static TcpNodeClient CreateClient(TimeSpan? connectTimeout = null) => new(
        $"cancel-{Guid.NewGuid():N}", new TcpTransportOptions
        {
            RecvBufferSize = 1024, SendBufferSize = 1024, SendQueueCapacity = 4, MaxPacketSize = 4096,
        }, connectTimeout ?? TimeSpan.FromSeconds(30), NullLogger.Instance);

    private static async Task CompleteServerHandshakeAsync(NetworkStream stream)
    {
        var request = HandshakeMessage.FromBytes(await ReadWirePayloadAsync(stream));
        var response = HandshakeResponse.WithExtensions(true, ProtocolConstants.CurrentProtocolVersion,
            null, request.Extensions).ToBytes();
        await WriteFrameAsync(stream, response, ProtocolConstants.HandshakeMessageId, ProtocolConstants.HandshakeResponseFlag);
    }

    private static async Task<byte[]> ReadWirePayloadAsync(NetworkStream stream)
    {
        var header = new byte[FrameHeader.Size];
        await stream.ReadExactlyAsync(header);
        var body = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2, 4))];
        await stream.ReadExactlyAsync(body);
        return body;
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte[] body, ushort messageId = 0, ushort flags = 0)
    {
        var frame = new byte[FrameHeader.Size + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2), body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6), messageId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8), flags);
        body.CopyTo(frame, FrameHeader.Size);
        await stream.WriteAsync(frame);
    }

    private sealed class FixedResolver(IPEndPoint endpoint) : INodeEndpointResolver
    {
        public bool TryResolve(string nodeId, out NodeEndpoint result)
        {
            result = new NodeEndpoint(endpoint.Address.ToString(), endpoint.Port);
            return true;
        }
    }
}
