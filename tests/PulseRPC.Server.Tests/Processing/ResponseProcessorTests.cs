using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using PulseRPC.Diagnostics;
using PulseRPC.Messaging;
using PulseRPC.Serialization;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Server.Processing.Pipeline;
using PulseRPC.Server.Processing.Serialization;
using PulseRPC.Server.Transport;
using Xunit;

namespace PulseRPC.Server.Tests.Processing;

public class ResponseProcessorTests
{
    [Theory]
    [InlineData("TIMEOUT", "original type", false)]
    [InlineData("TIMEOUT", "original type\noriginal stack", true)]
    [InlineData("SERVER_BUSY", null, false)]
    [InlineData("UNAUTHORIZED", "original denial", true)]
    [InlineData("GAME_CUSTOM_FAILURE", "opaque details", false)]
    [InlineData("GAME_CUSTOM_FAILURE", "sensitive origin detail\norigin stack", false)]
    [InlineData("FUTURE_CODE", null, true)]
    public async Task RemoteError_MustPreserveCodeAndRespectDetailDisclosureWhenForwarded(string code, string? details, bool includeStackTrace)
    {
        var original = new PulseRemoteException("original message", code, details);
        // Give the forwarding exception its own stack, which must not replace or append
        // to details already supplied by the origin, even when local stacks are enabled.
        try { throw original; }
        catch (PulseRemoteException) { }
        var error = await ProcessErrorAsync(original, includeStackTrace);
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(original.Message, error.ErrorMessage);
        Assert.Equal(includeStackTrace ? details : null, error.ErrorDetails);
    }

    [Theory]
    [InlineData("TIMEOUT")]
    [InlineData("UNAUTHORIZED")]
    [InlineData("INVALID_OPERATION")]
    public async Task RemoteErrorChange_MustNotAlterLocalExceptionMapping(string code)
    {
        Exception local = code switch
        {
            "TIMEOUT" => new TimeoutException("local failure"),
            "UNAUTHORIZED" => new UnauthorizedAccessException("local failure"),
            _ => new InvalidOperationException("local failure")
        };
        var error = await ProcessErrorAsync(local, includeStackTrace: false);
        Assert.Equal(code, error.ErrorCode);
        Assert.Equal(local.GetType().FullName, error.ErrorDetails);
    }

