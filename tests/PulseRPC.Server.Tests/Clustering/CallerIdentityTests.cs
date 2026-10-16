using System.Security.Claims;
using FluentAssertions;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Contexts;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class CallerIdentityTests
{
    [Fact]
    public void FromSnapshot_MustRestoreOnFirstAccessAndReuseTheSameObjects()
    {
        var snapshot = CreateSnapshot("user-7", "caller-7", roles: new[] { "moderator" }, permissions: new[] { "chat:write" });
        var identity = CallerIdentity.FromSnapshot(snapshot, "gateway:conn-1");
        using var context = new PulseContextData
        {
            CallerId = snapshot.CallerId,
            UserId = snapshot.UserId,
            SourceType = CallSourceType.ExternalUser,
            Identity = identity,
        };

        context.User.Should().NotBeNull();
        context.User.Should().BeSameAs(context.User, "the principal is materialized once per forwarded caller");
        context.User!.Identity!.Name.Should().Be("Player Seven");
        context.User.IsInRole("moderator").Should().BeTrue();
        context.Roles.Should().BeEquivalentTo(new[] { "moderator" });
        context.Permissions.Should().BeEquivalentTo(new[] { "chat:write" });
        context.Claims.Should().ContainKey("tenant").And.NotContainKey(ClaimTypes.Role);
        context.Claims.Should().BeSameAs(context.Claims);
        context.AuthenticationContext.Should().NotBeNull();
        context.AuthenticationContext!.IsAuthenticated.Should().BeTrue();
        context.AuthenticationContext.ConnectionId.Should().Be("gateway:conn-1");
        context.AuthenticationContext.Identity.Should().Be("user-7");
        context.AuthenticationContext.Name.Should().Be("Player Seven");
        context.AuthenticationContext.Principal.Should().BeSameAs(context.User);
        context.AuthenticationContext.Should().BeSameAs(context.AuthenticationContext);
        identity.GetForwardSnapshot(context).Should().BeSameAs(snapshot, "a forwarded caller is relayed as received");
    }

    [Fact]
    public void FromSnapshot_WithoutNameClaimMustFallBackToCallerIdAndThenUserId()
    {
        var withCaller = CallerIdentity.FromSnapshot(CreateSnapshot("user-1", "caller-1", withNameClaim: false), null);
        withCaller.AuthenticationContext!.Name.Should().Be("caller-1");
        withCaller.AuthenticationContext.ConnectionId.Should().Be("forwarded:caller-1");

        var withoutCaller = CallerIdentity.FromSnapshot(CreateSnapshot("user-2", string.Empty, withNameClaim: false), null);
        withoutCaller.AuthenticationContext!.Name.Should().Be("user-2");

        var anonymous = CallerIdentity.FromSnapshot(CreateSnapshot(userId: null, callerId: "caller-3"), null);
        anonymous.AuthenticationContext.Should().BeNull("a caller without a user id was never authenticated");
        anonymous.User.Should().NotBeNull();
    }

    [Fact]
    public void FromSnapshot_ContextCreationMustNotMaterializeTheIdentity()
    {
        var snapshot = CreateSnapshot("user-5", "caller-5", roles: new[] { "a", "b", "c" }, permissions: new[] { "p1", "p2" });
        for (var index = 0; index < 64; index++) GC.KeepAlive(CreateRestoredContext(snapshot));

        var before = GC.GetAllocatedBytesForCurrentThread();
        const int iterations = 512;
        PulseContextData? last = null;
        for (var index = 0; index < iterations; index++) last = CreateRestoredContext(snapshot);
        var bytesPerContext = (double)(GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        var accessBefore = GC.GetAllocatedBytesForCurrentThread();
        GC.KeepAlive(last!.User);
        var accessBytes = GC.GetAllocatedBytesForCurrentThread() - accessBefore;

        // Measured 440 B on .NET 10 x64: the record (264 B) plus CallerIdentity and its gate.
        bytesPerContext.Should().BeLessThanOrEqualTo(512,
            "a restored context is the record plus the identity holder; claims, sets and the principal wait for first use");
        accessBytes.Should().BeGreaterThan(0, "the principal is only built when a Hub actually asks for it");
    }

    [Fact]
    public void Local_MustCaptureOnceAndRecaptureWhenTheContextIdentityIsOverridden()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "user-4"), new Claim(ClaimTypes.Role, "admin") }, "test"));
        var identity = CallerIdentity.Local();
        using var template = new PulseContextData
        {
            SourceType = CallSourceType.ExternalUser,
            CallerId = "user-4",
            UserId = "user-4",
            User = principal,
            Roles = new HashSet<string> { "admin" },
            Identity = identity,
        };
        using var first = template with { RequestId = Guid.NewGuid() };
        using var second = template with { RequestId = Guid.NewGuid() };

        var captured = identity.GetForwardSnapshot(first);
        captured.UserId.Should().Be("user-4");
        captured.Roles.Should().BeEquivalentTo(new[] { "admin" });
        identity.GetForwardSnapshot(second).Should().BeSameAs(captured, "requests from the same authenticated connection share one snapshot");

        var other = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "user-x") }, "test"));
        using var overridden = template with { User = other, UserId = "user-x" };
        var recaptured = identity.GetForwardSnapshot(overridden);
        recaptured.Should().NotBeSameAs(captured);
        recaptured.UserId.Should().Be("user-x");
    }

    private static PulseContextData CreateRestoredContext(NodeCallerContextSnapshot snapshot)
        => new()
        {
            RequestId = Guid.NewGuid(),
            ServiceName = "Hub",
            SourceType = CallSourceType.ExternalUser,
            CallerId = snapshot.CallerId,
            UserId = snapshot.UserId,
            Identity = CallerIdentity.FromSnapshot(snapshot, null),
        };

    private static NodeCallerContextSnapshot CreateSnapshot(string? userId, string callerId,
        string[]? roles = null, string[]? permissions = null, bool withNameClaim = true)
    {
        var claims = new List<NodeClaimSnapshot>
        {
            new() { Type = ClaimTypes.NameIdentifier, Value = userId ?? "anonymous", ValueType = ClaimValueTypes.String, Issuer = "i", OriginalIssuer = "i" },
            new() { Type = "tenant", Value = "alpha", ValueType = ClaimValueTypes.String, Issuer = "i", OriginalIssuer = "i" },
        };
        if (withNameClaim)
            claims.Add(new NodeClaimSnapshot { Type = ClaimTypes.Name, Value = "Player Seven", ValueType = ClaimValueTypes.String, Issuer = "i", OriginalIssuer = "i" });
        foreach (var role in roles ?? Array.Empty<string>())
            claims.Add(new NodeClaimSnapshot { Type = ClaimTypes.Role, Value = role, ValueType = ClaimValueTypes.String, Issuer = "i", OriginalIssuer = "i" });
        return new NodeCallerContextSnapshot
        {
            UserId = userId,
            CallerId = callerId,
            Permissions = permissions ?? Array.Empty<string>(),
            Roles = roles ?? Array.Empty<string>(),
            Identities = new[]
            {
                new NodeClaimsIdentitySnapshot
                {
                    AuthenticationType = "jwt",
                    NameClaimType = ClaimTypes.Name,
                    RoleClaimType = ClaimTypes.Role,
                    Claims = claims.ToArray(),
                },
            },
        };
    }
}
