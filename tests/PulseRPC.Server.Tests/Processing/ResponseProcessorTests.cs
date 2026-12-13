using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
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
using PulseRPC.Shared;
using PulseRPC.Shared.Buffers;
using PulseRPC.Shared.Tcp;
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

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ResponseLimit_MustUseActualPacketSizeAndReplyAtTheBoundary(int delta)
    {
        const int maximumPacketSize = 1024 * 1024;
        var header = new MessageHeader(MessageType.Response, string.Empty, string.Empty)
        {
            ProtocolId = ResponseLimitProtocolId
        };
        var payloadLength = maximumPacketSize - sizeof(int) - MemoryPackSerializer.Serialize(header).Length + delta;
        var probe = await RunResponseLimitProbeAsync(new LimitProbePayload(payloadLength));

        Assert.Equal(2, probe.Frames.Length);
        Assert.True(MessagePacket.TryReadFrom(probe.Frames[0], out var packet));
        Assert.Equal(probe.RequestId, packet.Header.MessageId);
        if (delta <= 0)
        {
            Assert.Equal(MessageType.Response, packet.Header.Type);
            Assert.Equal(maximumPacketSize + delta, probe.Frames[0].Length);
            Assert.Equal(payloadLength, packet.Payload.Length);
            Assert.True(packet.Payload.IndexOfAnyExcept((byte)0xE1) < 0);
        }
        else
        {
            AssertResponseTooLarge(probe.Frames[0], probe.RequestId);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseLimit_MustRejectSingleHugeSpanAndCumulativeGrowthBeforeGrantingMemory(bool incremental)
    {
        const int hugeSize = 8 * 1024 * 1024;
        var probe = await RunResponseLimitProbeAsync(new LimitProbePayload(
            hugeSize, incremental ? 64 * 1024 : hugeSize));

        Assert.Equal(2, probe.Frames.Length);
        AssertResponseTooLarge(probe.Frames[0], probe.RequestId);
        Assert.True(probe.Serializer.AdvancedBytesForProbe < 1024 * 1024,
            $"The serializer committed {probe.Serializer.AdvancedBytesForProbe} bytes before rejection.");
        if (!incremental)
        {
            Assert.Equal(0, probe.Serializer.GrantedBytesForProbe);
            Assert.True(probe.Serializer.AllocatedBytesForProbe < 1024 * 1024,
                "An oversized GetSpan request must fail before allocating its requested buffer.");
        }
    }

    [Theory]
    [InlineData('x')]
    [InlineData('é')]
    public async Task ResponseLimit_MemoryPackUtf8ScratchMustNotRejectAValidPayload(char character)
    {
        // MemoryPack 1.21.4 requests up to three bytes per UTF-16 character before
        // advancing by the actual UTF-8 length. Both payloads are below 1 MiB.
        var payload = new string(character, 400 * 1024);
        var probe = await RunResponseLimitProbeAsync(payload);

        Assert.Equal(2, probe.Frames.Length);
        Assert.True(MessagePacket.TryReadFrom(probe.Frames[0], out var packet));
        Assert.Equal(probe.RequestId, packet.Header.MessageId);
        Assert.Equal(MessageType.Response, packet.Header.Type);
        Assert.Equal(payload, MemoryPackSerializer.Deserialize<string>(packet.Payload));
        Assert.True(probe.Frames[0].Length < 1024 * 1024);
    }

    [Fact]
    public async Task ResponseLimit_MemoryPackArrayAtActualPacketLimitMustRoundTrip()
    {
        var header = new MessageHeader(MessageType.Response, string.Empty, string.Empty)
        {
            ProtocolId = ResponseLimitProtocolId
        };
        var payload = new byte[1024 * 1024 - sizeof(int) - MemoryPackSerializer.Serialize(header).Length - sizeof(int)];
        payload.AsSpan().Fill(0xA7);
        var probe = await RunResponseLimitProbeAsync(payload);

        Assert.Equal(2, probe.Frames.Length);
        Assert.True(MessagePacket.TryReadFrom(probe.Frames[0], out var packet));
        Assert.Equal(MessageType.Response, packet.Header.Type);
        Assert.Equal(1024 * 1024, probe.Frames[0].Length);
        Assert.Equal(payload, MemoryPackSerializer.Deserialize<byte[]>(packet.Payload));
    }

    [Fact]
    public async Task ResponseLimit_MemoryPackUtf8ActualBytesOverLimitMustFail()
    {
        var probe = await RunResponseLimitProbeAsync(new string('中', 400 * 1024));

        Assert.Equal(2, probe.Frames.Length);
        AssertResponseTooLarge(probe.Frames[0], probe.RequestId);
    }

    [Fact]
    public async Task ResponseLimit_SerializationFailureMustLeaveTheNextResponseAndLaneClean()
    {
        var probe = await RunResponseLimitProbeAsync(new LimitProbePayload(128 * 1024, 16 * 1024, true));

        Assert.Equal(2, probe.Frames.Length);
        Assert.True(MessagePacket.TryReadFrom(probe.Frames[0], out var packet));
        Assert.Equal(probe.RequestId, packet.Header.MessageId);
        Assert.Equal(MessageType.Error, packet.Header.Type);
        var error = MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!;
        Assert.Equal("INVALID_OPERATION", error.ErrorCode);
        Assert.Contains("响应序列化失败", error.ErrorMessage);
        Assert.True(probe.Frames[0].Length < 4096);
    }

    [Fact]
    public async Task ResponseLimit_OversizedErrorMustReplyWithTheSameBoundedFallback()
    {
        var probe = await RunResponseLimitProbeAsync(null,
            new InvalidOperationException(new string('x', 2 * 1024 * 1024)));

        Assert.Equal(2, probe.Frames.Length);
        AssertResponseTooLarge(probe.Frames[0], probe.RequestId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseLimit_FailedReplyMustCloseOnlyItsOriginalConnection(bool throwOnSend)
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var original = Substitute.For<IServerChannel>();
        var replacement = Substitute.For<IServerChannel>();
        IServerChannel current = original;
        manager.GetChannel("reused-response-connection").Returns(_ => Volatile.Read(ref current));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        original.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(async _ =>
        {
            started.TrySetResult();
            await release.Task;
            completed.TrySetResult();
            if (throwOnSend) throw new IOException("controlled send failure");
            return false;
        });
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ResponseLimitSerializer()),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        try
        {
            await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
                new ServiceCallContext("reused-response-connection", Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                    null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = original },
                new LimitProbePayload(31), TimeSpan.Zero, 0, true));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Volatile.Write(ref current, replacement);
            release.TrySetResult();
            await completed.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
            original.Received(1).Dispose();
            replacement.DidNotReceive().Dispose();
            await replacement.DidNotReceive().SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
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
    public async Task ResponsePreparation_ErrorSerializerFailureMustCloseCapturedConnection(bool oversizedResult)
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var original = Substitute.For<IServerChannel>();
        var replacement = Substitute.For<IServerChannel>();
        IServerChannel current = original;
        manager.GetChannel("preparation-generation").Returns(_ => Volatile.Read(ref current));
        var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var provider = new FailingErrorSerializerProvider(() =>
        {
            Volatile.Write(ref current, replacement);
            failed.TrySetResult();
        });
        using var processor = new ResponseProcessor(manager, serializerProvider: provider,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ResponseLimitSerializer()),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext("preparation-generation", Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = original },
            oversizedResult ? new LimitProbePayload(8 * 1024 * 1024) : null, TimeSpan.Zero, 0, oversizedResult,
            oversizedResult ? null : new InvalidOperationException("application failure")));
        await failed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        original.Received(1).Dispose();
        replacement.DidNotReceive().Dispose();
        await replacement.DidNotReceive().SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        Assert.Equal(1, provider.CallCount);
        var budget = (BufferBudget)typeof(ResponseProcessor)
            .GetField("_serializationBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        Assert.Equal(0, budget.UsedBytes);
    }

    [Fact]
    public async Task ResponsePreparation_StaleGenerationMustBeDiscardedBeforeCallingTheSerializer()
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var original = Substitute.For<IServerChannel>();
        var replacement = Substitute.For<IServerChannel>();
        manager.GetChannel("stale-preparation").Returns(replacement);
        var nextSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        replacement.SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>()).Returns(_ =>
        {
            nextSent.TrySetResult();
            return Task.FromResult(true);
        });
        var provider = new FailingErrorSerializerProvider(() => { });
        using var processor = new ResponseProcessor(manager, serializerProvider: provider,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ResponseLimitSerializer()),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext("stale-preparation", Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = original },
            new LimitProbePayload(8 * 1024 * 1024), TimeSpan.Zero, 0, true));
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext("stale-preparation", Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = replacement },
            new LimitProbePayload(7), TimeSpan.Zero, 0, true));
        await nextSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, provider.CallCount);
        original.DidNotReceive().Dispose();
        replacement.DidNotReceive().Dispose();
    }

    private sealed class FailingErrorSerializerProvider(Action beforeFailure) : ISerializerProvider, ISerializer
    {
        public int CallCount { get; private set; }
        public ISerializer Create(MethodType methodType, MethodInfo? methodInfo) => this;
        public void Serialize<T>(IBufferWriter<byte> writer, in T value)
        {
            CallCount++;
            writer.GetSpan(1)[0] = 0xCC;
            writer.Advance(1);
            beforeFailure();
            throw new InvalidOperationException("controlled error serializer failure");
        }
        public T Deserialize<T>(in ReadOnlySequence<byte> bytes) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(2048, null)]
    [InlineData(2 * 1024 * 1024, null)]
    [InlineData(64 * 1024, 0)]
    [InlineData(64 * 1024, 1)]
    public async Task ResponseLimit_TcpSendLimitMustReturnSmallErrorAndKeepTheNextResponseUsable(int resultLength, int? advanceCount)
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var transport = new LimitedResponseTransport(1024);
        using var channel = new ServerTransportChannel(transport);
        manager.GetChannel(transport.Id).Returns(channel);
        var serializer = new ResponseLimitSerializer();
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        var requestId = Guid.NewGuid();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, requestId, "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = channel },
            new LimitProbePayload(resultLength, AdvanceCount: advanceCount), TimeSpan.Zero, 0, true));
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = channel },
            new LimitProbePayload(7), TimeSpan.Zero, 0, true));
        await SpinUntilAsync(() => transport.Frames.Count == 2 || transport.Disposed.Task.IsCompleted);
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(transport.Disposed.Task.IsCompleted);
        var frames = transport.Frames.ToArray();
        Assert.Equal(2, frames.Length);
        AssertResponseTooLarge(frames[0], requestId);
        Assert.All(frames, frame => Assert.True(frame.Length <= 1024));
        Assert.True(MessagePacket.TryReadFrom(frames[1], out var next));
        Assert.Equal(MessageType.Response, next.Header.Type);
        Assert.Equal(7, next.Payload.Length);
        if (resultLength > 1024 * 1024 || advanceCount is not null)
        {
            Assert.Equal(7, serializer.GrantedBytesForProbe);
            Assert.True(serializer.AllocatedBytesForProbe < 16 * 1024,
                "A small TCP send limit must also bound MemoryPack temporary capacity before allocation.");
        }
    }

    [Theory]
    [InlineData(32)]
    [InlineData(128)]
    public async Task ResponseLimit_UnsendableSmallErrorMustCloseCapturedGenerationWithoutSending(int maximumSendSize)
    {
        using var manager = Substitute.For<IServerChannelManager>();
        var transport = new LimitedResponseTransport(maximumSendSize);
        using var original = new ServerTransportChannel(transport);
        var replacement = Substitute.For<IServerChannel>();
        var lookups = 0;
        manager.GetChannel(transport.Id).Returns(_ =>
            Interlocked.Increment(ref lookups) == 1 ? original : replacement);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ResponseLimitSerializer()),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = original },
            new LimitProbePayload(2048), TimeSpan.Zero, 0, true));
        await transport.Disposed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        Assert.Equal(0, transport.SendAttempts);
        replacement.DidNotReceive().Dispose();
        await replacement.DidNotReceive().SendAsync(Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
    }

    private sealed class LimitedResponseTransport(int maximumSendSize)
        : TcpTransport(new PulseRPC.Shared.TcpTransportOptions { MaxSendPacketSize = maximumSendSize }), PulseRPC.Shared.IServerTransport
    {
        public override string Id => "limited-response-tcp";
        public ConcurrentQueue<byte[]> Frames { get; } = new();
        public TaskCompletionSource Disposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int SendAttempts { get; private set; }

        public override Task<bool> SendAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
        {
            SendAttempts++;
            if (data.Length > _options.MaxSendPacketSize) return Task.FromResult(false);
            Frames.Enqueue(data.ToArray());
            return Task.FromResult(true);
        }

        public Task CloseAsync(CancellationToken cancellationToken = default)
        {
            Dispose();
            return Task.CompletedTask;
        }

        public override void Dispose()
        {
            base.Dispose();
            Disposed.TrySetResult();
        }
    }

    private const ushort ResponseLimitProtocolId = 0x2308;

    private static void AssertResponseTooLarge(byte[] frame, Guid requestId)
    {
        Assert.True(MessagePacket.TryReadFrom(frame, out var packet));
        Assert.Equal(requestId, packet.Header.MessageId);
        Assert.Equal(ResponseLimitProtocolId, packet.Header.ProtocolId);
        Assert.Equal(MessageType.Error, packet.Header.Type);
        Assert.Equal(MessageFlags.Error, packet.Header.Flags);
        var error = MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!;
        Assert.Equal("RESPONSE_TOO_LARGE", error.ErrorCode);
        Assert.False(string.IsNullOrWhiteSpace(error.ErrorMessage));
        Assert.True(frame.Length < 4096, "The size-limit error must not retain the oversized result or error details.");
    }

    private static async Task<(Guid RequestId, byte[][] Frames, ResponseLimitSerializer Serializer)> RunResponseLimitProbeAsync(
        object? payload, Exception? exception = null)
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var frames = new ConcurrentQueue<byte[]>();
        var nextSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var nextId = Guid.NewGuid();
        var transport = new MockServerTransport("response-size-limit")
        {
            SendHandler = (memory, _) =>
            {
                var frame = memory.ToArray();
                frames.Enqueue(frame);
                if (MessagePacket.TryReadFrom(frame, out var packet) && packet.Header.MessageId == nextId)
                    nextSent.TrySetResult();
                return Task.FromResult(true);
            }
        };
        manager.AddChannel(transport);
        var serializer = new ResponseLimitSerializer();
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 4 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        await processor.StartAsync();
        var requestId = Guid.NewGuid();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, requestId, "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None),
            payload, TimeSpan.Zero, 0, exception is null, exception));
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(transport.Id, nextId, "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None),
            new LimitProbePayload(7, Marker: 0x7D), TimeSpan.Zero, 0, true));
        await nextSent.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));

        var captured = frames.ToArray();
        Assert.NotEmpty(captured);
        Assert.True(MessagePacket.TryReadFrom(captured[^1], out var next));
        Assert.Equal(nextId, next.Header.MessageId);
        Assert.Equal(MessageType.Response, next.Header.Type);
        Assert.Equal(7, next.Payload.Length);
        Assert.True(next.Payload.IndexOfAnyExcept((byte)0x7D) < 0);
        var queue = (ResponseQueue)typeof(ResponseProcessor)
            .GetField("_responses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        Assert.Equal(0, queue.Count);
        Assert.Equal(0, (int)typeof(ResponseProcessor)
            .GetField("_activeSends", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!);
        var budget = (BufferBudget)typeof(ResponseProcessor)
            .GetField("_serializationBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        Assert.Equal(0, budget.UsedBytes);
        Assert.Equal(0, transport.DisposeCount);
        return (requestId, captured, serializer);
    }

    private sealed record LimitProbePayload(int Length, int ChunkSize = 0, bool ThrowAfterWrite = false, byte Marker = 0xE1, int? AdvanceCount = null);

    private sealed class ResponseLimitSerializer : IResponseSerializer
    {
        public ushort ProtocolId => ResponseLimitProtocolId;
        public int GrantedBytesForProbe { get; private set; }
        public int AdvancedBytesForProbe { get; private set; }
        public long AllocatedBytesForProbe { get; private set; }

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            if (response is string text)
            {
                MemoryPackSerializer.Serialize(writer, text);
                return;
            }
            if (response is byte[] bytes)
            {
                MemoryPackSerializer.Serialize(writer, bytes);
                return;
            }
            var payload = (LimitProbePayload)response;
            var before = GC.GetAllocatedBytesForCurrentThread();
            try
            {
                var remaining = payload.Length;
                while (remaining > 0)
                {
                    var count = Math.Min(remaining, payload.ChunkSize == 0 ? remaining : payload.ChunkSize);
                    var span = writer.GetSpan(count);
                    if (payload.Marker == 0xE1) GrantedBytesForProbe += count;
                    span[..count].Fill(payload.Marker);
                    var advanced = payload.AdvanceCount ?? count;
                    writer.Advance(advanced);
                    if (payload.Marker == 0xE1) AdvancedBytesForProbe += advanced;
                    remaining -= count;
                }
                if (payload.ThrowAfterWrite) throw new InvalidOperationException("Failure after partial response write.");
            }
            finally
            {
                if (payload.Marker == 0xE1)
                    AllocatedBytesForProbe += GC.GetAllocatedBytesForCurrentThread() - before;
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
            .CreateDelegate<Action<ResponseTask, int, BoundedBufferWriter, object>>(processor);
        using var writer = new BoundedBufferWriter(1024 * 1024, maxBufferCapacity: 3 * 1024 * 1024 + 256);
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
        // Includes the header object, the pooled packet owner and the non-TCP send timer. The header
        // is serialized straight into the writer and disabled logs must not allocate argument arrays.
        var bytesPerResponse = (double)allocated / iterations;
        Assert.True(bytesPerResponse <= 320,
            $"Successful synchronous response allocated {bytesPerResponse:F1} B; budget is 320 B.");
    }

    [Theory]
    [InlineData(128)]
    [InlineData(256 * 1024)]
    public async Task ResponseSerialization_TcpMustSerializeIntoTheFinalFrameOwner(int payloadLength)
    {
        const ushort protocolId = 0x2310;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        var serializer = new FinalFrameProbeSerializer(protocolId);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 8 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(serializer),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        try
        {
            await processor.ProcessMessageResultAsync(BufferResponse(channel.Id, protocolId,
                new BufferProbePayload(0xC7, payloadLength)));
            var frame = await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(serializer.Buffers.TryDequeue(out var serialized));
            Assert.True(MemoryMarshal.TryGetArray(frame, out var sent));
            Assert.Same(serialized.Array, sent.Array);
            Assert.True(serialized.Offset >= sent.Offset + FrameHeader.Size + sizeof(int));
            Assert.True(MessagePacket.TryReadFrom(frame.Span[FrameHeader.Size..], out var packet));
            Assert.Equal(protocolId, packet.Header.ProtocolId);
            Assert.Equal(payloadLength, packet.Payload.Length);
            Assert.True(packet.Payload.IndexOfAnyExcept((byte)0xC7) < 0);
            Assert.True(fixture.Transport.SendMemoryBudget.UsedBytes >= sent.Count);
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    private static int ActiveSends(ResponseProcessor processor)
        => (int)typeof(ResponseProcessor)
            .GetField("_activeSends", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;

    private static int ResponsesCount(ResponseProcessor processor)
        => ((ResponseQueue)typeof(ResponseProcessor)
            .GetField("_responses", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!).Count;

    [Fact]
    public async Task Response_WithPerConnectionLimitOne_MustKeepASingleActiveSenderPerConnection()
    {
        // 网关玩家画像：MaxConcurrentMessagesPerConnection=1 时，同一连接任意时刻只有一次在飞写出，
        // 第二条响应必须排队、等前一条 CompleteSend 之后才发出（与今日单活跃发送者等价）。
        const ushort protocolId = 0x2320;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 64, MaxConcurrentMessagesPerConnection = 1 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        try
        {
            Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload(0xA1, 64))));
            await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload(0xB2, 64))));

            Assert.Equal(1, ActiveSends(processor));
            Assert.Equal(2, ResponsesCount(processor));
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(16)]
    public async Task DirectSend_MustRespectConnectionLimitWhileSerializingActualWrites(int limit)
    {
        // 在途响应可流水；实际 TCP 写出仍由单一发送循环串行执行。
        const ushort protocolId = 0x2321;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 256, MaxConcurrentMessagesPerConnection = limit },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        try
        {
            for (var i = 0; i < limit; i++)
                Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload((byte)i, 64))));
            await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await SpinUntilAsync(() => ActiveSends(processor) == limit);
            Assert.Equal(limit, ActiveSends(processor));

            Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload(0xFF, 64))));
            Assert.Equal(limit, ActiveSends(processor));
            Assert.Equal(limit + 1, ResponsesCount(processor));
            Assert.Equal(1, fixture.Stream.WriteCalls);
            fixture.Stream.Release();
            await SpinUntilAsync(() => fixture.Stream.Frames.Count == limit + 1 &&
                ActiveSends(processor) == 0 && ResponsesCount(processor) == 0);
            Assert.Equal(0, ActiveSends(processor));
            Assert.Equal(0, ResponsesCount(processor));
            Assert.Equal(1, fixture.Stream.MaxConcurrentWrites);
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(16)]
    public async Task TcpResponse_OnlyMultiplexedConnectionsMustBypassThePump(int limit)
    {
        // 串行连接用泵释放消息 worker；多路复用连接的直送不依赖泵启动。
        const ushort protocolId = 0x2325;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 64, MaxConcurrentMessagesPerConnection = limit },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        try
        {
            Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload(0xA1, 64))));
            if (limit == 1)
            {
                Assert.Equal(0, ActiveSends(processor));
                Assert.Equal(1, ResponsesCount(processor));
                Assert.False(fixture.Stream.FirstWrite.Task.IsCompleted);
                await processor.StartAsync();
            }
            var frame = await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.True(MessagePacket.TryReadFrom(frame.Span[FrameHeader.Size..], out var packet));
            Assert.Equal(protocolId, packet.Header.ProtocolId);
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task DirectSend_NonTcpChannel_MustFallBackToThePump()
    {
        // 非 TCP 不能直送：未开泵时非 TCP 响应只排队、不发出；开泵后由泵投递。
        const ushort protocolId = 0x2322;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("non-tcp-pump");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 16, MaxConcurrentMessagesPerConnection = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));

        Assert.True(processor.TryProcessMessageResult(BufferResponse(transport.Id, protocolId, new BufferProbePayload(0xA1, 64))));
        await Task.Delay(100);
        Assert.Empty(transport.SentFrames);
        Assert.Equal(1, ResponsesCount(processor));

        await processor.StartAsync();
        try
        {
            await SpinUntilAsync(() => transport.SentFrames.Count == 1);
        }
        finally
        {
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Fact]
    public async Task DirectSend_StopMustDrainInFlightSends()
    {
        // 关闭排空：直送在飞时 Stop 不得提前完成，必须等实际写出结束，_activeSends 归零。
        const ushort protocolId = 0x2323;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 64, MaxConcurrentMessagesPerConnection = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        for (var i = 0; i < 4; i++)
            Assert.True(processor.TryProcessMessageResult(BufferResponse(channel.Id, protocolId, new BufferProbePayload((byte)i, 64))));
        await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(ActiveSends(processor) > 0);

        var stop = processor.StopAsync();
        await Task.Delay(100);
        Assert.False(stop.IsCompleted, "stop must drain in-flight direct sends before completing");
        fixture.Stream.Release();
        await stop.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, ActiveSends(processor));
    }

    [Fact]
    public async Task DirectSend_ExpectedChannelMismatch_MustNotWriteTheResponse()
    {
        // ExpectedChannel 不匹配不写出：响应捕获的 TCP generation 已不是当前连接（GetChannel 返回不同/为空）时，不得直送。
        const ushort protocolId = 0x2324;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var expected = new ServerTransportChannel(fixture.Transport);
        using var manager = Substitute.For<IServerChannelManager>();
        manager.GetChannel(fixture.Transport.Id).Returns((IServerChannel?)null);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 1, ChannelCapacity = 64, MaxConcurrentMessagesPerConnection = 16 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        try
        {
            var mismatched = new MessageProcessedEventArgs(
                new ServiceCallContext(fixture.Transport.Id, Guid.NewGuid(), "BufferHub", "Get", protocolId, null,
                    MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None) { ExpectedChannel = expected },
                new BufferProbePayload(0xA1, 64), TimeSpan.Zero, 0, true);
            Assert.True(processor.TryProcessMessageResult(mismatched));
            await Task.Delay(150);
            Assert.False(fixture.Stream.FirstWrite.Task.IsCompleted,
                "a response whose captured generation is no longer current must not be written");
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseSerialization_TcpOwnerMustSurviveCancellationUntilActualWriteEnds(bool useTimeout)
    {
        const ushort protocolId = 0x2311;
        const int payloadLength = 256 * 1024;
        await using var fixture = await ResponseTcpFixture.CreateAsync();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        var serializer = new FinalFrameProbeSerializer(protocolId);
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
            await processor.ProcessMessageResultAsync(BufferResponse(channel.Id, protocolId,
                new BufferProbePayload(0xB6, payloadLength)));
            var frame = await fixture.Stream.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var heldBytes = fixture.Transport.SendMemoryBudget.UsedBytes;
            Assert.True(heldBytes >= frame.Length);
            if (!useTimeout) stop = processor.StopAsync();
            await fixture.Stream.CancellationObserved.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Assert.False(fixture.Stream.FirstWriteCompleted.Task.IsCompleted);
            Assert.Equal(heldBytes, fixture.Transport.SendMemoryBudget.UsedBytes);
            if (stop is not null) Assert.False(stop.IsCompleted);
            Assert.True(serializer.Buffers.TryDequeue(out var serialized));
            Assert.True(MemoryMarshal.TryGetArray(frame, out var sent));
            Assert.Same(serialized.Array, sent.Array);
            Assert.True(MessagePacket.TryReadFrom(frame.Span[FrameHeader.Size..], out var packet));
            Assert.True(packet.Payload.IndexOfAnyExcept((byte)0xB6) < 0);
            fixture.Stream.Release();
            await fixture.Stream.FirstWriteCompleted.Task.WaitAsync(TimeSpan.FromSeconds(3));
            await (stop ?? processor.StopAsync()).WaitAsync(TimeSpan.FromSeconds(3));
            Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
            Assert.Equal(0, (int)typeof(ResponseProcessor).GetField("_activeSends", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(processor)!);
        }
        finally
        {
            fixture.Stream.Release();
            await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResponseSerialization_TcpErrorRewriteMustPreserveFramingAndTheNextResponse(bool throwAfterWrite)
    {
        const ushort protocolId = 0x2312;
        await using var fixture = await ResponseTcpFixture.CreateAsync(maximumPacketSize: 1024);
        fixture.Stream.Release();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 8 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new FinalFrameProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        await processor.StartAsync();
        var first = BufferResponse(channel.Id, protocolId,
            new BufferProbePayload(0xAA, throwAfterWrite ? 128 : 2048, throwAfterWrite));
        await processor.ProcessMessageResultAsync(first);
        await processor.ProcessMessageResultAsync(BufferResponse(channel.Id, protocolId, new BufferProbePayload(0xD4, 31)));
        await SpinUntilAsync(() => fixture.Stream.Frames.Count == 2);
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var frames = fixture.Stream.Frames.ToArray();
        Assert.All(frames, frame => Assert.InRange(frame.Length, FrameHeader.Size + 1, FrameHeader.Size + 1024));
        Assert.True(MessagePacket.TryReadFrom(frames[0].AsSpan(FrameHeader.Size), out var error));
        Assert.Equal(first.CallContext.MessageId, error.Header.MessageId);
        Assert.Equal(MessageType.Error, error.Header.Type);
        Assert.Equal(throwAfterWrite ? "INVALID_OPERATION" : "RESPONSE_TOO_LARGE",
            MemoryPackSerializer.Deserialize<ErrorResponse>(error.Payload)!.ErrorCode);
        Assert.True(MessagePacket.TryReadFrom(frames[1].AsSpan(FrameHeader.Size), out var next));
        Assert.Equal(MessageType.Response, next.Header.Type);
        Assert.Equal(31, next.Payload.Length);
        Assert.True(next.Payload.IndexOfAnyExcept((byte)0xD4) < 0);
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ResponseSerialization_TcpMemoryPackBoundaryMustPreserveHeaderBytesAndNextResponse(int delta)
    {
        const int maximumPacketSize = 1024;
        await using var fixture = await ResponseTcpFixture.CreateAsync(maximumPacketSize);
        fixture.Stream.Release();
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = manager.AddChannel(fixture.Transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = 2, ChannelCapacity = 8 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new ResponseLimitSerializer()),
            routingTable: new TestRoutingTable(ResponseLimitProtocolId));
        var requestId = Guid.NewGuid();
        var header = new MessageHeader(MessageType.Response, string.Empty, string.Empty)
        {
            MessageId = requestId,
            ProtocolId = ResponseLimitProtocolId
        };
        var payload = new byte[maximumPacketSize - sizeof(int) - MemoryPackSerializer.Serialize(header).Length - sizeof(int) + delta];
        payload.AsSpan().Fill(0x6C);
        await processor.StartAsync();
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(channel.Id, requestId, "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None),
            payload, TimeSpan.Zero, 0, true));
        await processor.ProcessMessageResultAsync(new MessageProcessedEventArgs(
            new ServiceCallContext(channel.Id, Guid.NewGuid(), "LimitHub", "Get", ResponseLimitProtocolId,
                null, MessageType.Request, DateTime.UtcNow, 0, MessageFlags.None),
            new byte[] { 0x7D }, TimeSpan.Zero, 0, true));
        await SpinUntilAsync(() => fixture.Stream.Frames.Count == 2);
        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        var frames = fixture.Stream.Frames.ToArray();
        Assert.True(MessagePacket.TryReadFrom(frames[0].AsSpan(FrameHeader.Size), out var packet));
        Assert.Equal(requestId, packet.Header.MessageId);
        Assert.Equal(delta > 0 ? MessageType.Error : MessageType.Response, packet.Header.Type);
        if (delta > 0)
        {
            header.Type = MessageType.Error;
            header.Flags = MessageFlags.Error;
            Assert.Equal("RESPONSE_TOO_LARGE", MemoryPackSerializer.Deserialize<ErrorResponse>(packet.Payload)!.ErrorCode);
            Assert.True(frames[0].Length <= maximumPacketSize + FrameHeader.Size);
        }
        else
        {
            Assert.Equal(maximumPacketSize + delta + FrameHeader.Size, frames[0].Length);
            Assert.Equal(payload, MemoryPackSerializer.Deserialize<byte[]>(packet.Payload));
        }
        header.Timestamp = packet.Header.Timestamp;
        var expectedHeader = MemoryPackSerializer.Serialize(header);
        Assert.Equal(expectedHeader.Length, BinaryPrimitives.ReadInt32LittleEndian(frames[0].AsSpan(FrameHeader.Size)));
        Assert.True(expectedHeader.AsSpan().SequenceEqual(frames[0].AsSpan(FrameHeader.Size + sizeof(int), expectedHeader.Length)));
        Assert.True(MessagePacket.TryReadFrom(frames[1].AsSpan(FrameHeader.Size), out var next));
        Assert.Equal(MessageType.Response, next.Header.Type);
        Assert.Equal(new byte[] { 0x7D }, MemoryPackSerializer.Deserialize<byte[]>(next.Payload));
        Assert.Equal(0, fixture.Transport.SendMemoryBudget.UsedBytes);
    }

    private sealed class FinalFrameProbeSerializer(ushort protocolId) : IResponseSerializer
    {
        public ushort ProtocolId => protocolId;
        public ConcurrentQueue<ArraySegment<byte>> Buffers { get; } = new();

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            var payload = (BufferProbePayload)response;
            var memory = writer.GetMemory(payload.Length);
            memory.Span[..payload.Length].Fill(payload.Marker);
            writer.Advance(payload.Length);
            Assert.True(MemoryMarshal.TryGetArray<byte>(memory, out var array));
            Buffers.Enqueue(array);
            if (payload.ThrowAfterWrite) throw new InvalidOperationException("Controlled partial response serialization failure.");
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

    private sealed class ResponseTcpFixture(TcpServerTransport transport, ResponseWriteStream stream,
        NetworkStream originalStream, Socket peer) : IAsyncDisposable
    {
        public TcpServerTransport Transport { get; } = transport;
        public ResponseWriteStream Stream { get; } = stream;

        public static async Task<ResponseTcpFixture> CreateAsync(int maximumPacketSize = 1024 * 1024)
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
                var transport = new TcpServerTransport("response-final-owner", socket,
                    new TcpTransportOptions { MaxSendPacketSize = maximumPacketSize, MaxBufferedSendBytes = 8 * 1024 * 1024 });
                var streamField = typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var originalStream = (NetworkStream)streamField.GetValue(transport)!;
                var stream = new ResponseWriteStream(socket);
                streamField.SetValue(transport, stream);
                typeof(TcpTransport).GetMethod("StartSendTask", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(transport, null);
                return new ResponseTcpFixture(transport, stream, originalStream, peer);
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
            Transport.Dispose();
            originalStream.Dispose();
            peer.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class ResponseWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private int _writeCalls, _activeWrites, _maxConcurrentWrites;
        public int WriteCalls => Volatile.Read(ref _writeCalls);
        public int MaxConcurrentWrites => Volatile.Read(ref _maxConcurrentWrites);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<ReadOnlyMemory<byte>> FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource CancellationObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource FirstWriteCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentQueue<byte[]> Frames { get; } = new();
        public void Release() => _release.TrySetResult();

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCalls);
            var active = Interlocked.Increment(ref _activeWrites);
            var maximum = Volatile.Read(ref _maxConcurrentWrites);
            while (active > maximum)
            {
                var observed = Interlocked.CompareExchange(ref _maxConcurrentWrites, active, maximum);
                if (observed == maximum) break;
                maximum = observed;
            }
            try
            {
                using var registration = cancellationToken.Register(() => CancellationObserved.TrySetResult());
                FirstWrite.TrySetResult(buffer);
                await _release.Task;
                for (var offset = 0; offset < buffer.Length;)
                {
                    Assert.Equal(ProtocolConstants.ProtocolMagic,
                        BinaryPrimitives.ReadUInt16LittleEndian(buffer.Span.Slice(offset)));
                    var length = BinaryPrimitives.ReadInt32LittleEndian(buffer.Span.Slice(offset + 2));
                    Assert.InRange(length, 1, buffer.Length - offset - FrameHeader.Size);
                    Frames.Enqueue(buffer.Slice(offset, FrameHeader.Size + length).ToArray());
                    offset += FrameHeader.Size + length;
                }
                FirstWriteCompleted.TrySetResult();
            }
            finally { Interlocked.Decrement(ref _activeWrites); }
        }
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

    [Fact]
    public async Task ResponseSerialization_CachedSmallBuffersMustStayBoundedAndReleaseOnStop()
    {
        const ushort protocolId = 0x2305;
        const int pumpCount = 2;
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var transport = new MockServerTransport("buffer-idle-capacity");
        manager.AddChannel(transport);
        using var processor = new ResponseProcessor(manager,
            options: new ResponseProcessorSettings { ProcessorThreadCount = pumpCount, ChannelCapacity = 32 },
            responseSerializerRegistry: new TestResponseSerializerRegistry(new BufferProbeSerializer(protocolId)),
            routingTable: new TestRoutingTable(protocolId));
        var budget = (BufferBudget)typeof(ResponseProcessor)
            .GetField("_serializationBudget", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(processor)!;
        await processor.StartAsync();
        for (var index = 0; index < 16; index++)
            await processor.ProcessMessageResultAsync(BufferResponse(transport.Id, protocolId,
                new BufferProbePayload((byte)index, 16 * 1024)));
        await SpinUntilAsync(() => transport.SentFrames.Count == 16);

        // This budget measures all writer-owned capacity, including each pump's idle scratch.
        // Keeping that capacity charged is conservative; it is not outstanding network I/O.
        Assert.InRange(budget.UsedBytes, 1L, pumpCount * 64L * 1024);

        await processor.StopAsync().WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(0, budget.UsedBytes);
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
