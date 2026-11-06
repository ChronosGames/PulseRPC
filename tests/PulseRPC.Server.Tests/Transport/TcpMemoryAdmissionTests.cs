using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;
using PulseRPC.Shared.Buffers;
using Xunit;

namespace PulseRPC.Server.Tests.Transport;

public sealed class TcpMemoryAdmissionTests
{
    [Fact]
    public async Task WriteDeadline_MustCancelPendingIoWithoutReturningItsBufferEarly()
    {
        await using var fixture = await SendFixture.CreateAsync(0, failWrite: true,
            sendTimeout: TimeSpan.FromMilliseconds(100));
        var send = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                Task.Delay(Timeout.InfiniteTimeSpan, fixture.Stream.WriteCancellation).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.False(send.IsCompleted);
            Assert.True(fixture.Transport.SendMemoryBudget.UsedBytes > 0);
            Assert.Equal(0, fixture.Pool.ReturnCalls);
        }
        finally { fixture.Stream.Release(); }
        Assert.False(await send.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(1, fixture.Pool.ReturnCalls);
    }

    [Fact]
    public async Task QueuedFrame_ExpiredBehindPendingIoMustNotBeWritten()
    {
        await using var fixture = await SendFixture.CreateAsync(0,
            sendTimeout: TimeSpan.FromMilliseconds(100));
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        try { await Task.Delay(250); }
        finally { fixture.Stream.Release(); }
        await first.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, fixture.Stream.WriteCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(2, fixture.Pool.ReturnCalls);
    }

