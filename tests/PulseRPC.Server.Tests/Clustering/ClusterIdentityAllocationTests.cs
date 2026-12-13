using System;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ClusterIdentityAllocationTests
{
    private static readonly Func<NodeClaimsIdentitySnapshot, ClaimsIdentity> RestoreIdentity =
        typeof(ClusterInternalHub).GetMethod("RestoreIdentity", BindingFlags.NonPublic | BindingFlags.Static)!
            .CreateDelegate<Func<NodeClaimsIdentitySnapshot, ClaimsIdentity>>();

    private static object? _allocationSink;
    private readonly ITestOutputHelper _output;

    public ClusterIdentityAllocationTests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void RestoreIdentity_PreservesIdentityAndOrderedDuplicateClaimMetadata()
    {
        var snapshot = CreateIdentitySnapshot();

        var identity = RestoreIdentity(snapshot);

        identity.AuthenticationType.Should().Be("jwt");
        identity.IsAuthenticated.Should().BeTrue();
        identity.NameClaimType.Should().Be("player-name");
        identity.RoleClaimType.Should().Be("game-role");
        identity.Name.Should().Be("Player Seven");
        new ClaimsPrincipal(identity).IsInRole("moderator").Should().BeTrue();
        var claims = identity.Claims.ToArray();
        claims.Should().HaveCount(snapshot.Claims.Length);
        for (var index = 0; index < claims.Length; index++)
        {
            var expected = snapshot.Claims[index];
            var actual = claims[index];
            actual.Subject.Should().BeSameAs(identity);
            actual.Type.Should().Be(expected.Type);
            actual.Value.Should().Be(expected.Value);
            actual.ValueType.Should().Be(expected.ValueType);
            actual.Issuer.Should().Be(expected.Issuer);
            actual.OriginalIssuer.Should().Be(expected.OriginalIssuer);
            actual.Properties.Should().BeEquivalentTo(expected.Properties);
        }

        claims.Count(claim => claim.Type == "tenant" && claim.Value == "alpha").Should().Be(2);
        claims[2].Should().NotBeSameAs(claims[3], "duplicate claims remain separate mutable objects");
        claims[2].Properties["source"] = "changed-duplicate";
        claims[3].Properties.Should().Contain("source", "gateway");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void RestoreIdentity_EmptyAnonymousIdentityPreservesDefaultClaimTypes(string? authenticationType)
    {
        var snapshot = new NodeClaimsIdentitySnapshot { AuthenticationType = authenticationType };

        var identity = RestoreIdentity(snapshot);

        identity.AuthenticationType.Should().Be(authenticationType);
        identity.IsAuthenticated.Should().BeFalse();
        identity.Name.Should().BeNull();
        identity.NameClaimType.Should().Be(ClaimsIdentity.DefaultNameClaimType);
        identity.RoleClaimType.Should().Be(ClaimsIdentity.DefaultRoleClaimType);
        identity.Claims.Should().BeEmpty();
    }

    [Fact]
    public void RestoreIdentity_MutationsDoNotCrossRequestsOrChangeTheSnapshot()
    {
        var snapshot = CreateIdentitySnapshot();
        var first = RestoreIdentity(snapshot);
        var second = RestoreIdentity(snapshot);
        var firstClaim = first.Claims.First(claim => claim.Type == "tenant");
        var secondClaim = second.Claims.First(claim => claim.Type == "tenant");

        firstClaim.Properties["source"] = "first-request";
        firstClaim.Properties["request-only"] = "private";
        first.RemoveClaim(firstClaim);
        first.AddClaim(new Claim("request-only", "private", ClaimValueTypes.String,
            "request-issuer", "request-issuer", first));

        second.Should().NotBeSameAs(first);
        secondClaim.Should().NotBeSameAs(firstClaim);
        secondClaim.Subject.Should().BeSameAs(second);
        secondClaim.Properties.Should().Contain("source", "gateway");
        secondClaim.Properties.Should().NotContainKey("request-only");
        second.Claims.Should().HaveCount(snapshot.Claims.Length);
        second.HasClaim("request-only", "private").Should().BeFalse();
        snapshot.Claims[2].Properties.Should().Contain("source", "gateway");
        snapshot.Claims[2].Properties.Should().NotContainKey("request-only");

        snapshot.Claims[2].Properties["source"] = "updated-snapshot";
        var third = RestoreIdentity(snapshot);
        third.Claims.First(claim => claim.Type == "tenant").Properties.Should().Contain("source", "updated-snapshot");
        secondClaim.Properties.Should().Contain("source", "gateway");
        firstClaim.Properties.Should().Contain("source", "first-request");
    }

    [Fact]
    public async Task RestoreIdentity_ConcurrentRequestsKeepClaimsAndSubjectsIsolatedAcrossAwait()
    {
        const int requestCount = 8;
        var snapshot = CreateIdentitySnapshot();
        var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var allRestored = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoredCount = 0;
        var requests = Enumerable.Range(0, requestCount).Select(request => Task.Run(async () =>
        {
            await start.Task;
            var identity = RestoreIdentity(snapshot);
            var claim = identity.Claims.First(item => item.Type == "tenant");
            var requestValue = request.ToString();
            claim.Properties["request"] = requestValue;
            if (Interlocked.Increment(ref restoredCount) == requestCount)
                allRestored.SetResult(true);

            await allRestored.Task.WaitAsync(TimeSpan.FromSeconds(5));
            claim.Subject.Should().BeSameAs(identity);
            claim.Properties.Should().Contain("request", requestValue);
            identity.Claims.Should().OnlyContain(item => ReferenceEquals(item.Subject, identity));
            return identity;
        })).ToArray();
        start.SetResult(true);

        var identities = await Task.WhenAll(requests).WaitAsync(TimeSpan.FromSeconds(10));

        for (var first = 0; first < identities.Length; first++)
            for (var second = first + 1; second < identities.Length; second++)
                identities[first].Should().NotBeSameAs(identities[second]);
        snapshot.Claims[2].Properties.Should().NotContainKey("request");
        var later = RestoreIdentity(snapshot);
        later.Claims.Should().OnlyContain(claim => !claim.Properties.ContainsKey("request"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RestoreIdentity_AllocationGrowthFitsOneOwnedClaimPerSnapshotClaim(bool withProperties)
    {
        const int iterations = 256;
        const int smallCount = 4;
        const int largeCount = 32;
        var small = CreateAllocationSnapshot(smallCount, withProperties);
        var large = CreateAllocationSnapshot(largeCount, withProperties);
        // Resolve the private entry point once, and warm the CLR claim/list paths
        // before counting. Snapshot creation, reflection and assertions are excluded.
        MeasureRestoreAllocations(small, 64);
        MeasureRestoreAllocations(large, 64);
        MeasureSingleClaimAllocations(small.Claims[0], 64);

        var smallBytes = MeasureRestoreAllocations(small, iterations);
        var largeBytes = MeasureRestoreAllocations(large, iterations);
        var singleClaimBytes = (double)MeasureSingleClaimAllocations(small.Claims[0], iterations) / iterations;
        var bytesPerAddedClaim = (double)(largeBytes - smallBytes) / (iterations * (largeCount - smallCount));
        // Calibrate object/dictionary size on this runtime rather than asserting
        // private CLR fields. Allow list growth and headroom, but not a second Claim.
        var budget = singleClaimBytes * 1.25 + 32;
        _output.WriteLine($"properties={withProperties}: small={smallBytes / iterations} B/identity, " +
            $"large={largeBytes / iterations} B/identity, growth={bytesPerAddedClaim:F2} B/claim, " +
            $"singleClaim={singleClaimBytes:F2} B, budget={budget:F2} B/claim");

        bytesPerAddedClaim.Should().BeLessThanOrEqualTo(budget,
            "restoring an identity needs one owned Claim and property dictionary per snapshot claim, " +
            "without first creating another Claim that ClaimsIdentity must clone");
    }

    private static long MeasureRestoreAllocations(NodeClaimsIdentitySnapshot snapshot, int iterations)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
            Volatile.Write(ref _allocationSink, RestoreIdentity(snapshot));
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Volatile.Write(ref _allocationSink, null);
        return allocated;
    }

    private static long MeasureSingleClaimAllocations(NodeClaimSnapshot snapshot, int iterations)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
        {
            var claim = new Claim(snapshot.Type, snapshot.Value, snapshot.ValueType,
                snapshot.Issuer, snapshot.OriginalIssuer);
            foreach (var property in snapshot.Properties)
                claim.Properties[property.Key] = property.Value;
            Volatile.Write(ref _allocationSink, claim);
        }

        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Volatile.Write(ref _allocationSink, null);
        return allocated;
    }

    private static NodeClaimsIdentitySnapshot CreateAllocationSnapshot(int claimCount, bool withProperties)
        => new()
        {
            AuthenticationType = "jwt",
            NameClaimType = "player-name",
            RoleClaimType = "game-role",
            Claims = Enumerable.Range(0, claimCount).Select(_ => NewClaim("permission", "room.write", withProperties)).ToArray(),
        };

    private static NodeClaimsIdentitySnapshot CreateIdentitySnapshot()
    {
        var score = NewClaim("score", "9001", withProperties: false);
        score.ValueType = ClaimValueTypes.Integer64;
        return new NodeClaimsIdentitySnapshot
        {
            AuthenticationType = "jwt",
            NameClaimType = "player-name",
            RoleClaimType = "game-role",
            Claims = new[]
            {
                NewClaim("player-name", "Player Seven", withProperties: false),
                NewClaim("game-role", "moderator", withProperties: false),
                NewClaim("tenant", "alpha", withProperties: true),
                NewClaim("tenant", "alpha", withProperties: true),
                score,
            },
        };
    }

    private static NodeClaimSnapshot NewClaim(string type, string value, bool withProperties)
    {
        var claim = new NodeClaimSnapshot
        {
            Type = type,
            Value = value,
            ValueType = ClaimValueTypes.String,
            Issuer = "gateway-issuer",
            OriginalIssuer = "authentication-issuer",
        };
        if (withProperties)
        {
            claim.Properties["source"] = "gateway";
            claim.Properties["scope"] = "game";
        }

        return claim;
    }
}
