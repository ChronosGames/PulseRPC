using System.Diagnostics;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;
using PulseRPC.Client.Transport;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class KcpListenerReceivePumpTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynchronousReceiveBurst_MustUseBoundedStackAndOneBuffer(bool failReceive)
    {
        const int burstLength = 4096;
        var boundary = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var firstDepth = 0;
        var maximumGrowth = 0;
        var buffers = new HashSet<byte[]>(ReferenceEqualityComparer.Instance);
        var depthGuardTriggered = false;
        using var listener = new KcpServerListener(0, null, null, IPAddress.Loopback, (_, buffer, _, token) =>
        {
            var call = ++calls;
            var depth = new StackTrace().FrameCount;
            if (call == 1) firstDepth = depth;
            maximumGrowth = Math.Max(maximumGrowth, depth - firstDepth);
            Assert.True(MemoryMarshal.TryGetArray((ReadOnlyMemory<byte>)buffer, out var segment));
            buffers.Add(segment.Array!);
            // Stop the simulation before a broken implementation can overflow testhost's stack.
            if (maximumGrowth > 64 || call > burstLength)
            {
                depthGuardTriggered = maximumGrowth > 64;
                boundary.TrySetResult();
                return WaitForCancellationAsync(token);
            }
            if (failReceive)
                return ValueTask.FromException<SocketReceiveFromResult>(new SocketException((int)SocketError.ConnectionReset));
            buffer.Span[0] = (byte)call;
            return ValueTask.FromResult(new SocketReceiveFromResult
            {
                ReceivedBytes = 1,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 12345)
            });
        });

        try
        {
            await listener.StartAsync();
            await boundary.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(depthGuardTriggered, $"Synchronous receive re-entered with stack growth {maximumGrowth} frames.");
            Assert.Equal(burstLength + 1, calls);
            Assert.Single(buffers);
        }
        finally
        {
            await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task Stop_MustWaitForThePendingReceiveToReleaseItsBuffer()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completion = new TaskCompletionSource<SocketReceiveFromResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var receiveToken = CancellationToken.None;
        var calls = 0;
        using var listener = new KcpServerListener(0, null, null, IPAddress.Loopback, (_, _, _, token) =>
        {
            ++calls;
            receiveToken = token;
            entered.TrySetResult();
            return new ValueTask<SocketReceiveFromResult>(completion.Task);
        });

        Task? stop = null;
        try
        {
            await listener.StartAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = receiveToken.Register(() => cancelled.TrySetResult());
            stop = listener.StopAsync();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(receiveToken.IsCancellationRequested);
            Assert.Same(stop, listener.StopAsync());
            await Assert.ThrowsAsync<TimeoutException>(() => stop.WaitAsync(TimeSpan.FromMilliseconds(100)));
        }
        finally
        {
            completion.TrySetCanceled(receiveToken);
            await (stop ?? listener.StopAsync()).WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(1, calls);
        Assert.False(listener.IsListening);
    }

    [Theory]
    [InlineData(SocketError.ConnectionReset, false)]
    [InlineData(SocketError.ConnectionReset, true)]
    [InlineData(SocketError.ConnectionAborted, false)]
    [InlineData(SocketError.ConnectionAborted, true)]
    [InlineData(SocketError.MessageSize, false)]
    [InlineData(SocketError.MessageSize, true)]
    public async Task TransientReceiveFailure_MustResumeRealHandshakeAndBidirectionalPayload(
        SocketError error, bool asynchronousFailure)
    {
        var initial = new TaskCompletionSource<SocketReceiveFromResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accepted = new TaskCompletionSource<KcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var clientReceived = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        using var listener = new KcpServerListener(0, null, null, IPAddress.Loopback, (socket, buffer, endpoint, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1)
                return asynchronousFailure ? new ValueTask<SocketReceiveFromResult>(initial.Task)
                    : ValueTask.FromException<SocketReceiveFromResult>(new SocketException((int)error));
            resumed.TrySetResult();
            return socket.ReceiveFromAsync(buffer, SocketFlags.None, endpoint, token);
        });
        listener.ConnectionAccepted += (_, args) =>
        {
            var server = Assert.IsType<KcpServerTransport>(args.Transport);
            server.DataReceived += (_, data) => serverReceived.TrySetResult(data.Data.ToArray());
            accepted.TrySetResult(server);
        };
        using var client = new KcpClientTransport("receive-pump", new KcpTransportOptions
        {
            Interval = 5, HandshakeRetryCount = 1, HandshakeTimeout = 1000,
            EnableNetworkDiagnostics = false
        });
        client.DataReceived += (_, data) => clientReceived.TrySetResult(data.Data.ToArray());
        try
        {
            await listener.StartAsync();
            if (asynchronousFailure) initial.SetException(new SocketException((int)error));
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await client.ConnectAsync(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndPoint).Port);
            var server = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var payload = Enumerable.Range(0, 8192).Select(value => (byte)value).ToArray();
            Assert.True(await client.SendAsync(payload));
            Assert.Equal(payload, await serverReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.True(await server.SendAsync(payload));
            Assert.Equal(payload, await clientReceived.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await client.DisconnectAsync();
        }
        finally
        {
            await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(SocketError.AccessDenied)]
    [InlineData(SocketError.InvalidArgument)]
    [InlineData(SocketError.OperationAborted)]
    public async Task PermanentReceiveFailure_MustStopWithoutRetryOrWaitingOnItsOwnLoop(SocketError error)
    {
        var logger = new CaptureLogger();
        var calls = 0;
        var failure = new SocketException((int)error);
        using var listener = new KcpServerListener(0, null, logger, IPAddress.Loopback, (_, _, _, token) =>
        {
            if (Interlocked.Increment(ref calls) == 1) throw failure;
            return WaitForCancellationAsync(token);
        });
        await listener.StartAsync();
        Assert.Same(failure, await logger.Error.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, Volatile.Read(ref calls));
        Assert.False(listener.IsListening);
        Assert.Same(failure, Assert.Single(logger.Exceptions));
    }

    [Fact]
    public async Task ReceiveLoop_MustNotRequireTheStartingSynchronizationContextToPump()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = new NonPumpingContext();
        using var listener = new KcpServerListener(0, null, null, IPAddress.Loopback, (_, _, _, token) =>
        {
            entered.TrySetResult();
            return WaitForCancellationAsync(token);
        });
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            Assert.True(listener.StartAsync().IsCompletedSuccessfully);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, context.Posts);
    }

    [Fact]
    public async Task AcceptedCallback_CanDisposeWithoutSelfJoinWhileExternalDisposeStillDrains()
    {
        var callbackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackDisposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rescue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var leaveCallback = new ManualResetEventSlim();
        using var listener = new KcpServerListener(0);
        using var client = new KcpClientTransport("callback-dispose", new KcpTransportOptions
        {
            AutoReconnect = false, HandshakeRetryCount = 1, HandshakeTimeout = 1000, EnableNetworkDiagnostics = false
        });
        var lifetime = (CancellationTokenSource)typeof(KcpServerListener)
            .GetField("_cts", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(listener)!;
        Exception? callbackFailure = null;
        listener.ConnectionAccepted += (_, _) =>
        {
            callbackEntered.TrySetResult();
            try
            {
                listener.Dispose();
                _ = lifetime.Token; // The receive callback still owns the listener's resources.
                callbackDisposed.TrySetResult();
                if (!leaveCallback.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("The test did not release the accepted callback.");
            }
            catch (Exception exception)
            {
                callbackFailure = exception;
                callbackDisposed.TrySetException(exception);
            }
            finally
            {
                callbackExited.TrySetResult();
            }
        };
        await listener.StartAsync();
        var listenField = typeof(KcpServerListener).GetField("_listenTask", BindingFlags.NonPublic | BindingFlags.Instance)!;
        var actualReceive = (Task)listenField.GetValue(listener)!;
        // Preserve the real join, with an emergency escape used only after an assertion
        // fails. A self-join regression must fail this test without hanging testhost.
        listenField.SetValue(listener, JoinOrRescueAsync(actualReceive, rescue.Task));
        var connect = client.ConnectAsync(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndPoint).Port);
        Task? externalDispose = null;
        var assertionsPassed = false;
        try
        {
            await callbackEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await callbackDisposed.Task.WaitAsync(TimeSpan.FromSeconds(1));
            var externalEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            externalDispose = Task.Run(() =>
            {
                externalEntered.SetResult();
                listener.Dispose();
            });
            await externalEntered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Assert.ThrowsAsync<TimeoutException>(() => externalDispose.WaitAsync(TimeSpan.FromMilliseconds(100)));
            Assert.False(rescue.Task.IsCompleted);
            Assert.Null(callbackFailure);
            assertionsPassed = true;
        }
        finally
        {
            leaveCallback.Set();
            if (!assertionsPassed) rescue.TrySetResult();
            await callbackExited.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await Record.ExceptionAsync(async () => await callbackDisposed.Task);
            await actualReceive.WaitAsync(TimeSpan.FromSeconds(3));
            if (externalDispose is not null) await externalDispose.WaitAsync(TimeSpan.FromSeconds(3));
            await Record.ExceptionAsync(async () => await connect.WaitAsync(TimeSpan.FromSeconds(3)));
        }
        Assert.Throws<ObjectDisposedException>(() => _ = lifetime.Token);

        static async Task JoinOrRescueAsync(Task receive, Task emergency)
        {
            var finished = await Task.WhenAny(receive, emergency);
            await finished;
        }
    }

    private static async ValueTask<SocketReceiveFromResult> WaitForCancellationAsync(CancellationToken token)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, token);
        throw new InvalidOperationException("The receive must be cancelled before returning.");
    }

    [Theory]
    [InlineData(ConnectionState.Disconnecting)]
    [InlineData(ConnectionState.Disconnected)]
    public async Task ShutdownStateCallback_CanDisposeListenerWithoutJoiningItsOwnClose(ConnectionState state)
    {
        var accepted = new TaskCompletionSource<KcpServerTransport>(TaskCreationOptions.RunContinuationsAsynchronously);
        var disconnecting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callbackReturned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allowUpdateJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rescue = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var listener = new KcpServerListener(0);
        using var client = new KcpClientTransport("shutdown-callback", new KcpTransportOptions
        {
            AutoReconnect = false, HandshakeRetryCount = 1, HandshakeTimeout = 1000, EnableNetworkDiagnostics = false
        });
        listener.ConnectionAccepted += (_, args) => accepted.TrySetResult((KcpServerTransport)args.Transport);
        await listener.StartAsync();
        await client.ConnectAsync(IPAddress.Loopback.ToString(), ((IPEndPoint)listener.LocalEndPoint).Port);
        var server = await accepted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var listenField = typeof(KcpServerListener).GetField("_listenTask", flags)!;
        var stopField = typeof(KcpServerListener).GetField("_stopTask", flags)!;
        var updateField = typeof(KcpServerTransport).GetField("_updateTask", flags)!;
        var lifetime = (CancellationTokenSource)typeof(KcpServerListener).GetField("_cts", flags)!.GetValue(listener)!;
        var receive = (Task)listenField.GetValue(listener)!;
        var update = (Task)updateField.GetValue(server)!;
        listenField.SetValue(listener, JoinThenGateAsync(receive, allowClose.Task));
        updateField.SetValue(server, JoinThenGateAsync(update, allowUpdateJoin.Task));
        server.StateChanged += (_, args) =>
        {
            if (args.CurrentState == ConnectionState.Disconnecting) disconnecting.TrySetResult();
            if (args.CurrentState != state) return;
            try
            {
                listener.Dispose();
                _ = lifetime.Token;
                callbackReturned.TrySetResult();
            }
            catch (Exception exception)
            {
                callbackReturned.TrySetException(exception);
            }
        };
        var stop = listener.StopAsync();
        // Keep the real stop dependency. Only a failed assertion releases the rescue,
        // so the original self-join can be reported without a stranded testhost thread.
        stopField.SetValue(listener, JoinOrRescueAsync(stop, rescue.Task));
        var assertionsPassed = false;
        try
        {
            allowClose.SetResult();
            await disconnecting.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (state == ConnectionState.Disconnected)
                await Assert.ThrowsAsync<TimeoutException>(() => stop.WaitAsync(TimeSpan.FromMilliseconds(100)));
            allowUpdateJoin.SetResult();
            await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(1));
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(rescue.Task.IsCompleted);
            assertionsPassed = true;
        }
        finally
        {
            allowClose.TrySetResult();
            allowUpdateJoin.TrySetResult();
            if (!assertionsPassed) rescue.TrySetResult();
            await stop.WaitAsync(TimeSpan.FromSeconds(3));
            await Record.ExceptionAsync(async () => await callbackReturned.Task.WaitAsync(TimeSpan.FromSeconds(3)));
            await receive.WaitAsync(TimeSpan.FromSeconds(3));
            await update.WaitAsync(TimeSpan.FromSeconds(3));
        }
        listener.Dispose();
        Assert.Throws<ObjectDisposedException>(() => _ = lifetime.Token);

        static async Task JoinThenGateAsync(Task actual, Task gate)
        {
            await actual;
            await gate;
        }

        static async Task JoinOrRescueAsync(Task actual, Task emergency)
        {
            await await Task.WhenAny(actual, emergency);
        }
    }

    private sealed class NonPumpingContext : SynchronizationContext
    {
        public int Posts;
        public override void Post(SendOrPostCallback callback, object? state) => Interlocked.Increment(ref Posts);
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
