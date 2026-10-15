using System.Net;
using System.Net.Sockets;
using System.Reflection;
using PulseRPC.Shared;
using PulseRPC.Shared.Kcp;
using Xunit;

namespace PulseRPC.Client.Tests;

public sealed class KcpReceiveRecursionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SynchronousCompletions_MustNotRecursivelyRearmReceive(bool firstReceiveIsPending)
    {
        using var transport = new TestTransport();
        using var source = new ReceiveSource(64, firstReceiveIsPending);
        SetOverrides(transport, source);

        transport.Start();
        if (firstReceiveIsPending) source.CompletePending();
        await source.BurstDrained.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(64 + (firstReceiveIsPending ? 1 : 0), source.EndCount);
        Assert.Equal(source.EndCount + 1, source.BeginCount);
        Assert.Equal(1, source.BufferCount);
        Assert.InRange(source.MaxDepth, 1, 2);

        transport.Dispose();
        source.CompletePending();
        await transport.UpdateTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task PendingReceiveCompletion_AfterDispose_MustNotRearm()
    {
        var transport = new TestTransport();
        using var source = new ReceiveSource(0, firstReceiveIsPending: true);
        SetOverrides(transport, source);
        transport.Start();

        transport.Dispose();
        source.CompletePending();

        Assert.Equal(1, source.BeginCount);
        Assert.Equal(0, source.EndCount);
        await transport.UpdateTask.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task LongSynchronousBurst_MustYieldBeforeBlockingTheUpdateLoopStarter()
    {
        using var transport = new TestTransport();
        using var source = new ReceiveSource(256, firstReceiveIsPending: false, blockAt: 65);
        SetOverrides(transport, source);
        var start = Task.Run(transport.Start);
        try
        {
            await source.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(3));
            // The receive seam holds call 65; a bounded batch must have returned
            // control to KcpUpdateLoopAsync rather than exhausting the whole burst.
            await start.WaitAsync(TimeSpan.FromMilliseconds(500));
        }
        finally
        {
            source.ReleaseBlockedReceive();
            await start.WaitAsync(TimeSpan.FromSeconds(3));
            await source.BurstDrained.Task.WaitAsync(TimeSpan.FromSeconds(3));
            transport.Dispose();
            source.CompletePending();
        }
        Assert.Equal(256, source.EndCount);
        Assert.Equal(257, source.BeginCount);
        Assert.Equal(1, source.BufferCount);
        Assert.InRange(source.MaxDepth, 1, 2);
    }

    private static void SetOverrides(TestTransport transport, ReceiveSource source)
    {
        // Shared grants friendship to the runtime Client, not to this test assembly.
        typeof(KcpTransport).GetProperty("BeginReceiveOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(transport, (Func<byte[], AsyncCallback, IAsyncResult>)source.Begin);
        typeof(KcpTransport).GetProperty("EndReceiveOverride", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(transport, (Func<IAsyncResult, SocketReceiveFromResult>)source.End);
    }

    private sealed class TestTransport : KcpTransport
    {
        public TestTransport() : base(new KcpTransportOptions { AutoReconnect = false })
        {
            _socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            _remoteEndpoint = new IPEndPoint(IPAddress.Loopback, 12345);
        }

        public override string Id => "receive-recursion";
        public Task UpdateTask => _updateTask!;
        public void Start()
        {
            _state = ConnectionState.Connected;
            _updateTask = KcpUpdateLoopAsync();
        }
    }

    private sealed class ReceiveSource(int synchronousCount, bool firstReceiveIsPending, int blockAt = 0) : IDisposable
    {
        private int _remaining = synchronousCount;
        private int _depth;
        private readonly HashSet<byte[]> _buffers = [];
        private readonly ManualResetEventSlim? _release = blockAt > 0 ? new(false) : null;
        private (ReceiveResult Result, AsyncCallback Callback)? _pending;
        public TaskCompletionSource BurstDrained { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int BeginCount { get; private set; }
        public int EndCount { get; private set; }
        public int MaxDepth { get; private set; }
        public int BufferCount => _buffers.Count;

        public IAsyncResult Begin(byte[] buffer, AsyncCallback callback)
        {
            BeginCount++;
            _buffers.Add(buffer);
            MaxDepth = Math.Max(MaxDepth, ++_depth);
            try
            {
                if (BeginCount == blockAt)
                {
                    Blocked.TrySetResult();
                    _release!.Wait();
                }
                var synchronous = !(firstReceiveIsPending && BeginCount == 1) && _remaining > 0;
                var result = new ReceiveResult(buffer, synchronous);
                if (synchronous)
                {
                    _remaining--;
                    callback(result);
                }
                else
                {
                    Assert.Null(_pending);
                    _pending = (result, callback);
                    if (_remaining == 0) BurstDrained.TrySetResult();
                }
                return result;
            }
            finally { _depth--; }
        }

        public SocketReceiveFromResult End(IAsyncResult result)
        {
            var receive = Assert.IsType<ReceiveResult>(result);
            Assert.True(receive.IsCompleted);
            Assert.False(receive.Ended);
            receive.Ended = true;
            EndCount++;
            return new SocketReceiveFromResult
            {
                ReceivedBytes = 0,
                RemoteEndPoint = new IPEndPoint(IPAddress.Loopback, 12345)
            };
        }

        public void CompletePending()
        {
            var pending = _pending!.Value;
            _pending = null;
            pending.Result.IsCompleted = true;
            pending.Callback(pending.Result);
        }

        public void ReleaseBlockedReceive() => _release?.Set();
        public void Dispose() => _release?.Dispose();
    }

    private sealed class ReceiveResult(byte[] buffer, bool synchronous) : IAsyncResult
    {
        public object AsyncState => buffer;
        public WaitHandle AsyncWaitHandle => throw new NotSupportedException();
        public bool CompletedSynchronously { get; } = synchronous;
        public bool IsCompleted { get; set; } = synchronous;
        public bool Ended { get; set; }
    }
}