    [Fact]
    public async Task IdleSender_MustNotRequirePumpingTheProducerTaskScheduler()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.Release();
        Assert.True(await fixture.Transport.SendAsync(new byte[32]));
        await Task.Delay(30);
        var scheduler = new QueuedScheduler();
        var sends = new List<Task<bool>>();
        var producer = Task.Factory.StartNew(() =>
        {
            for (var i = 0; i < 128; i++)
                sends.Add(SendSerialized(fixture.Transport, writer => writer.Write(new byte[32])));
        }, CancellationToken.None, TaskCreationOptions.None, scheduler);
        scheduler.RunOne();
        await producer;
        try { Assert.All(await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(3)), Assert.True); }
        finally { scheduler.RunPending(); }
    }

    private sealed class QueuedScheduler : TaskScheduler
    {
        private readonly ConcurrentQueue<Task> _tasks = new();
        protected override IEnumerable<Task> GetScheduledTasks() => _tasks.ToArray();
        protected override void QueueTask(Task task) => _tasks.Enqueue(task);
        protected override bool TryExecuteTaskInline(Task task, bool taskWasPreviouslyQueued) => false;
        public void RunOne() { if (_tasks.TryDequeue(out var task)) TryExecuteTask(task); }
        public void RunPending() { while (!_tasks.IsEmpty) RunOne(); }
    }

    [Fact]
    public async Task CompletedSend_CancellationRegisteredAfterCompletionMustKeepConnectionUsable()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.Release();
        var signal = new TcpSendSignal(fixture.Transport);
        using var slots = new SemaphoreSlim(0, 1);
        using var owner = OwnedBuffer.Rent(32, fixture.Transport.SendMemoryBudget, ArrayPool<byte>.Shared);
        var item = new TcpSendItem(owner, 16, slots, signal);
        Assert.True(item.TryBeginWrite());
        item.ReturnBuffer();
        item.Complete(true);
        signal.OnCallerCancelled();
        Assert.True(await signal.Task);
        Assert.True(await fixture.Transport.SendAsync(new byte[32]).WaitAsync(TimeSpan.FromSeconds(3)));
    }

    [Fact]
    public async Task IdleSender_MustNotRequirePumpingTheProducerSynchronizationContext()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.Release();
        Assert.True(await fixture.Transport.SendAsync(new byte[32]));
        await Task.Delay(30);
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        var sends = new List<Task<bool>>();
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            for (var i = 0; i < 128; i++)
                sends.Add(SendSerialized(fixture.Transport, writer => writer.Write(new byte[32])));
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
        try
        {
            Assert.All(await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(3)), Assert.True);
            Assert.False(context.Pending);
        }
        finally { context.RunPending(); }
    }

    [Fact]
    public async Task SenderLifetimeCancellation_MustWakeAnIdleSendQueue()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.Release();
        Assert.True(await fixture.Transport.SendAsync(new byte[32]));
        var sender = (Task)typeof(TcpTransport).GetField("_sendTask", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Transport)!;
        var lifetime = (CancellationTokenSource)typeof(TcpTransport).GetField("_cts", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(fixture.Transport)!;
        await Task.Delay(30);
        Assert.False(sender.IsCompleted);
        lifetime.Cancel();
        await sender.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Fact]
    public async Task SendCompletion_BlockedCallerContinuationMustNotBlockTheSender()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        var continuation = first.ContinueWith(_ =>
        {
            entered.TrySetResult();
            release.Wait(TimeSpan.FromSeconds(10));
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        try
        {
            fixture.Stream.Release();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(await second.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(2, fixture.Stream.WriteCalls);
        }
        finally
        {
            release.Set();
            await continuation.WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task SerializedSend_AfterAdmissionWaitMustSerializeOnTheCallingContext()
    {
        await using var fixture = await SendFixture.CreateAsync(0, queueCapacity: 1);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        var context = new QueuedContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext? observed = null;
        var called = 0;
        Task<bool> third;
        try
        {
            SynchronizationContext.SetSynchronizationContext(context);
            third = SendSerialized(fixture.Transport, writer =>
            {
                observed = SynchronizationContext.Current;
                Interlocked.Increment(ref called);
                writer.Write(new byte[32]);
            });
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }

        fixture.Stream.Release();
        await WaitUntilAsync(() => context.Pending || Volatile.Read(ref called) != 0);
        Assert.Equal(0, Volatile.Read(ref called));
        context.RunPending();
        Assert.All(await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(3)), Assert.True);
        Assert.Same(context, observed);
    }

    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();
        public bool Pending => !_callbacks.IsEmpty;
        public override void Post(SendOrPostCallback callback, object? state) => _callbacks.Enqueue((callback, state));
        public void RunPending()
        {
            var previous = Current;
            try
            {
                SetSynchronizationContext(this);
                while (_callbacks.TryDequeue(out var item)) item.Callback(item.State);
            }
            finally { SetSynchronizationContext(previous); }
        }
    }

    [Fact]
    public async Task SerializedSend_MustWriteTheSerializationArrayAndKeepItUntilIoCompletes()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        ReadOnlyMemory<byte> serialized = default;
        var pending = SendSerialized(fixture.Transport, writer =>
        {
            var memory = writer.GetMemory(512);
            memory.Span[..512].Fill(0xA5);
            writer.Advance(512);
            serialized = writer.WrittenMemory;
        });
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(MemoryMarshal.TryGetArray(serialized, out var source));
        Assert.True(MemoryMarshal.TryGetArray(fixture.Stream.PendingMemory, out var destination));
        Assert.Same(source.Array, destination.Array);
        Assert.Equal(FrameHeader.Size, source.Offset);
        Assert.Equal(0, destination.Offset);
        Assert.Equal(FrameHeader.Size + 512, destination.Count);
        Assert.Equal(0, fixture.Pool.ReturnCalls);
        Assert.Equal(source.Array!.Length, fixture.Transport.SendMemoryBudget.UsedBytes);
        fixture.Stream.Release();
        Assert.True(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, fixture.Pool.ReturnCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Fact]
    public async Task SerializedSend_MustWaitForAdmissionBeforeCallingSerializer()
    {
        await using var fixture = await SendFixture.CreateAsync(0, queueCapacity: 1);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var third = SendSerialized(fixture.Transport, writer =>
        {
            calls++;
            writer.Write(new byte[32]);
        }, cancellation.Token);
        Assert.Equal(0, calls);
        cancellation.Cancel();
        Assert.False(await third.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, calls);
        Assert.True(fixture.Transport.IsConnected);
        fixture.Stream.Release();
        Assert.All(await Task.WhenAll(first, second), Assert.True);
    }

    [Fact]
    public async Task SerializedSend_SerializerFailureMustRefundCapacityAndLeaveConnectionUsable()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        Assert.False(await SendSerialized(fixture.Transport, writer =>
        {
            writer.Write(new byte[32]);
            throw new InvalidOperationException("Controlled serializer failure");
        }));
        Assert.Equal(0, fixture.Stream.WriteCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(fixture.Pool.RentCalls, fixture.Pool.ReturnCalls);
        Assert.True(fixture.Transport.IsConnected);
        fixture.Stream.Release();
        Assert.True(await fixture.Transport.SendAsync(new byte[32]));
    }

    [Fact]
    public async Task SerializedSend_CancellationMustKeepOwnerUntilActualIoEnds()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        using var cancellation = new CancellationTokenSource();
        var pending = SendSerialized(fixture.Transport, writer => writer.Write(new byte[32]), cancellation.Token);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        cancellation.Cancel();
        Assert.False(pending.IsCompleted);
        Assert.Equal(0, fixture.Pool.ReturnCalls);
        Assert.True(fixture.Transport.SendMemoryBudget.UsedBytes > 0);
        fixture.Stream.Release();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, fixture.Pool.ReturnCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    private static Task<bool> SendSerialized(TcpTransport transport, Action<BoundedBufferWriter> serialize,
        CancellationToken token = default, TimeSpan? timeout = null)
    {
        var method = typeof(TcpTransport).GetMethod("SendSerializedAsync", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return Assert.IsAssignableFrom<Task<bool>>(method.Invoke(transport, new object?[] { serialize, 1024, token, timeout }));
    }

    [Fact]
    public async Task ListenerConnections_MustShareReceiveBudgetAndAdmitAfterBodyCompletes()
    {
        await using var listener = await ListenerFixture.StartAsync(CreateReceiveOptions());
        var first = await listener.ConnectAsync();
        var rejected = await listener.ConnectAsync();
        Assert.Same(first.Transport.ReceiveMemoryBudget, rejected.Transport.ReceiveMemoryBudget);
        var payload = Enumerable.Repeat((byte)0x5A, 4096).ToArray();

        await WriteHeaderAsync(first.Stream, payload.Length);
        await WaitUntilAsync(() => first.Transport.ReceiveMemoryBudget.UsedBytes == payload.Length);
        // No body is sent: disconnect must follow admission, not a read timeout.
        await WriteHeaderAsync(rejected.Stream, 64);
        await rejected.Disconnected.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.False(rejected.Transport.IsConnected);
        Assert.False(rejected.Received.Reader.TryRead(out _));
        Assert.Equal(payload.Length, first.Transport.ReceiveMemoryBudget.UsedBytes);

        await first.Stream.WriteAsync(payload);
        Assert.Equal(payload, await first.Received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        await WaitUntilAsync(() => first.Transport.ReceiveMemoryBudget.UsedBytes == 0);

        var next = await listener.ConnectAsync();
        Assert.Same(first.Transport.ReceiveMemoryBudget, next.Transport.ReceiveMemoryBudget);
        await WriteFrameAsync(next.Stream, payload);
        Assert.Equal(payload, await next.Received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        await WaitUntilAsync(() => next.Transport.ReceiveMemoryBudget.UsedBytes == 0);
        Assert.True(next.Transport.IsConnected);
    }

    [Fact]
    public async Task SeparateListenersUsingSameOptions_MustHaveIndependentReceiveBudgets()
    {
        var options = CreateReceiveOptions();
        await using var firstListener = await ListenerFixture.StartAsync(options);
        await using var secondListener = await ListenerFixture.StartAsync(options);
        var first = await firstListener.ConnectAsync();
        var second = await secondListener.ConnectAsync();
        Assert.NotSame(first.Transport.ReceiveMemoryBudget, second.Transport.ReceiveMemoryBudget);
        var payload = Enumerable.Repeat((byte)0x3C, 4096).ToArray();

        await WriteHeaderAsync(first.Stream, payload.Length);
        await WaitUntilAsync(() => first.Transport.ReceiveMemoryBudget.UsedBytes == payload.Length);
        await WriteFrameAsync(second.Stream, payload);

        Assert.Equal(payload, await second.Received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        await WaitUntilAsync(() => second.Transport.ReceiveMemoryBudget.UsedBytes == 0);
        Assert.Equal(payload.Length, first.Transport.ReceiveMemoryBudget.UsedBytes);
        Assert.True(first.Transport.IsConnected);
        Assert.True(second.Transport.IsConnected);
        await first.Stream.WriteAsync(payload);
        Assert.Equal(payload, await first.Received.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)));
        await WaitUntilAsync(() => first.Transport.ReceiveMemoryBudget.UsedBytes == 0);
    }

    [Fact]
    public async Task SendOverBudget_MustReturnTheRentedArrayAndRejectWithoutClosingConnection()
    {
        // The hard quota keeps using the pool: the array that came back is charged by its real
        // length, and a rejected rental goes straight back before any write starts.
        await using var fixture = await SendFixture.CreateAsync(FrameHeader.Size + 32 - 1);

        Assert.False(await fixture.Transport.SendAsync(new byte[32]).WaitAsync(TimeSpan.FromSeconds(3)));

        Assert.Equal(1, fixture.Pool.RentCalls);
        Assert.Equal(1, fixture.Pool.ReturnCalls);
        Assert.Equal(0, fixture.Stream.WriteCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.True(fixture.Transport.IsConnected);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PendingWrite_MustKeepCapacityUntilIoCompletesAndReleaseAfterSuccessOrFailure(bool failWrite)
    {
        const int payloadLength = 32;
        const int pooledFrameLength = FrameHeader.Size + payloadLength + OversizedPool.Slack;
        await using var fixture = await SendFixture.CreateAsync(pooledFrameLength, failWrite);
        var pending = fixture.Transport.SendAsync(new byte[payloadLength]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(pooledFrameLength, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(1, fixture.Pool.RentCalls);
        Assert.False(await fixture.Transport.SendAsync(new byte[payloadLength]).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, fixture.Pool.RentCalls);
        Assert.Equal(1, fixture.Pool.ReturnCalls);
        Assert.True(fixture.Transport.IsConnected);
        Assert.Equal(1, fixture.Stream.WriteCalls);
        fixture.Stream.Release();

        Assert.Equal(!failWrite, await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        if (!failWrite)
        {
            Assert.True(await fixture.Transport.SendAsync(new byte[payloadLength]).WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        }
    }

    [Fact]
    public async Task AlreadyQueuedSmallFrames_MustShareOneWriteAndPreserveFrameOrder()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.CaptureWrites = true;
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(Enumerable.Repeat((byte)1, 32).ToArray());
        var third = fixture.Transport.SendAsync(Enumerable.Repeat((byte)2, 32).ToArray());
        fixture.Stream.Release();

        Assert.All(await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(3)), Assert.True);
        Assert.Equal(2, fixture.Stream.WriteCalls);
        var wire = fixture.Stream.CompletedWrites.SelectMany(bytes => bytes).ToArray();
        Assert.Equal(3 * (FrameHeader.Size + 32), wire.Length);
        for (var frame = 0; frame < 3; frame++)
        {
            var offset = frame * (FrameHeader.Size + 32);
            Assert.Equal(ProtocolConstants.ProtocolMagic, BinaryPrimitives.ReadUInt16LittleEndian(wire.AsSpan(offset)));
            Assert.Equal(32, BinaryPrimitives.ReadInt32LittleEndian(wire.AsSpan(offset + 2)));
            Assert.All(wire.Skip(offset + FrameHeader.Size).Take(32), value => Assert.Equal((byte)frame, value));
        }
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(fixture.Pool.RentCalls, fixture.Pool.ReturnCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoalescingWithoutSpareMemory_MustFallBackToIndividualWrites(bool failReturn)
    {
        const int frameCapacity = FrameHeader.Size + 32 + OversizedPool.Slack;
        await using var fixture = await SendFixture.CreateAsync(3 * frameCapacity, failReturn: failReturn);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        var third = fixture.Transport.SendAsync(new byte[32]);
        fixture.Stream.Release();

        Assert.All(await Task.WhenAll(first, second, third).WaitAsync(TimeSpan.FromSeconds(3)), Assert.True);
        Assert.Equal(3, fixture.Stream.WriteCalls);
        Assert.True(fixture.Transport.IsConnected);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(fixture.Pool.RentCalls, fixture.Pool.ReturnCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoalescedWrite_MustKeepAllOwnersUntilActualCompletion(bool failWrite)
    {
        await using var fixture = await SendFixture.CreateAsync(0, queueCapacity: 2);
        fixture.Stream.HoldLaterWrites = true;
        fixture.Stream.FailLaterWrites = failWrite;
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32], cancellation.Token);
        var third = fixture.Transport.SendAsync(new byte[32]);
        fixture.Stream.Release();
        await fixture.Stream.SecondWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2 * (FrameHeader.Size + 32), fixture.Stream.PendingMemory.Length);
        var held = fixture.Transport.SendMemoryBudget.UsedBytes;
        if (!failWrite) cancellation.Cancel();
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        Assert.Equal(held, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(1, fixture.Pool.ReturnCalls);

        fixture.Stream.ReleaseLater();
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(!failWrite, await third.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.Equal(fixture.Pool.RentCalls, fixture.Pool.ReturnCalls);
    }

    [Fact]
    public async Task CoalescedWrite_MustUseTheEarlierFrameDeadline()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.HoldLaterWrites = true;
        fixture.Stream.FailLaterWrites = true;
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = SendSerialized(fixture.Transport, writer => writer.Write(new byte[32]),
            timeout: TimeSpan.FromSeconds(2));
        var third = SendSerialized(fixture.Transport, writer => writer.Write(new byte[32]),
            timeout: TimeSpan.FromMilliseconds(100));
        fixture.Stream.Release();
        await fixture.Stream.SecondWriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(2 * (FrameHeader.Size + 32), fixture.Stream.PendingMemory.Length);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = fixture.Stream.WriteCancellation.Register(() => cancelled.TrySetResult());
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.False(second.IsCompleted);
        Assert.False(third.IsCompleted);
        Assert.True(fixture.Transport.SendMemoryBudget.UsedBytes > 0);
        fixture.Stream.ReleaseLater();
        Assert.True(await first);
        Assert.False(await second.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await third.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Fact]
    public async Task Coalescing_MustSkipCancelledQueuedFrameWithoutClosingConnection()
    {
        await using var fixture = await SendFixture.CreateAsync(0);
        fixture.Stream.CaptureWrites = true;
        using var cancellation = new CancellationTokenSource();
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var cancelled = fixture.Transport.SendAsync(Enumerable.Repeat((byte)1, 32).ToArray(), cancellation.Token);
        var third = fixture.Transport.SendAsync(Enumerable.Repeat((byte)2, 32).ToArray());
        cancellation.Cancel();
        Assert.False(await cancelled.WaitAsync(TimeSpan.FromSeconds(3)));
        fixture.Stream.Release();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(await third.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(fixture.Transport.IsConnected);
        Assert.Equal(2, fixture.Stream.WriteCalls);
        var last = fixture.Stream.CompletedWrites.Last();
        Assert.Equal(FrameHeader.Size + 32, last.Length);
        Assert.All(last.Skip(FrameHeader.Size), value => Assert.Equal((byte)2, value));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Fact]
    public async Task CancelledWriteIgnoringToken_MustKeepCapacityUntilTheActualWriteEnds()
    {
        const int payloadLength = 32;
        const int pooledFrameLength = FrameHeader.Size + payloadLength + OversizedPool.Slack;
        await using var fixture = await SendFixture.CreateAsync(pooledFrameLength);
        using var cancellation = new CancellationTokenSource();
        var pending = fixture.Transport.SendAsync(new byte[payloadLength], cancellation.Token);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        cancellation.Cancel();

        Assert.False(fixture.Transport.IsConnected);
        Assert.False(pending.IsCompleted);
        Assert.Equal(pooledFrameLength, fixture.Transport.SendMemoryBudget.UsedBytes);
        fixture.Stream.Release();
        Assert.False(await pending.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Fact]
    public async Task CancelledBeforeWrite_MustSkipFrameWithoutRetiringConnection()
    {
        // A node connection multiplexes many RPCs over one socket. When a still-queued frame's caller
        // times out, skipping that single frame must not tear down the connection and strand the
        // other in-flight RPCs. Only frames whose write has not begun are skippable this way.
        await using var fixture = await SendFixture.CreateAsync(0);
        // The first send occupies the single sender and blocks inside the actual write.
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        // The second send is now queued behind the first; its write has not started.
        using var cancellation = new CancellationTokenSource();
        var queued = fixture.Transport.SendAsync(new byte[32], cancellation.Token);
        cancellation.Cancel();

        // The cancelled queued frame resolves to false without aborting the connection.
        Assert.False(await queued.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(fixture.Transport.IsConnected);
        Assert.Equal(1, fixture.Stream.WriteCalls);

        // Draining the in-flight write leaves the connection usable; the skipped frame never writes.
        fixture.Stream.Release();
        Assert.True(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(fixture.Transport.IsConnected);
        Assert.True(await fixture.Transport.SendAsync(new byte[32]).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(2, fixture.Stream.WriteCalls);
    }

    [Fact]
    public async Task HalfFrameWriteFailure_MustAbortAndCompleteQueuedFramesFalse()
    {
        // A started write that fails mid-frame leaves the byte stream indeterminate, so the whole
        // connection is retired and every frame still queued behind it completes as false.
        await using var fixture = await SendFixture.CreateAsync(0, failWrite: true);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var queued = fixture.Transport.SendAsync(new byte[32]);

        fixture.Stream.Release();

        Assert.False(await first.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await queued.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(fixture.Transport.IsConnected);
    }

    [Fact]
    public async Task PoolReturnFailure_MustCompleteAcceptedSendsAndReleaseCapacityAndAdmission()
    {
        await using var fixture = await SendFixture.CreateAsync(0, failReturn: true, queueCapacity: 1);
        var first = fixture.Transport.SendAsync(new byte[32]);
        await fixture.Stream.WriteStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var second = fixture.Transport.SendAsync(new byte[32]);
        Assert.Equal(2, fixture.Pool.RentCalls);

        fixture.Stream.Release();
        var results = await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(3));

        Assert.All(results, result => Assert.True(result));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
        Assert.True(fixture.Transport.IsConnected);
        Assert.True(await fixture.Transport.SendAsync(new byte[32]).WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(3, fixture.Pool.ReturnCalls);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    private static TcpTransportOptions CreateReceiveOptions() => new()
    {
        ReceiveBufferSize = 64,
        MaxBufferedReceiveBytes = 4096,
        ReceiveBodyTimeout = TimeSpan.FromSeconds(30)
    };

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition()) await Task.Delay(10, deadline.Token);
    }

    private static Task WriteHeaderAsync(NetworkStream stream, int length, ushort messageId = 0, ushort flags = 0)
    {
        var header = new byte[FrameHeader.Size];
        BinaryPrimitives.WriteUInt16LittleEndian(header, ProtocolConstants.ProtocolMagic);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(2), length);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(6), messageId);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(8), flags);
        return stream.WriteAsync(header).AsTask();
    }

    private static async Task WriteFrameAsync(NetworkStream stream, byte[] payload, ushort messageId = 0, ushort flags = 0)
    {
        await WriteHeaderAsync(stream, payload.Length, messageId, flags);
        await stream.WriteAsync(payload);
    }

    private sealed class AcceptedConnection(TcpServerTransport transport)
    {
        public TcpServerTransport Transport { get; } = transport;
        public Channel<byte[]> Received { get; } = Channel.CreateUnbounded<byte[]>();
        public TaskCompletionSource<bool> Disconnected { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TcpClient Client { get; set; } = null!;
        public NetworkStream Stream => Client.GetStream();
    }

    private sealed class ListenerFixture : IAsyncDisposable
    {
        private readonly TcpServerListener _listener;
        private readonly Channel<AcceptedConnection> _accepted = Channel.CreateUnbounded<AcceptedConnection>();
        private readonly ConcurrentBag<AcceptedConnection> _connections = new();

        private ListenerFixture(TcpTransportOptions options)
        {
            _listener = new TcpServerListener(0, options, NullLogger.Instance, IPAddress.Loopback);
            _listener.ConnectionAccepted += (_, args) =>
            {
                var connection = new AcceptedConnection(Assert.IsType<TcpServerTransport>(args.Transport));
                connection.Transport.DataReceived += (_, data) => connection.Received.Writer.TryWrite(data.Data.ToArray());
                connection.Transport.StateChanged += (_, state) =>
                {
                    if (state.CurrentState == ConnectionState.Disconnected) connection.Disconnected.TrySetResult(true);
                };
                _connections.Add(connection);
                _accepted.Writer.TryWrite(connection);
            };
        }

        public static async Task<ListenerFixture> StartAsync(TcpTransportOptions options)
        {
            var fixture = new ListenerFixture(options);
            await fixture._listener.StartAsync();
            return fixture;
        }

        public async Task<AcceptedConnection> ConnectAsync()
        {
            var client = new TcpClient(AddressFamily.InterNetwork);
            try
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                var endpoint = (IPEndPoint)_listener.LocalEndPoint;
                await client.ConnectAsync(endpoint.Address, endpoint.Port, deadline.Token);
                var connection = await _accepted.Reader.ReadAsync(deadline.Token);
                connection.Client = client;
                var handshake = new HandshakeMessage(ProtocolConstants.CurrentProtocolVersion,
                    "memory-admission", "prpc-wire-v3|0|1024|0|").ToBytes();
                await WriteFrameAsync(connection.Stream, handshake, ProtocolConstants.HandshakeMessageId,
                    ProtocolConstants.HandshakeRequestFlag);
                var header = new byte[FrameHeader.Size];
                await connection.Stream.ReadExactlyAsync(header, deadline.Token);
                var response = new byte[BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(2))];
                await connection.Stream.ReadExactlyAsync(response, deadline.Token);
                Assert.True(HandshakeResponse.FromBytes(response).Accepted);
                await WaitUntilAsync(() => connection.Transport.ReceiveMemoryBudget.UsedBytes == 0);
                return connection;
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _listener.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            foreach (var connection in _connections) connection.Client?.Dispose();
            foreach (var connection in _connections) connection.Transport.Dispose();
            _listener.Dispose();
        }
    }

    private sealed class SendFixture(SendTestTransport transport, ControlledWriteStream stream, OversizedPool pool, Socket peer)
        : IAsyncDisposable
    {
        public SendTestTransport Transport { get; } = transport;
        public ControlledWriteStream Stream { get; } = stream;
        public OversizedPool Pool { get; } = pool;

        public static async Task<SendFixture> CreateAsync(long sendBudget, bool failWrite = false,
            bool failReturn = false, int queueCapacity = 1024, TimeSpan? sendTimeout = null)
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            Socket? peer = null;
            try
            {
                var connect = socket.ConnectAsync(listener.LocalEndpoint);
                peer = await listener.AcceptSocketAsync();
                await connect;
                var stream = new ControlledWriteStream(socket, failWrite);
                var pool = new OversizedPool { FailReturn = failReturn };
                return new SendFixture(new SendTestTransport(socket, stream, pool, sendBudget, queueCapacity, sendTimeout), stream, pool, peer);
            }
            catch
            {
                peer?.Dispose();
                socket.Dispose();
                throw;
            }
        }

        public ValueTask DisposeAsync()
        {
            Stream.Release();
            Stream.ReleaseLater();
            Transport.Dispose();
            peer.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class SendTestTransport : TcpTransport
    {
        public SendTestTransport(Socket socket, NetworkStream stream, ArrayPool<byte> pool, long sendBudget,
            int queueCapacity, TimeSpan? sendTimeout)
            : base(new TcpTransportOptions { MaxBufferedSendBytes = sendBudget, SendQueueCapacity = queueCapacity,
                SendTimeout = sendTimeout ?? TimeSpan.FromSeconds(10) }, NullLogger.Instance, pool)
        {
            _socket = socket;
            _stream = stream;
            _state = ConnectionState.Connected;
            StartSendTask();
        }

        public override string Id => "send-memory-admission";
    }

    private sealed class ControlledWriteStream(Socket socket, bool failWrite) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource<bool> _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _laterGate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCalls;
        public int WriteCalls => Volatile.Read(ref _writeCalls);
        public ReadOnlyMemory<byte> PendingMemory { get; private set; }
        public CancellationToken WriteCancellation { get; private set; }
        public TaskCompletionSource<bool> WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> SecondWriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<byte[]> CompletedWrites { get; } = new();
        public bool CaptureWrites { get; set; }
        public bool HoldLaterWrites { get; set; }
        public bool FailLaterWrites { get; set; }
        public void Release() => _gate.TrySetResult(true);
        public void ReleaseLater() => _laterGate.TrySetResult(true);

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _writeCalls);
            PendingMemory = buffer;
            WriteCancellation = cancellationToken;
            WriteStarted.TrySetResult(true);
            if (call == 2) SecondWriteStarted.TrySetResult(true);
            // Actual I/O completion is controlled independently of cancellation.
            await _gate.Task;
            if (HoldLaterWrites && call > 1) await _laterGate.Task;
            if (failWrite || FailLaterWrites && call > 1) throw new IOException("Controlled write failure.");
            if (CaptureWrites) CompletedWrites.Enqueue(buffer.ToArray());
        }
    }

    private sealed class OversizedPool : ArrayPool<byte>
    {
        public const int Slack = 1000;
        private int _rentCalls;
        private int _returnCalls;
        public int RentCalls => Volatile.Read(ref _rentCalls);
        public int ReturnCalls => Volatile.Read(ref _returnCalls);
        public bool FailReturn { get; init; }
        public override byte[] Rent(int minimumLength)
        {
            Interlocked.Increment(ref _rentCalls);
            return new byte[minimumLength + Slack];
        }
        public override void Return(byte[] array, bool clearArray = false)
        {
            Interlocked.Increment(ref _returnCalls);
            if (FailReturn) throw new InvalidOperationException("Controlled pool return failure.");
        }
    }
}