    private static async Task<ErrorResponse> ProcessErrorAsync(Exception exception, bool includeStackTrace)
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("error-forwarding");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { IncludeStackTrace = includeStackTrace },
            responseSerializerRegistry: new TestResponseSerializerRegistry(), routingTable: new TestRoutingTable());
        await processor.StartAsync();
        var requestId = Guid.NewGuid();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, requestId, "Test", "Call", 0, null, MessageType.Request,
                DateTime.UtcNow, 0, MessageFlags.None), null, TimeSpan.Zero, 0, false, exception));
        await SpinUntilAsync(() => transport.SentFrames.Count == 1);
        Assert.True(MessagePacket.TryReadFrom(transport.SentFrames[0], out var packet));
        Assert.Equal(requestId, packet.Header.MessageId);
        Assert.Equal(MessageType.Error, packet.Header.Type);
        return MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!;
    }

    [Fact]
    public void SuccessfulSynchronousResponse_MustStayWithinAllocationBudget()
    {
        const ushort protocolId = 0x2307;
        const int warmup = 256;
        const int iterations = 1024;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var sends = 0;
        var transport = new MockServerTransport("sync-allocation")
        {
            SendHandler = (_, _) => { sends++; return Task.FromResult(true); }
        };
        var channel = manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ChannelCapacity = 8 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        var queue = (ResponseQueue)typeof(ResponseProcessor)
            .GetField("_responses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        var activeSends = typeof(ResponseProcessor).GetField("_activeSends", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var prepare = typeof(ResponseProcessor)
            .GetMethod("PrepareAndSendResponse", BindingFlags.Instance | BindingFlags.NonPublic)!
            .CreateDelegate<Action<ResponseTask, int, ArrayBufferWriter<byte>, object>>(processor);
        var writer = new ArrayBufferWriter<byte>(256);
        var response = new ResponseTask(channel.Id, Guid.NewGuid(), "BufferHub", "Get", protocolId,
            new BufferProbePayload(0xA5, 128), true, null, DateTime.UtcNow, channel);
        long allocated = 0;
        for (var index = 0; index < warmup + iterations; index++)
        {
            // Exercise a real admitted lane, but exclude test setup/reflection and scheduler noise.
            Assert.True(queue.TryWrite(response));
            var read = queue.ReadAsync(CancellationToken.None);
            Assert.True(read.IsCompletedSuccessfully);
#pragma warning disable xUnit1031 // Completion is asserted above; this allocation probe must stay synchronous.
            var item = read.GetAwaiter().GetResult();
#pragma warning restore xUnit1031
            activeSends.SetValue(processor, 1);
            var before = GC.GetAllocatedBytesForCurrentThread();
            prepare(item.Response, 0, writer, item.Key);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            if (index >= warmup) allocated += bytes;
            writer.Clear();
            Assert.Equal(0, queue.Count);
            Assert.Equal(0, (int)activeSends.GetValue(processor)!);
        }
        Assert.Equal(warmup + iterations, sends);
        // Includes the header, serialized header, pooled owner, cancellation timer and existing
        // disabled-log argument arrays. Error-only log closures must not add success-path objects.
        var bytesPerResponse = (double)allocated / iterations;
        Assert.True(bytesPerResponse <= 768,
            $"Successful synchronous response allocated {bytesPerResponse:F1} B; budget is 768 B.");
    }

    [Fact]
    public async Task ResponseSerialization_ReusesWorkerBuffersInsteadOfAllocatingPerResponse()
    {
        const ushort protocolId = 0x2301;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("buffer-reuse");
        manager.AddChannel(transport);
        var serializer = new BufferProbeSerializer(protocolId);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 128 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        for (var index = 0; index < 64; index++)
            await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId,
                new BufferProbePayload((byte)index, 16 * 1024)));
        await SpinUntilAsync(() => transport.SentFrames.Count == 64);

        serializer.BufferAllocatedBytes.Should().BeLessThan(64 * 1024,
            "two response workers should grow their 16KiB buffers once, not once per response");
        for (var index = 0; index < 64; index++)
        {
            MessagePacket.TryReadFrom(transport.SentFrames[index], out var packet).Should().BeTrue();
            packet.Payload.ToArray().Should().OnlyContain(value => value == (byte)index);
            packet.Payload.Length.Should().Be(16 * 1024);
        }
    }

    [Fact]
    public async Task ResponseSerialization_PartialFailureMustNotContaminateErrorOrNextResponse()
    {
        const ushort protocolId = 0x2302;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("buffer-partial-failure");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId, new BufferProbePayload(0xA1, 16384)));
        await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId, new BufferProbePayload(0xEE, 4096, true)));
        await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId, new BufferProbePayload(0xB2, 31)));
        await SpinUntilAsync(() => transport.SentFrames.Count == 3);

        MessagePacket.TryReadFrom(transport.SentFrames[1], out var errorPacket).Should().BeTrue();
        errorPacket.Header.Type.Should().Be(MessageType.Error);
        var error = MemoryPackSerializer.Deserialize<ErrorResponse>(errorPacket.Payload)!;
        error.ErrorCode.Should().Be("INVALID_OPERATION");
        error.ErrorMessage.Should().Contain("响应序列化失败");
        MessagePacket.TryReadFrom(transport.SentFrames[2], out var nextPacket).Should().BeTrue();
        nextPacket.Header.Type.Should().Be(MessageType.Response);
        nextPacket.Payload.Length.Should().Be(31);
        nextPacket.Payload.ToArray().Should().OnlyContain(value => value == 0xB2);
    }

    [Fact]
    public async Task ResponseSerialization_ParallelWorkersMustKeepBuffersIndependentUntilSendCompletes()
    {
        const ushort protocolId = 0x2303;
        using var barrier = new Barrier(2);
        using var manager = Substitute.For<IServerChannelManager>();
        var channel = Substitute.For<IServerChannel>();
        manager.GetChannel(Arg.Any<string>()).Returns(channel);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new ConcurrentQueue<byte[]>();
        var sends = 0;
        channel.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var memory = call.ArgAt<ReadOnlyMemory<byte>>(0);
            if (Interlocked.Increment(ref sends) == 2) started.TrySetResult();
            await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
            frames.Enqueue(memory.ToArray());
            return true;
        });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId, barrier)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(BufferResponse("parallel-one", protocolId, new BufferProbePayload(1, 16384)));
        await processor.ProcessMessageResultAsync(BufferResponse("parallel-two", protocolId, new BufferProbePayload(2, 16384)));
        try { await started.Task.WaitAsync(TimeSpan.FromSeconds(3)); }
        finally { release.TrySetResult(); }
        await SpinUntilAsync(() => frames.Count == 2);

        var markers = new HashSet<byte>();
        foreach (var frame in frames)
        {
            MessagePacket.TryReadFrom(frame, out var packet).Should().BeTrue();
            packet.Header.Type.Should().Be(MessageType.Response);
            packet.Payload.Length.Should().Be(16384);
            var payload = packet.Payload.ToArray();
            markers.Add(payload[0]);
            payload.Should().OnlyContain(value => value == payload[0]);
        }
        // Independent connections may finish in either order.
        Assert.True(markers.SetEquals(new byte[] { 1, 2 }));
    }

    [Fact]
    public async Task ResponseSerialization_IdleWorkersMustReleaseOversizedSerializationBuffers()
    {
        const ushort protocolId = 0x2304;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("buffer-large-release");
        manager.AddChannel(transport);
        var serializer = new BufferProbeSerializer(protocolId);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId, new BufferProbePayload(0xD1, 256 * 1024)));
        await SpinUntilAsync(() => transport.SentFrames.Count == 1);
        ForceFullCollection();
        serializer.LargeBuffers.Should().ContainSingle();
        serializer.LargeBuffers.Single().IsAlive.Should().BeFalse(
            "an idle worker must not retain an exceptional large serialization buffer");
    }

    private static MessageProcessedEventArgs BufferResponse(string connection, ushort protocolId, BufferProbePayload payload)
        => new(new ServiceCallContext(connection, Guid.NewGuid(), "BufferHub", "Get", protocolId, null,
            MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None), payload, TimeSpan.Zero, 0, true);

    private sealed record BufferProbePayload(byte Marker, int Length, bool ThrowAfterWrite = false);

    private sealed class BufferProbeSerializer(ushort protocolId, Barrier? barrier = null) : IResponseSerializer
    {
        private long _bufferAllocatedBytes;
        public ushort ProtocolId { get; } = protocolId;
        public long BufferAllocatedBytes => Interlocked.Read(ref _bufferAllocatedBytes);
        public ConcurrentQueue<WeakReference> LargeBuffers { get; } = new();

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            var payload = (BufferProbePayload)response;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var memory = writer.GetMemory(payload.Length);
            memory.Span[..payload.Length].Fill(payload.Marker);
            writer.Advance(payload.Length);
            Interlocked.Add(ref _bufferAllocatedBytes, GC.GetAllocatedBytesForCurrentThread() - before);
            if (payload.Length > 64 * 1024 && MemoryMarshal.TryGetArray<byte>(memory, out var array))
                LargeBuffers.Enqueue(new WeakReference(array.Array!));
            if (barrier is not null && !barrier.SignalAndWait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("Both response workers did not enter serialization.");
            if (payload.ThrowAfterWrite) throw new InvalidOperationException("Failure after partial response write.");
        }

        public ValueTask SerializeAsync(object response, IBufferWriter<byte> writer, CancellationToken cancellationToken = default)
        {
            Serialize(response, writer);
            return ValueTask.CompletedTask;
        }

        public bool TryGetTypedSerializer<T>(out Action<T, IBufferWriter<byte>> serializer)
        {
            serializer = null!;
            return false;
        }
    }

    [Fact]
    public async Task SlowConnection_MustNotOccupyEveryResponseWorker()
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var slow = Substitute.For<IServerChannel>();
        var healthy = Substitute.For<IServerChannel>();
        manager.GetChannel("slow").Returns(slow);
        manager.GetChannel("healthy").Returns(healthy);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(async call => { started.TrySetResult(); await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1)); return true; });
        healthy.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(_ => { delivered.TrySetResult(); return Task.FromResult(true); });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            routingTable: new TestRoutingTable());
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(AdmissionFailure("slow", Guid.NewGuid()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await processor.ProcessMessageResultAsync(AdmissionFailure("slow", Guid.NewGuid()));
        await Task.Delay(100);
        await processor.ProcessMessageResultAsync(AdmissionFailure("healthy", Guid.NewGuid()));
        try { await delivered.Task.WaitAsync(TimeSpan.FromSeconds(1)); }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task SlowConnections_EqualToProcessorCount_MustNotBlockHealthyLane()
    {
        const ushort protocolId = 0x2305;
        using var manager = Substitute.For<IServerChannelManager>();
        var slowOne = Substitute.For<IServerChannel>();
        var slowTwo = Substitute.For<IServerChannel>();
        var healthy = Substitute.For<IServerChannel>();
        manager.GetChannel("slow-one").Returns(slowOne);
        manager.GetChannel("slow-two").Returns(slowTwo);
        manager.GetChannel("healthy").Returns(healthy);
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var slowFrames = new ConcurrentQueue<byte[]>();
        var healthyFrames = new ConcurrentQueue<byte[]>();
        var started = 0;
        foreach (var channel in new[] { slowOne, slowTwo })
            channel.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async call =>
            {
                var memory = call.ArgAt<ReadOnlyMemory<byte>>(0);
                if (Interlocked.Increment(ref started) == 2) bothStarted.TrySetResult();
                await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
                slowFrames.Enqueue(memory.ToArray());
                return true;
            });
        healthy.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            healthyFrames.Enqueue(call.ArgAt<ReadOnlyMemory<byte>>(0).ToArray());
            return Task.FromResult(true);
        });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        try
        {
            await processor.ProcessMessageResultAsync(BufferResponse("slow-one", protocolId, new BufferProbePayload(0xA1, 16384)));
            await processor.ProcessMessageResultAsync(BufferResponse("slow-two", protocolId, new BufferProbePayload(0xB2, 16384)));
            await bothStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await processor.ProcessMessageResultAsync(BufferResponse("slow-one", protocolId, new BufferProbePayload(0xA2, 16384)));
            for (var index = 0; index < 4; index++)
                await processor.ProcessMessageResultAsync(BufferResponse("healthy", protocolId, new BufferProbePayload((byte)(0xC0 + index), 16384)));
            await SpinUntilAsync(() => healthyFrames.Count == 4);
            Assert.Equal(2, Volatile.Read(ref started));
            Assert.Empty(slowFrames);
            release.TrySetResult();
            await SpinUntilAsync(() => slowFrames.Count == 3);
            var markers = new List<byte>();
            foreach (var frame in slowFrames)
            {
                Assert.True(MessagePacket.TryReadFrom(frame, out var packet));
                var payload = packet.Payload.ToArray();
                Assert.Equal(16384, payload.Length);
                Assert.All(payload, value => Assert.Equal(payload[0], value));
                markers.Add(payload[0]);
            }
            Assert.Contains((byte)0xB2, markers);
            Assert.True(markers.IndexOf(0xA1) < markers.IndexOf(0xA2));
        }
        finally
        {
            release.TrySetResult();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task SlowLaneQuota_MustLeaveGlobalCapacityForHealthyLane()
    {
        const int capacity = 8;
        using var manager = Substitute.For<IServerChannelManager>();
        var slow = Substitute.For<IServerChannel>();
        var healthy = Substitute.For<IServerChannel>();
        manager.GetChannel("slow").Returns(slow);
        manager.GetChannel("healthy").Returns(healthy);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
            return true;
        });
        healthy.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            delivered.TrySetResult();
            return Task.FromResult(true);
        });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = capacity },
            routingTable: new TestRoutingTable());
        await processor.StartAsync();
        Task? waiting = null;
        try
        {
            await processor.ProcessMessageResultAsync(AdmissionFailure("slow", Guid.NewGuid()));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var accepted = 1;
            while (accepted <= capacity && processor.TryProcessMessageResult(AdmissionFailure("slow", Guid.NewGuid())))
                accepted++;
            Assert.InRange(accepted, 1, capacity - 1);
            waiting = processor.ProcessMessageResultAsync(AdmissionFailure("slow", Guid.NewGuid())).AsTask();
            Assert.False(waiting.IsCompleted);
            Assert.True(processor.TryProcessMessageResult(AdmissionFailure("healthy", Guid.NewGuid())));
            await delivered.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(waiting.IsCompleted);
            release.TrySetResult();
            await waiting.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            release.TrySetResult();
            if (waiting is not null) await waiting.WaitAsync(TimeSpan.FromSeconds(3));
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task ActiveSends_MustConsumeGlobalResponseCapacity()
    {
        const int capacity = 4;
        using var manager = Substitute.For<IServerChannelManager>();
        var channel = Substitute.For<IServerChannel>();
        manager.GetChannel(Arg.Any<string>()).Returns(channel);
        var allStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        channel.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            if (Interlocked.Increment(ref started) == capacity) allStarted.TrySetResult();
            await release.Task.WaitAsync(call.ArgAt<CancellationToken>(1));
            return true;
        });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = capacity },
            routingTable: new TestRoutingTable());
        await processor.StartAsync();
        try
        {
            for (var index = 0; index < capacity; index++)
                Assert.True(processor.TryProcessMessageResult(AdmissionFailure($"lane-{index}", Guid.NewGuid())));
            await allStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(processor.TryProcessMessageResult(AdmissionFailure("overflow", Guid.NewGuid())));
            Assert.Equal(capacity, Volatile.Read(ref started));
        }
        finally
        {
            release.TrySetResult();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OutstandingSend_CancellationMustRetainPacketUntilTransportCompletes(bool useTimeout)
    {
        const ushort protocolId = 0x2306;
        using var manager = Substitute.For<IServerChannelManager>();
        var channel = Substitute.For<IServerChannel>();
        manager.GetChannel("held-packet").Returns(channel);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.When(value => value.Dispose()).Do(_ => closed.TrySetResult());
        byte[]? observedFrame = null;
        channel.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async call =>
        {
            var memory = call.ArgAt<ReadOnlyMemory<byte>>(0);
            using var registration = call.ArgAt<CancellationToken>(1).Register(() => cancelled.TrySetResult());
            started.TrySetResult();
            // Model a transport that acknowledges cancellation before its write has actually ended.
            await release.Task;
            observedFrame = memory.ToArray();
            completed.TrySetResult();
            return false;
        });
        var serializer = new BufferProbeSerializer(protocolId);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings
            {
                ProcessorThreadCount = 2, ChannelCapacity = 8,
                SendTimeout = useTimeout ? TimeSpan.FromMilliseconds(100) : TimeSpan.FromSeconds(10)
            },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        Task? stop = null;
        try
        {
            await processor.ProcessMessageResultAsync(BufferResponse("held-packet", protocolId, new BufferProbePayload(0xD3, 256 * 1024)));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (!useTimeout) stop = processor.StopAsync();
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(completed.Task.IsCompleted);
            if (stop is not null) Assert.False(stop.IsCompleted);
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            if (useTimeout) await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await (stop ?? processor.StopAsync()).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(MessagePacket.TryReadFrom(observedFrame!, out var packet));
            Assert.Equal(256 * 1024, packet.Payload.Length);
            Assert.All(packet.Payload.ToArray(), value => Assert.Equal((byte)0xD3, value));
            ForceFullCollection();
            Assert.All(serializer.LargeBuffers, buffer => Assert.False(buffer.IsAlive));
        }
        finally
        {
            release.TrySetResult();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task ExpiredSend_MustCloseSlowChannelAndReleaseItsWorker()
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var slow = Substitute.For<IServerChannel>();
        manager.GetChannel("slow").Returns(slow);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        slow.When(channel => channel.Dispose()).Do(_ => closed.TrySetResult());
        slow.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, call.ArgAt<CancellationToken>(1));
                return true;
            });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { SendTimeout = TimeSpan.FromMilliseconds(100) },
            routingTable: new TestRoutingTable());
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(AdmissionFailure("slow", Guid.NewGuid()));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task ConcurrentResponseWriters_MustDeliverEveryResponse_WhenCapacityIsOne()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("competing-writers");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 1 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(), routingTable: new TestRoutingTable());
        // Fill before starting the consumer: all remaining writes must take the slow path.
        var writes = Enumerable.Range(0, 200).Select(_ => processor.ProcessMessageResultAsync(
            AdmissionFailure(transport.Id, Guid.NewGuid())).AsTask()).ToArray();
        Assert.True(writes.Skip(1).All(write => !write.IsCompleted));
        await processor.StartAsync();
        await Task.WhenAll(writes).WaitAsync(TimeSpan.FromSeconds(10));
        await SpinUntilAsync(() => transport.SentFrames.Count == writes.Length);
        Assert.Equal(writes.Length, transport.SentFrames.Count);
    }

    [Fact]
    public async Task ImmediateAdmissionResponse_ReturnsFalseWhenFull_AndSendsRecognizableBusyCode()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("busy-response");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 1 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(), routingTable: new TestRoutingTable());
        var id = Guid.NewGuid();
        Assert.True(processor.TryProcessMessageResult(AdmissionFailure(transport.Id, id)));
        Assert.False(processor.TryProcessMessageResult(AdmissionFailure(transport.Id, Guid.NewGuid())));
        await processor.StartAsync();
        await SpinUntilAsync(() => transport.SentFrames.Count == 1);
        Assert.True(MessagePacket.TryReadFrom(transport.SentFrames[0], out var packet));
        Assert.Equal(id, packet.Header.MessageId);
        Assert.Equal(MessageType.Error, packet.Header.Type);
        Assert.Equal("SERVER_BUSY", MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!.ErrorCode);
    }

    private static MessageProcessedEventArgs AdmissionFailure(string connection, Guid id) => new(
        new ServiceCallContext(connection, id, "Test", "Call", 0, null, MessageType.Request,
            DateTime.UtcNow, 0, MessageFlags.None), null, TimeSpan.Zero, 0, false,
        new RpcAdmissionException("Server capacity is exhausted."));

    [Theory]
    [InlineData(NullableResponseKind.String, 0x2101)]
    [InlineData(NullableResponseKind.Dto, 0x2102)]
    [InlineData(NullableResponseKind.NullableInt, 0x2103)]
    public async Task ProcessMessageResultAsync_WhenNullableSuccessIsNull_MustSendTypedMemoryPackNull(
        NullableResponseKind responseKind,
        ushort protocolId)
    {
        using var channelManager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport($"conn-null-{responseKind}");
        channelManager.AddChannel(transport);
        var serializer = new NullableResponseSerializer(protocolId, responseKind);

        using var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));

        await processor.StartAsync();

        var messageId = Guid.NewGuid();
        var callContext = new ServiceCallContext(
            connectionId: transport.Id,
            messageId: messageId,
            serviceName: "NullableResponseHub",
            methodName: "GetNullable",
            protocolId: protocolId,
            requestData: null,
            messageType: MessageType.Request,
            receivedTime: DateTime.UtcNow,
            processorId: 0,
            flags: MessageFlags.None);

        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            callContext,
            result: null,
            processingTime: TimeSpan.FromMilliseconds(1),
            dispatcherId: 0,
            success: true));

        await SpinUntilAsync(() => transport.SentFrames.Count == 1);

        MessagePacket.TryReadFrom(transport.SentFrames[0], out var packet).Should().BeTrue();
        packet.Header.Type.Should().Be(MessageType.Response);
        packet.Header.MessageId.Should().Be(messageId);
        packet.Payload.Length.Should().BeGreaterThan(0, "MemoryPack null 必须有类型对应的 wire 标记");
        serializer.SerializeCallCount.Should().Be(1, "成功 null 必须经过协议对应的强类型序列化器");

        switch (responseKind)
        {
            case NullableResponseKind.String:
                MemoryPackSerializer.Deserialize<string?>(packet.Payload).Should().BeNull();
                break;
            case NullableResponseKind.Dto:
                MemoryPackSerializer.Deserialize<NullableResponseDto?>(packet.Payload).Should().BeNull();
                break;
            case NullableResponseKind.NullableInt:
                MemoryPackSerializer.Deserialize<int?>(packet.Payload).Should().BeNull();
                break;
        }
    }

    [Fact]
    public async Task ProcessMessageResultAsync_WhenLegacySerializerReceivesNull_MustKeepEmptyPayloadBypass()
    {
        const ushort protocolId = 0x2104;
        using var channelManager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("conn-legacy-null");
        channelManager.AddChannel(transport);
        var serializer = new LegacyNullRejectingSerializer(protocolId);

        using var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();

        var callContext = new ServiceCallContext(
            connectionId: transport.Id,
            messageId: Guid.NewGuid(),
            serviceName: "LegacyHub",
            methodName: "CompleteAsync",
            protocolId: protocolId,
            requestData: null,
            messageType: MessageType.Request,
            receivedTime: DateTime.UtcNow,
            processorId: 0,
            flags: MessageFlags.None);
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            callContext,
            result: null,
            processingTime: TimeSpan.Zero,
            dispatcherId: 0,
            success: true));

        await SpinUntilAsync(() => transport.SentFrames.Count == 1);

        MessagePacket.TryReadFrom(transport.SentFrames[0], out var packet).Should().BeTrue();
        packet.Payload.Length.Should().Be(0);
        serializer.SerializeCallCount.Should().Be(0,
            "未 opt-in typed-null 的既有 serializer 不应在升级后突然收到 null");
    }

    [Fact]
    public async Task StartAsync_WhenRoutingTableHasMissingResponseSerializer_MustFail()
    {
        using var channelManager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        using var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(),
            routingTable: new TestRoutingTable(0x7777));

        var act = async () => await processor.StartAsync();

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*0x7777*");
    }

    [Fact]
    public async Task PreCanceledStartThenDispose_MustReleaseWorkersAndQueueRegistration()
    {
        var registrationsBefore = RuntimeQueueMetrics.GetSnapshots()
            .Count(snapshot => snapshot.QueueName == "pipeline.response");
        using var channelManager = new ServerChannelManager(
            NullLogger<ServerChannelManager>.Instance);
        var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(),
            routingTable: new TestRoutingTable());
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        var start = () => processor.StartAsync(cancellation.Token);
        await start.Should().ThrowAsync<OperationCanceledException>();

        var dispose = () => processor.Dispose();
        dispose.Should().NotThrow();
        dispose.Should().NotThrow("subsequent disposal joins the cached cleanup task");
        RuntimeQueueMetrics.GetSnapshots()
            .Count(snapshot => snapshot.QueueName == "pipeline.response")
            .Should().Be(registrationsBefore);
    }

    [Fact]
    public async Task ProcessMessageResultAsync_WhenSuccessSerializationFails_MustSendErrorFrame()
    {
        using var channelManager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("conn-serialize-fail");
        channelManager.AddChannel(transport);

        using var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ThrowingResponseSerializer(0x1234)),
            routingTable: new TestRoutingTable(0x1234));

        await processor.StartAsync();

        var messageId = Guid.NewGuid();
        var callContext = new ServiceCallContext(
            connectionId: "conn-serialize-fail",
            messageId: messageId,
            serviceName: "RoomHub",
            methodName: "Send",
            protocolId: 0x1234,
            requestData: null,
            messageType: MessageType.Request,
            receivedTime: DateTime.UtcNow,
            processorId: 0,
            flags: MessageFlags.None);

        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            callContext,
            result: "this result cannot be serialized by the registered serializer",
            processingTime: TimeSpan.FromMilliseconds(1),
            dispatcherId: 0,
            success: true));

        await SpinUntilAsync(() => transport.SentFrames.Count == 1);

        MessagePacket.TryReadFrom(transport.SentFrames[0], out var packet).Should().BeTrue();
        packet.Header.Type.Should().Be(MessageType.Error);
        packet.Header.MessageId.Should().Be(messageId);
        packet.Header.ProtocolId.Should().Be(0x1234);

        var error = MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!;
        error.ErrorCode.Should().Be("INVALID_OPERATION");
        error.ErrorMessage.Should().Contain("响应序列化失败");
    }

    [Fact]
    public async Task IdleWorker_MustNotRetainLastCompletedResponseResult()
    {
        const ushort protocolId = 0x2201;
        using var channelManager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("conn-response-retention");
        channelManager.AddChannel(transport);
        using var processor = new ResponseProcessor(
            channelManager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new RetentionProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();

        var callContext = new ServiceCallContext(
            connectionId: transport.Id,
            messageId: Guid.NewGuid(),
            serviceName: "RetentionHub",
            methodName: "Get",
            protocolId: protocolId,
            requestData: null,
            messageType: MessageType.Request,
            receivedTime: DateTime.UtcNow,
            processorId: 0,
            flags: MessageFlags.None);
        var resultReference = EnqueueRetentionProbe(processor, callContext);

        await SpinUntilAsync(() => transport.SentFrames.Count == 1);
        ForceFullCollection();

        resultReference.IsAlive.Should().BeFalse(
            "an idle response worker must clear completed batch entries and loop locals");
    }

    private static async Task SpinUntilAsync(Func<bool> condition)
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!condition())
        {
            cts.Token.ThrowIfCancellationRequested();
            await Task.Delay(20, cts.Token);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference EnqueueRetentionProbe(
        ResponseProcessor processor,
        ServiceCallContext callContext)
    {
        var result = new object();
        var resultReference = new WeakReference(result);
        var enqueue = processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            callContext,
            result,
            TimeSpan.Zero,
            dispatcherId: 0,
            success: true));
        enqueue.IsCompletedSuccessfully.Should().BeTrue();
        enqueue.GetAwaiter().GetResult();
        return resultReference;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void ForceFullCollection()
    {
        for (var i = 0; i < 3; i++)
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }
    }

    private sealed class TestRoutingTable : IServiceRoutingTable
    {
        private readonly ushort[] _protocolIds;

        public TestRoutingTable(params ushort[] protocolIds)
        {
            _protocolIds = protocolIds;
        }

        public ReadOnlySpan<ushort> EnumerateProtocolIds() => _protocolIds;

        public bool IsProtocolIdValid(string hub, ushort protocolId)
            => _protocolIds.Contains(protocolId);

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            ushort protocolId,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            string hub,
            ushort protocolId,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            ushort protocolId,
            string serviceKey,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            string hub,
            ushort protocolId,
            string serviceKey,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }

    private sealed class TestResponseSerializerRegistry : IResponseSerializerRegistry
    {
        private readonly IResponseSerializer[] _serializers;
        private readonly Dictionary<ushort, IResponseSerializer> _byProtocolId = new();

        public TestResponseSerializerRegistry(params IResponseSerializer[] serializers)
        {
            _serializers = serializers;
            foreach (var serializer in serializers)
            {
                _byProtocolId[serializer.ProtocolId] = serializer;
            }
        }

        public bool TryGetSerializer(ushort protocolId, [NotNullWhen(true)] out IResponseSerializer? serializer)
            => _byProtocolId.TryGetValue(protocolId, out serializer);

        public ReadOnlySpan<IResponseSerializer> EnumerateSerializers() => _serializers;
    }

    private sealed class ThrowingResponseSerializer : IResponseSerializer
    {
        public ThrowingResponseSerializer(ushort protocolId)
        {
            ProtocolId = protocolId;
        }

        public ushort ProtocolId { get; }

        public void Serialize(object response, IBufferWriter<byte> writer)
            => throw new InvalidOperationException("serializer failed");

        public ValueTask SerializeAsync(object response, IBufferWriter<byte> writer, CancellationToken cancellationToken = default)
        {
            Serialize(response, writer);
            return ValueTask.CompletedTask;
        }

        public bool TryGetTypedSerializer<T>(out Action<T, IBufferWriter<byte>> serializer)
        {
            serializer = null!;
            return false;
        }
    }

    private sealed class RetentionProbeSerializer(ushort protocolId) : IResponseSerializer
    {
        public ushort ProtocolId { get; } = protocolId;

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            writer.GetSpan(1)[0] = 1;
            writer.Advance(1);
        }

        public ValueTask SerializeAsync(
            object response,
            IBufferWriter<byte> writer,
            CancellationToken cancellationToken = default)
        {
            Serialize(response, writer);
            return ValueTask.CompletedTask;
        }

        public bool TryGetTypedSerializer<T>(out Action<T, IBufferWriter<byte>> serializer)
        {
            serializer = null!;
            return false;
        }
    }

    public enum NullableResponseKind
    {
        String,
        Dto,
        NullableInt,
    }

    private sealed class NullableResponseSerializer : INullResponseSerializer
    {
        private readonly NullableResponseKind _responseKind;

        public NullableResponseSerializer(ushort protocolId, NullableResponseKind responseKind)
        {
            ProtocolId = protocolId;
            _responseKind = responseKind;
        }

        public ushort ProtocolId { get; }

        public int SerializeCallCount { get; private set; }

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            response.Should().BeNull();
            SerializeCallCount++;

            switch (_responseKind)
            {
                case NullableResponseKind.String:
                    string? stringValue = null;
                    MemoryPackSerializer.Serialize(writer, stringValue);
                    break;
                case NullableResponseKind.Dto:
                    NullableResponseDto? dtoValue = null;
                    MemoryPackSerializer.Serialize(writer, dtoValue);
                    break;
                case NullableResponseKind.NullableInt:
                    int? intValue = null;
                    MemoryPackSerializer.Serialize(writer, intValue);
                    break;
            }
        }

        public ValueTask SerializeAsync(object response, IBufferWriter<byte> writer, CancellationToken cancellationToken = default)
        {
            Serialize(response, writer);
            return ValueTask.CompletedTask;
        }

        public bool TryGetTypedSerializer<T>(out Action<T, IBufferWriter<byte>> serializer)
        {
            serializer = null!;
            return false;
        }
    }

    private sealed class LegacyNullRejectingSerializer : IResponseSerializer
    {
        public LegacyNullRejectingSerializer(ushort protocolId) => ProtocolId = protocolId;

        public ushort ProtocolId { get; }

        public int SerializeCallCount { get; private set; }

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            SerializeCallCount++;
            ArgumentNullException.ThrowIfNull(response);
        }

        public ValueTask SerializeAsync(
            object response,
            IBufferWriter<byte> writer,
            CancellationToken cancellationToken = default)
        {
            Serialize(response, writer);
            return ValueTask.CompletedTask;
        }

        public bool TryGetTypedSerializer<T>(out Action<T, IBufferWriter<byte>> serializer)
        {
            serializer = null!;
            return false;
        }
    }
}

[MemoryPackable]
public partial class NullableResponseDto
{
    public string? Value { get; set; }
}
