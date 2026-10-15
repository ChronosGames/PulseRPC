using PulseRPC.Benchmark.Clustering;
using PulseRPC.Benchmark.Soak;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class SoakHarnessAllocationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResponseMatches_MustRequireTheEntirePayloadAndExactRoute(bool healthy)
    {
        var suffix = healthy ? "|node-a>node-b" : "|node-a>node-b>node-c";
        foreach (var payload in new[] { "", "0000000000000042:payload", "a\0b", "中文🦊", "payload|node-a>node-b" })
        {
            var expected = payload + suffix;
            Assert.True(ClusterRpcSoak.ResponseMatches(expected, payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(null, payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(payload, payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(expected + "!", payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(expected[..^1], payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(payload + suffix.Replace("node-a", "node-A"), payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches(payload + (healthy ? "|node-a>node-b>node-c" : "|node-a>node-b"), payload, healthy));
            Assert.False(ClusterRpcSoak.ResponseMatches("!" + expected, payload, healthy));
            if (payload.Length > 0)
                Assert.False(ClusterRpcSoak.ResponseMatches("!" + payload[1..] + suffix, payload, healthy));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ResponseMatches_MustNotAllocateAnotherPayloadSizedString(bool healthy)
    {
        const int iterations = 1024;
        var payload = "0000000000000042:" + new string('x', 1007);
        var response = payload + (healthy ? "|node-a>node-b" : "|node-a>node-b>node-c");
        for (var index = 0; index < 256; index++)
            Assert.True(ClusterRpcSoak.ResponseMatches(response, payload, healthy));

        var matches = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
            if (ClusterRpcSoak.ResponseMatches(response, payload, healthy)) matches++;
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(iterations, matches);
        Assert.True(bytes <= iterations * 32L,
            $"Response validation allocated {(double)bytes / iterations:F1} B/check; budget is 32 B.");
    }

    [Fact]
    public void SerializerLookup_MustReturnTheRegisteredInstanceOrNullForUnknownProtocol()
    {
        var registry = ThreeHopResponseSerializerRegistry.Instance;
        foreach (var expected in registry.EnumerateSerializers())
        {
            Assert.True(registry.TryGetSerializer(expected.ProtocolId, out var actual));
            Assert.Same(expected, actual);
        }
        Assert.False(registry.TryGetSerializer(ushort.MaxValue, out var missing));
        Assert.Null(missing);
    }

    [Fact]
    public void SerializerLookup_MustNotAllocatePredicateClosures()
    {
        const int iterations = 1024;
        var registry = ThreeHopResponseSerializerRegistry.Instance;
        var expected = registry.EnumerateSerializers()[^1];
        for (var index = 0; index < 256; index++)
        {
            registry.TryGetSerializer(expected.ProtocolId, out _);
            registry.TryGetSerializer(ushort.MaxValue, out _);
        }

        var correct = 0;
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            if (registry.TryGetSerializer(expected.ProtocolId, out var actual) && ReferenceEquals(expected, actual)) correct++;
            if (!registry.TryGetSerializer(ushort.MaxValue, out var missing) && missing is null) correct++;
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(iterations * 2, correct);
        Assert.True(bytes <= iterations * 2L * 16,
            $"Serializer lookup allocated {(double)bytes / (iterations * 2):F1} B/lookup; budget is 16 B.");
    }
}
