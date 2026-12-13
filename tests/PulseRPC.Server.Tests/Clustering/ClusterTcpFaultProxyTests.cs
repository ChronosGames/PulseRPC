using System.Net;
using System.Net.Sockets;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ClusterTcpFaultProxyTests
{
    [Theory]
    [InlineData(SocketError.ConnectionReset, false)]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, false)]
    [InlineData(SocketError.ConnectionAborted, true)]
    public async Task TransientAcceptFailure_MustContinueForwardingAndDispose(SocketError error, bool asynchronousFailure)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var backend = new TcpListener(IPAddress.Loopback, 0);
        backend.Start();
        var firstAccept = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptingAgain = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowBackendClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var failure = new SocketException((int)error);
        var proxy = new ClusterTcpFaultProxy(((IPEndPoint)backend.LocalEndpoint).Port, (listener, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return asynchronousFailure ? new ValueTask<TcpClient>(firstAccept.Task) : ValueTask.FromException<TcpClient>(failure);
            acceptingAgain.TrySetResult();
            return listener.AcceptTcpClientAsync(token);
        });
        var disposeAttempted = false;
        Task? echo = null;
        try
        {
            if (asynchronousFailure) firstAccept.SetException(failure);
            await acceptingAgain.Task.WaitAsync(TimeSpan.FromSeconds(3));
            echo = EchoOnceAsync(backend, allowBackendClose.Task, deadline.Token);
            using var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, proxy.Port, deadline.Token);
            byte[] payload = [3, 1, 4, 1, 5, 9, 2, 6];
            var returned = new byte[payload.Length];
            await client.GetStream().WriteAsync(payload, deadline.Token);
            await client.GetStream().ReadExactlyAsync(returned, deadline.Token);
            Assert.Equal(payload, returned);
            Assert.Equal(1, proxy.AcceptedConnections);
            allowBackendClose.TrySetResult();
            await echo;
            disposeAttempted = true;
            await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, proxy.ActiveConnections);
        }
        finally
        {
            deadline.Cancel();
            backend.Stop();
            if (!disposeAttempted)
            {
                // Cleanup must not replace the assertion failure on the old broken accept loop.
                try { await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
                catch (SocketException) { }
            }
            if (echo is not null)
            {
                try { await echo; }
                catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException or ObjectDisposedException) { }
            }
        }
    }

    [Theory]
    [InlineData(SocketError.AccessDenied)]
    [InlineData(SocketError.InvalidArgument)]
    public async Task UnrelatedAcceptFailure_MustRemainVisibleWithoutRetry(SocketError error)
    {
        var calls = 0;
        var failure = new SocketException((int)error);
        var proxy = new ClusterTcpFaultProxy(1, async (_, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                throw failure;

            // An accidentally broadened retry must fail the test, not spin in the constructor.
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("A stopped accept must have been cancelled.");
        });

        var observed = await Assert.ThrowsAsync<SocketException>(
            () => proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Same(failure, observed);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Dispose_CancelsPendingAcceptAndDoesNotRetryShutdown()
    {
        var calls = 0;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = new ClusterTcpFaultProxy(1, async (_, token) =>
        {
            Interlocked.Increment(ref calls);
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            throw new InvalidOperationException("A pending accept must have been cancelled.");
        });

        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await proxy.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(1, calls);
        Assert.Equal(0, proxy.ActiveConnections);
    }

    private static async Task EchoOnceAsync(TcpListener backend, Task allowClose, CancellationToken cancellationToken)
    {
        using var peer = await backend.AcceptTcpClientAsync(cancellationToken);
        var bytes = new byte[8];
        await peer.GetStream().ReadExactlyAsync(bytes, cancellationToken);
        await peer.GetStream().WriteAsync(bytes, cancellationToken);
        await allowClose.WaitAsync(cancellationToken);
    }
}
