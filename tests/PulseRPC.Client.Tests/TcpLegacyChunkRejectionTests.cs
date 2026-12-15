using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using PulseRPC.Client.Transport;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class TcpLegacyChunkRejectionTests
{
    [Theory]
    [InlineData(0x0001)]
    [InlineData(0x0004)]
    [InlineData(0x0008)]
    [InlineData(0x0020)]
    public async Task UnsupportedFrameFlags_MustDisconnectBeforeReadingBody(ushort flags)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();

        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var testTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var releaseServer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverTask = RunServerAsync(listener, flags, releaseServer.Task, testTimeout.Token);

        using var transport = new TcpClientTransport(
            "legacy-chunk-test",
            new TcpTransportOptions
            {
                AutoReconnect = false,
                ConnectionTimeout = 2_000,
                MaxPacketSize = 64 * 1024,
            });

        var disconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        transport.StateChanged += (_, args) =>
        {
            if (args.CurrentState == ConnectionState.Disconnected)
            {
                disconnected.TrySetResult(true);
            }
        };

        try
        {
            await transport.ConnectAsync(IPAddress.Loopback.ToString(), port, testTimeout.Token);
            await disconnected.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            releaseServer.TrySetResult(true);
            await serverTask;
        }
    }

    private static async Task RunServerAsync(
        TcpListener listener,
        ushort flags,
        Task releaseTask,
        CancellationToken cancellationToken)
    {
        using var socket = await listener.AcceptSocketAsync(cancellationToken);
        await using var stream = new NetworkStream(socket, ownsSocket: false);

        var handshakeHeader = await ReadFrameHeaderAsync(stream, cancellationToken);
        Assert.Equal(ProtocolConstants.HandshakeMessageId, handshakeHeader.MessageId);
        var handshakeBody = await ReadExactAsync(stream, handshakeHeader.Length, cancellationToken);
        var handshake = HandshakeMessage.FromBytes(handshakeBody);

        var handshakeResponse = HandshakeResponse.WithExtensions(
            accepted: true,
            ProtocolConstants.CurrentProtocolVersion,
            reason: null,
            extensions: handshake.Extensions).ToBytes();
        await WriteFrameAsync(
            stream,
            handshakeResponse,
            ProtocolConstants.HandshakeMessageId,
            ProtocolConstants.HandshakeResponseFlag,
            cancellationToken);

        var header = new byte[FrameHeader.Size];
        BinaryPrimitives.WriteUInt16LittleEndian(header, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), 1024);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), flags);
        await stream.WriteAsync(header, cancellationToken);

        await releaseTask.WaitAsync(cancellationToken);
    }

    private static async Task<FrameHeader> ReadFrameHeaderAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        var bytes = await ReadExactAsync(stream, FrameHeader.Size, cancellationToken);
        return new FrameHeader(
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(0, 2)),
            BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(2, 4)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(6, 2)),
            BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(8, 2)));
    }

    private static async Task<byte[]> ReadExactAsync(
        Stream stream,
        int length,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[length];
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(offset), cancellationToken);
            if (read == 0)
            {
                throw new EndOfStreamException();
            }

            offset += read;
        }

        return buffer;
    }

    private static async Task WriteFrameAsync(
        Stream stream,
        byte[] body,
        ushort messageId,
        ushort flags,
        CancellationToken cancellationToken)
    {
        var frame = new byte[FrameHeader.Size + body.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(0, 2), ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(2, 4), body.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(6, 2), messageId);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(8, 2), flags);
        body.CopyTo(frame, FrameHeader.Size);
        await stream.WriteAsync(frame, cancellationToken);
    }
}
