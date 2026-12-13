using System.Net;
using System.Net.Sockets;
using FluentAssertions;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ClusterSoakShutdownTests
{
    [Fact]
    public async Task Shutdown_WaitsForWorkersBeforeDisconnecting_WhenSynchronousCancellationIsStillNotifying()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var pair = await ProxyPair.CreateAsync(deadline.Token);
        using var run = new CancellationTokenSource();
        using var releaseCallback = new ManualResetEventSlim();
        var enteredCallback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerSawCancellation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWorker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationFinished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var workerRegistration = run.Token.Register(() => workerSawCancellation.TrySetResult());
        // Cancellation callbacks run in LIFO order. Hold synchronous Cancel before it
        // can notify the worker, exactly as CancelAfter's timer callback can be delayed.
        using var blockingRegistration = run.Token.Register(() =>
        {
            enteredCallback.TrySetResult();
            if (!releaseCallback.Wait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Test did not release the controlled cancellation callback.");
        });
        async Task WorkerAsync()
        {
            await workerSawCancellation.Task;
            await releaseWorker.Task;
        }
        var worker = WorkerAsync();
        var cancelThread = new Thread(() =>
        {
            try { run.Cancel(); cancellationFinished.TrySetResult(); }
            catch (Exception error) { cancellationFinished.TrySetException(error); }
        }) { IsBackground = true, Name = "soak-shutdown-cancellation" };
        Task? shutdown = null;
        try
        {
            cancelThread.Start();
            await enteredCallback.Task.WaitAsync(deadline.Token);
            run.IsCancellationRequested.Should().BeTrue();
            workerSawCancellation.Task.IsCompleted.Should().BeFalse();

            shutdown = ClusterRpcSoak.StopWorkersAsync(run, [worker], pair.Proxy, TimeSpan.FromSeconds(10));
            // IsClosed changes synchronously when the real accepted socket is disposed;
            // no packet delivery delay or millisecond performance threshold is involved.
            pair.AcceptedHandle.IsClosed.Should().BeFalse("shutdown must first drain workers, even when CancelAsync returns before another Cancel finishes");
            shutdown.IsCompleted.Should().BeFalse();

            releaseCallback.Set();
            await cancellationFinished.Task.WaitAsync(deadline.Token);
            await workerSawCancellation.Task.WaitAsync(deadline.Token);
            pair.AcceptedHandle.IsClosed.Should().BeFalse("a notified worker may still be unwinding its current RPC");
            releaseWorker.TrySetResult();
            await shutdown.WaitAsync(deadline.Token);
            pair.AcceptedHandle.IsClosed.Should().BeTrue();
        }
        finally
        {
            releaseCallback.Set();
            releaseWorker.TrySetResult();
            await cancellationFinished.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (shutdown is not null) await shutdown.WaitAsync(TimeSpan.FromSeconds(5));
            cancelThread.Join(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Shutdown_PropagatesWorkerFailure_AndClosesProxyConnection()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pair = await ProxyPair.CreateAsync(deadline.Token);
        using var run = new CancellationTokenSource();
        var failure = new InvalidOperationException("controlled worker failure");

        var shutdown = () => ClusterRpcSoak.StopWorkersAsync(
            run, [Task.FromException(failure)], pair.Proxy, TimeSpan.FromSeconds(5));
        var thrown = await shutdown.Should().ThrowAsync<InvalidOperationException>();
        thrown.Which.Should().BeSameAs(failure);
        pair.AcceptedHandle.IsClosed.Should().BeTrue();
    }

    [Fact]
    public async Task Shutdown_PropagatesTimeout_AndClosesProxyConnection()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var pair = await ProxyPair.CreateAsync(deadline.Token);
        using var run = new CancellationTokenSource();
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var shutdown = () => ClusterRpcSoak.StopWorkersAsync(run, [worker.Task], pair.Proxy, TimeSpan.Zero);
            await shutdown.Should().ThrowAsync<TimeoutException>();
            pair.AcceptedHandle.IsClosed.Should().BeTrue();
        }
        finally
        {
            worker.TrySetResult();
        }
    }

    private sealed class ProxyPair : IAsyncDisposable
    {
        private readonly TcpListener _target;
        private readonly TcpClient _caller;
        private readonly TcpClient _server;
        public ClusterTcpFaultProxy Proxy { get; }
        public SafeSocketHandle AcceptedHandle { get; }

        private ProxyPair(TcpListener target, TcpClient caller, TcpClient server,
            ClusterTcpFaultProxy proxy, SafeSocketHandle acceptedHandle)
        {
            _target = target;
            _caller = caller;
            _server = server;
            Proxy = proxy;
            AcceptedHandle = acceptedHandle;
        }

        public static async Task<ProxyPair> CreateAsync(CancellationToken token)
        {
            var target = new TcpListener(IPAddress.Loopback, 0);
            target.Start();
            var accepted = new TaskCompletionSource<TcpClient>(TaskCreationOptions.RunContinuationsAsynchronously);
            var proxy = new ClusterTcpFaultProxy(((IPEndPoint)target.LocalEndpoint).Port,
                async (listener, cancellationToken) =>
                {
                    var incoming = await listener.AcceptTcpClientAsync(cancellationToken);
                    accepted.TrySetResult(incoming);
                    return incoming;
                });
            var caller = new TcpClient();
            TcpClient? server = null;
            try
            {
                var serverAccept = target.AcceptTcpClientAsync(token);
                await caller.ConnectAsync(IPAddress.Loopback, proxy.Port, token);
                server = await serverAccept;
                // Round trip guarantees registration and both forwarding pumps are live.
                await caller.GetStream().WriteAsync(new byte[] { 42 }, token);
                var buffer = new byte[1];
                await server.GetStream().ReadExactlyAsync(buffer, token);
                await server.GetStream().WriteAsync(buffer, token);
                await caller.GetStream().ReadExactlyAsync(buffer, token);
                buffer[0].Should().Be(42);
                var incoming = await accepted.Task.WaitAsync(token);
                return new ProxyPair(target, caller, server, proxy, incoming.Client.SafeHandle);
            }
            catch
            {
                caller.Dispose();
                server?.Dispose();
                target.Stop();
                await proxy.DisposeAsync();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            _caller.Dispose();
            _server.Dispose();
            _target.Stop();
            await Proxy.DisposeAsync();
        }
    }
}
