using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using MemoryPack;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Contexts;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class NodeCallerSnapshotAllocationTests(ITestOutputHelper output)
{
    private static readonly Func<IPulseContext, NodeCallerContextSnapshot> Capture =
        typeof(TransportBackedNodeLink).GetMethod("CaptureCaller", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<IPulseContext, NodeCallerContextSnapshot>>();

    [Theory]
    [InlineData(false, 192)]
    [InlineData(true, 384)]
    public void CaptureCaller_PerClaimAllocationMustExcludeDiscardedPropertyDictionaries(bool withProperties, int budget)
    {
        const int claimCount = 32;
        const int iterations = 512;
        using var empty = CreateContext(0, withProperties);
        using var populated = CreateContext(claimCount, withProperties);
        for (var index = 0; index < 128; index++)
        {
            GC.KeepAlive(Capture(empty));
            GC.KeepAlive(Capture(populated));
        }

        var emptyBytes = Measure(empty, iterations);
        var populatedBytes = Measure(populated, iterations);
        var bytesPerClaim = (double)(populatedBytes - emptyBytes) / (iterations * claimCount);
        output.WriteLine($"properties={withProperties}, empty={emptyBytes / iterations} B/capture, " +
            $"populated={populatedBytes / iterations} B/capture, delta={bytesPerClaim:F2} B/claim");
        bytesPerClaim.Should().BeLessThanOrEqualTo(budget,
            "each copied claim needs an independent property collection, without an extra discarded dictionary");
    }

    [Fact]
    public void CaptureCaller_PropertiesMustRetainWireValuesAndRemainIndependent()
    {
        using var context = CreateContext(2, withProperties: true);
        var source = context.User!.Claims.ToArray();
        source[0].Properties["Source"] = "case-sensitive";
        source[1].Properties.Clear();
        var first = Capture(context);
        var second = Capture(context);
        var copy = first.Identities.Single().Claims;
        var restored = MemoryPackSerializer.Deserialize<NodeCallerContextSnapshot>(MemoryPackSerializer.Serialize(first))!;

        for (var index = 0; index < source.Length; index++)
        {
            copy[index].Type.Should().Be(source[index].Type);
            copy[index].Value.Should().Be(source[index].Value);
            copy[index].ValueType.Should().Be(source[index].ValueType);
            copy[index].Issuer.Should().Be(source[index].Issuer);
            copy[index].OriginalIssuer.Should().Be(source[index].OriginalIssuer);
            copy[index].Properties.Should().Equal(source[index].Properties);
            restored.Identities[0].Claims[index].Properties.Should().Equal(source[index].Properties);
            copy[index].Properties.Should().NotBeSameAs(source[index].Properties);
            copy[index].Properties.Should().NotBeSameAs(second.Identities[0].Claims[index].Properties);
        }

        source[0].Properties["source"] = "source-mutated";
        copy[0].Properties["Source"] = "snapshot-mutated";
        copy[1].Properties["new"] = "first-only";
        copy[0].Properties["source"].Should().Be("original");
        source[0].Properties["Source"].Should().Be("case-sensitive");
        second.Identities[0].Claims[0].Properties["Source"].Should().Be("case-sensitive");
        second.Identities[0].Claims[1].Properties.Should().BeEmpty();
        source[1].Properties.Should().BeEmpty();
    }

    private static PulseContextData CreateContext(int count, bool withProperties)
    {
        var claims = Enumerable.Range(0, count).Select(index =>
        {
            var claim = new Claim("permission", index.ToString(), ClaimValueTypes.String, "issuer", "original-issuer");
            if (withProperties) claim.Properties["source"] = "original";
            return claim;
        });
        return new PulseContextData { User = new ClaimsPrincipal(new ClaimsIdentity(claims, "snapshot-test")) };
    }

    private static long Measure(IPulseContext context, int iterations)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++) GC.KeepAlive(Capture(context));
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }
}
