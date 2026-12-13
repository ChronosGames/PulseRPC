using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Client.Transport;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class TcpServerListenerAcceptTests
{
    [Theory]
    [InlineData(SocketError.ConnectionReset, false, false)]
    [InlineData(SocketError.ConnectionReset, false, true)]
    [InlineData(SocketError.ConnectionReset, true, false)]
    [InlineData(SocketError.ConnectionReset, true, true)]
    [InlineData(SocketError.ConnectionAborted, false, false)]
    [InlineData(SocketError.ConnectionAborted, false, true)]
    [InlineData(SocketError.ConnectionAborted, true, false)]
    [InlineData(SocketError.ConnectionAborted, true, true)]
    public async Task TransientAcceptFailure_MustAcceptAndHandshakeNextConnection(
        SocketError error, bool asynchronousFailure, bool nodeClient)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var firstAccept = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptingAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource<TcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = new TcpTransportOptions { UseCompression = true, CompressionThreshold = 256 };
        var failure = new SocketException((int)error);
        var calls = 0;
        var acceptedCount = 0;
        using var listener = new TcpServerListener(0, options, null, IPAddress.Loopback, (socketListener, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                if (asynchronousFailure)
                    return new ValueTask<TcpClient>(firstAccept.Task);
                throw failure;
            }

            acceptingAgain.TrySetResult();
            return socketListener.AcceptTcpClientAsync(token);
        });
        TcpServerTransport? server = null;
        listener.ConnectionAccepted += (_, args) =>
        {
            server = Assert.IsType<TcpServerTransport>(args.Transport);
            server.DataReceived += (_, data) => serverReceived.TrySetResult(data.Data.ToArray());
            Interlocked.Increment(ref acceptedCount);
            accepted.TrySetResult(server);
        };

        try
        {
            await listener.StartAsync(deadline.Token);
            if (asynchronousFailure)
                firstAccept.SetException(failure);
            await acceptingAgain.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(listener.IsListening);
            var endpoint = (IPEndPoint)listener.LocalEndPoint;
            using TcpTransport client = nodeClient
                ? new TcpNodeClient("accept-node", options, TimeSpan.FromSeconds(3), NullLogger.Instance)
                : new TcpClientTransport("accept-client", options);
            client.DataReceived += (_, data) => clientReceived.TrySetResult(data.Data.ToArray());
            try
            {
                // Both production clients wait for the transport handshake to complete.
                // Node authentication is a later layer and is not part of this listener test.
                if (client is TcpNodeClient node)
                    await node.ConnectAsync(endpoint.Address.ToString(), endpoint.Port, deadline.Token);
                else
                    await ((TcpClientTransport)client).ConnectAsync(endpoint.Address.ToString(), endpoint.Port, deadline.Token);

                var connected = await accepted.Task.WaitAsync(deadline.Token);
                var payload = Enumerable.Repeat((byte)0x5A, 4096).ToArray();
                Assert.True(await client.SendAsync(payload, deadline.Token));
                Assert.Equal(payload, await serverReceived.Task.WaitAsync(deadline.Token));
                Assert.True(await connected.SendAsync(payload, deadline.Token));
                Assert.Equal(payload, await clientReceived.Task.WaitAsync(deadline.Token));
                Assert.Equal(1, Volatile.Read(ref acceptedCount));
            }
            finally
            {
                if (client is TcpNodeClient node)
                    await node.CloseAsync().WaitAsync(TimeSpan.FromSeconds(3));
                else
                    await ((TcpClientTransport)client).DisconnectAsync();
            }
        }
        finally
        {
            await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            server?.Dispose();
        }

        Assert.False(listener.IsListening);
    }

    [Theory]
    [InlineData(SocketError.AccessDenied)]
    [InlineData(SocketError.InvalidArgument)]
    public async Task UnrelatedAcceptFailure_MustRemainLoggedWithoutRetry(SocketError error)
    {
        var calls = 0;
        var failure = new SocketException((int)error);
        var logger = new CaptureLogger();
        using var listener = new TcpServerListener(0, null, logger, IPAddress.Loopback, async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw failure;

            // An accidentally broadened retry must fail the test, not spin forever.
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("A stopped accept must have been cancelled.");
        });

        try
        {
            await listener.StartAsync();
            Assert.Same(failure, await logger.Error.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        finally
        {
            await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Same(failure, Assert.Single(logger.Exceptions));
        Assert.False(listener.IsListening);
    }

    [Fact]
    public async Task Stop_CancelsPendingAcceptWithoutRetryOrErrorLog()
    {
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new CaptureLogger();
        using var listener = new TcpServerListener(0, null, logger, IPAddress.Loopback, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("A stopped accept must have been cancelled.");
        });

        await listener.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.Empty(logger.Exceptions);
        Assert.False(listener.IsListening);
    }

    private sealed class CaptureLogger : ILogger
    {
        public ConcurrentQueue<Exception> Exceptions { get; } = new();
        public TaskCompletionSource<Exception> Error { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error && exception is not null)
            {
                Exceptions.Enqueue(exception);
                Error.TrySetResult(exception);
            }
        }
    }
}
