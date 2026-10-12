using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using MemoryPack;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Serialization;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Security;
using PulseRPC.Server.Transport;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

public class ClusterResponseBufferTests(ITestOutputHelper output)
{
    private const ushort ProtocolId = 0x2345;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ask_ReusesSerializationScratchAfterWarmup(bool versioned)
    {
        var serializer = new ProbeSerializer();
        var harness = new Harness(versioned, serializer, new Payload(0xA1, 16 * 1024));
        await harness.InvokeAsync(0);
        serializer.ResetAllocatedBytes();

        for (var i = 0; i < 64; i++)
        {
            var result = await harness.InvokeAsync(0);
            Assert.Equal(16 * 1024, result.Length);
            Assert.Equal(0xA1, result[0]);
            Assert.Equal(0xA1, result[^1]);
        }

        output.WriteLine($"Versioned={versioned}; 64 x 16KiB scratch allocation={serializer.BufferAllocatedBytes} bytes");
        Assert.True(serializer.BufferAllocatedBytes < 64 * 1024,
            $"Scratch allocated {serializer.BufferAllocatedBytes} bytes after warmup; the owned result array is deliberately excluded from this measurement.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ask_ReturnedArrayRemainsOwnedAfterLaterSerialization(bool versioned)
    {
        var harness = new Harness(versioned, new ProbeSerializer(),
            new Payload(0xA1, 31), new Payload(0xB2, 16 * 1024), new Payload(0xC3, 31));

        var first = await harness.InvokeAsync(0);
        var second = await harness.InvokeAsync(1);
        var third = await harness.InvokeAsync(2);

        Assert.NotSame(first, third);
        AssertBytes(first, 0xA1, 31);
        AssertBytes(second, 0xB2, 16 * 1024);
        AssertBytes(third, 0xC3, 31);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Ask_PartialSerializationFailureDoesNotContaminateNextResponse(bool versioned, bool cancellation)
    {
        var harness = new Harness(versioned, new ProbeSerializer(),
            new Payload(0xA1, 23), new Payload(0xEE, 4096, cancellation ? Failure.Cancellation : Failure.Exception),
            new Payload(0xB2, 7));
        var first = await harness.InvokeAsync(0);

        if (cancellation)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => harness.InvokeAsync(1));
        else
            await Assert.ThrowsAsync<InvalidOperationException>(() => harness.InvokeAsync(1));

        AssertBytes(await harness.InvokeAsync(2), 0xB2, 7);
        AssertBytes(first, 0xA1, 23);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ask_ConcurrentSerializersKeepWritersExclusive(bool versioned)
    {
        using var barrier = new Barrier(2);
        IBufferWriter<byte>? firstWriter = null;
        IBufferWriter<byte>? secondWriter = null;
        var serializer = new ProbeSerializer
        {
            AfterWrite = (payload, writer) =>
            {
                if (payload.Marker == 0xA1) firstWriter = writer;
                else secondWriter = writer;
                Assert.True(barrier.SignalAndWait(TimeSpan.FromSeconds(5)),
                    "Both serializers must enter concurrently; the pool lock must not cover serialization.");
            },
        };
        var harness = new Harness(versioned, serializer, new Payload(0xA1, 4096), new Payload(0xB2, 4096));

        var first = Task.Factory.StartNew(() => harness.InvokeAsync(0), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        var second = Task.Factory.StartNew(() => harness.InvokeAsync(1), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.NotNull(firstWriter);
        Assert.NotNull(secondWriter);
        Assert.NotSame(firstWriter, secondWriter);
        AssertBytes(await first, 0xA1, 4096);
        AssertBytes(await second, 0xB2, 4096);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ask_SynchronousNestedSerializationKeepsOuterWriterExclusive(bool versioned)
    {
        Harness? harness = null;
        IBufferWriter<byte>? outerWriter = null;
        IBufferWriter<byte>? innerWriter = null;
        byte[]? nestedResult = null;
        var serializer = new ProbeSerializer
        {
            AfterWrite = (payload, writer) =>
            {
                if (payload.Marker == 0xB2) { innerWriter = writer; return; }
                outerWriter = writer;
                // InvokeAsync establishes a separate authenticated node scope, including V2 negotiation.
                nestedResult = CompleteSynchronously(harness!.InvokeAsync(1));
                writer.GetSpan(1)[0] = 0xCC;
                writer.Advance(1);
            },
        };
        harness = new Harness(versioned, serializer, new Payload(0xA1, 3), new Payload(0xB2, 5));

        var result = await harness.InvokeAsync(0);

        Assert.NotNull(outerWriter);
        Assert.NotNull(innerWriter);
        Assert.NotSame(outerWriter, innerWriter);
        Assert.Equal(new byte[] { 0xA1, 0xA1, 0xA1, 0xCC }, result);
        AssertBytes(nestedResult!, 0xB2, 5);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Ask_DoesNotRetainOversizedScratchWhileIdle(bool versioned)
    {
        var serializer = new ProbeSerializer();
        var harness = new Harness(versioned, serializer, new Payload(0xD1, 256 * 1024));
        InvokeAndForget(harness);
        Assert.NotNull(serializer.LargeBuffer);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();

        Assert.False(serializer.LargeBuffer!.IsAlive,
            "The hub must not retain an exceptional large scratch array after serialization returns.");
        GC.KeepAlive(harness);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Ask_PreservesTypedNullOptIn(bool versioned, bool typedNull)
    {
        ProbeSerializer serializer = typedNull ? new TypedNullSerializer() : new ProbeSerializer();
        var harness = new Harness(versioned, serializer, new object?[] { null });

        var result = await harness.InvokeAsync(0);

        Assert.Equal(typedNull ? 1 : 0, serializer.SerializeCalls);
        if (typedNull)
        {
            Assert.NotEmpty(result);
            Assert.Null(MemoryPackSerializer.Deserialize<string?>(result));
        }
        else Assert.Empty(result);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void InvokeAndForget(Harness harness)
    {
        var pending = harness.InvokeAsync(0);
        Assert.True(pending.IsCompletedSuccessfully);
        Assert.Equal(256 * 1024, pending.GetAwaiter().GetResult().Length);
    }

    private static byte[] CompleteSynchronously(Task<byte[]> pending)
    {
        Assert.True(pending.IsCompletedSuccessfully, "the fake route and directory complete synchronously");
        return pending.GetAwaiter().GetResult();
    }

    private static void AssertBytes(byte[] bytes, byte marker, int length)
    {
        Assert.Equal(length, bytes.Length);
        Assert.All(bytes, value => Assert.Equal(marker, value));
    }

    private enum Failure { None, Exception, Cancellation }
    private sealed record Payload(byte Marker, int Length, Failure Failure = Failure.None);

    private class ProbeSerializer : IResponseSerializer
    {
        private long _allocatedBytes;
        private int _serializeCalls;
        public ushort ProtocolId => ClusterResponseBufferTests.ProtocolId;
        public long BufferAllocatedBytes => Interlocked.Read(ref _allocatedBytes);
        public int SerializeCalls => Volatile.Read(ref _serializeCalls);
        public WeakReference? LargeBuffer { get; private set; }
        public Action<Payload, IBufferWriter<byte>>? AfterWrite { get; init; }
        public void ResetAllocatedBytes() => Interlocked.Exchange(ref _allocatedBytes, 0);

        public void Serialize(object response, IBufferWriter<byte> writer)
        {
            Interlocked.Increment(ref _serializeCalls);
            if (response is null)
            {
                string? value = null;
                MemoryPackSerializer.Serialize(writer, value);
                return;
            }
            var payload = (Payload)response;
            // Isolate scratch growth from mocks, framing and the required owned result ToArray.
            var before = GC.GetAllocatedBytesForCurrentThread();
            var memory = writer.GetMemory(payload.Length);
            Interlocked.Add(ref _allocatedBytes, GC.GetAllocatedBytesForCurrentThread() - before);
            memory.Span[..payload.Length].Fill(payload.Marker);
            writer.Advance(payload.Length);
            if (payload.Length > 64 * 1024 && MemoryMarshal.TryGetArray<byte>(memory, out var array))
                LargeBuffer = new WeakReference(array.Array!);
            if (payload.Failure == Failure.Exception) throw new InvalidOperationException("Serializer failed after writing.");
            if (payload.Failure == Failure.Cancellation) throw new OperationCanceledException("Serializer cancelled after writing.");
            AfterWrite?.Invoke(payload, writer);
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

    private sealed class TypedNullSerializer : ProbeSerializer, INullResponseSerializer { }

    private sealed class Registry(IResponseSerializer serializer) : IResponseSerializerRegistry
    {
        private readonly IResponseSerializer[] _serializers = [serializer];
        public bool TryGetSerializer(ushort protocolId, [NotNullWhen(true)] out IResponseSerializer? found)
        {
            found = protocolId == ProtocolId ? _serializers[0] : null;
            return found is not null;
        }
        public ReadOnlySpan<IResponseSerializer> EnumerateSerializers() => _serializers;
    }

    private sealed class Harness
    {
        private readonly bool _versioned;
        private readonly ClusterInternalHub _hub;

        public Harness(bool versioned, IResponseSerializer serializer, params object?[] results)
        {
            _versioned = versioned;
            var route = Substitute.For<IServiceRoutingTable>();
            route.IsProtocolIdValid("RoomHub", ProtocolId).Returns(true);
            route.RouteByProtocolIdAsync(Arg.Any<IServiceProvider>(), "RoomHub", ProtocolId, "room-1",
                    Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>())
                .Returns(call => new ValueTask<object?>(results[call.ArgAt<ReadOnlyMemory<byte>>(4).Span[0]]));
            var directory = Substitute.For<IActorDirectory>();
            directory.ResolveAsync("RoomHub", "room-1", Arg.Any<CancellationToken>())
                .Returns(new ActorPlacement("node-local", "lease-1", DateTime.UtcNow.AddHours(1).Ticks));
            _hub = new ClusterInternalHub(Substitute.For<INodeAuthenticator>(), Substitute.For<IServerChannelManager>(),
                Substitute.For<INodeLink>(), Substitute.For<IServiceProvider>(), NullLogger<ClusterInternalHub>.Instance,
                route, new Registry(serializer), actorDirectory: directory,
                topologyOptions: Options.Create(new ClusterTopologyOptions { LocalNodeId = "node-local" }),
                wireOptions: Options.Create(new ClusterNodeWireOptions { AllowLegacyActorProtocol = true }));
        }

        public async Task<byte[]> InvokeAsync(byte resultIndex)
        {
            var authentication = new AuthenticationContext("node-connection");
            authentication.SetServiceAuthentication("node-peer", "node-peer", token: NodeConnectionGate.NodeConnectionScope,
                scopes: [NodeConnectionGate.NodeConnectionScope]);
            authentication.Properties[NodeWireProtocol.NegotiatedNodeIdPropertyName] = "node-peer";
            authentication.Properties[NodeWireProtocol.NegotiatedWireVersionPropertyName] = NodeWireProtocol.CurrentWireVersion;
            authentication.Properties[NodeWireProtocol.NegotiatedCapabilitiesPropertyName] = NodeWireProtocol.SupportedCapabilities;
            using var scope = PulseContext.SetContext(PulseContextData.FromAuthenticationContext(authentication) with
            {
                ConnectionId = "node-connection",
            });
            var body = new byte[] { resultIndex };
            if (!_versioned) return await _hub.AskActorAsync("RoomHub", "room-1", ProtocolId, body);
            return await _hub.AskActorV2Async(NodeWireProtocol.SerializeActorInvocation(new NodeActorInvocationEnvelope
            {
                WireVersion = NodeWireProtocol.CurrentWireVersion, Hub = "RoomHub", Key = "room-1",
                ProtocolId = ProtocolId, LeaseId = "lease-1", MessageId = Guid.NewGuid(), Body = body,
            }));
        }
    }
}
