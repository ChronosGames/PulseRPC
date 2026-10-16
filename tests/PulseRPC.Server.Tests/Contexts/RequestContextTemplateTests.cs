using System.Security.Claims;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Security;
using PulseRPC.Server.Transport;
using Xunit;

namespace PulseRPC.Server.Tests.Contexts;

public sealed class RequestContextTemplateTests
{
    [Fact]
    public void Template_MustBeReusedUntilTheAuthenticationChanges()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = (ServerTransportChannel)manager.AddChannel(new MockServerTransport("template-reuse"));

        var anonymous = channel.GetRequestContextTemplate();
        anonymous.UserId.Should().BeNull();
        anonymous.SourceType.Should().Be(CallSourceType.ExternalUser);
        channel.GetRequestContextTemplate().Should().BeSameAs(anonymous);

        var authentication = new AuthenticationContext(channel.ConnectionId);
        authentication.SetClientAuthentication("user-1", "Player One", principal: CreatePrincipal("user-1", "admin"));
        channel.SetAuthentication(authentication);
        var authenticated = channel.GetRequestContextTemplate();
        authenticated.Should().NotBeSameAs(anonymous);
        authenticated.UserId.Should().Be("user-1");
        authenticated.Roles.Should().Contain("admin");
        authenticated.Claims.Should().ContainKey(ClaimTypes.NameIdentifier);
        channel.GetRequestContextTemplate().Should().BeSameAs(authenticated);

        // In-place changes on the same authentication instance must invalidate the template.
        authentication.SetClientAuthentication("user-2", "Player Two", principal: CreatePrincipal("user-2", "guest"));
        var replaced = channel.GetRequestContextTemplate();
        replaced.Should().NotBeSameAs(authenticated);
        replaced.UserId.Should().Be("user-2");
        replaced.Roles.Should().Contain("guest").And.NotContain("admin");

        channel.ClearAuthentication();
        var cleared = channel.GetRequestContextTemplate();
        cleared.Should().NotBeSameAs(replaced);
        cleared.UserId.Should().BeNull();
    }

    [Fact]
    public void PerRequestContext_MustOnlyCopyTheRecordAndKeepIdentityCollectionsShared()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = (ServerTransportChannel)manager.AddChannel(new MockServerTransport("template-allocation"));
        var authentication = new AuthenticationContext(channel.ConnectionId);
        authentication.SetClientAuthentication("user-9", "Player Nine", principal: CreatePrincipal("user-9", "admin", "ops"));
        channel.SetAuthentication(authentication);
        var template = channel.GetRequestContextTemplate();

        PulseContextData? last = null;
        for (var index = 0; index < 64; index++) last = CreateRequestContext(channel);
        var before = GC.GetAllocatedBytesForCurrentThread();
        const int iterations = 1024;
        for (var index = 0; index < iterations; index++) last = CreateRequestContext(channel);
        var bytesPerRequest = (double)(GC.GetAllocatedBytesForCurrentThread() - before) / iterations;

        last!.Permissions.Should().BeSameAs(template.Permissions);
        last.Roles.Should().BeSameAs(template.Roles);
        last.Claims.Should().BeSameAs(template.Claims);
        last.User.Should().BeSameAs(template.User);
        last.RequestId.Should().NotBe(template.RequestId);
        // Measured 264 B on .NET 10 x64: exactly one PulseContextData copy, no sets, no dictionary.
        bytesPerRequest.Should().BeLessThanOrEqualTo(320,
            "a request context is one record copy; identity collections are built once per authentication");
    }

    [Fact]
    public void SessionId_MustBeStablePerContextAndDistinctAcrossRequestCopies()
    {
        using var manager = new ServerChannelManager(NullLogger<ServerChannelManager>.Instance);
        var channel = (ServerTransportChannel)manager.AddChannel(new MockServerTransport("template-session"));
        var first = CreateRequestContext(channel);
        var second = CreateRequestContext(channel);

        first.SessionId.Should().NotBeNullOrEmpty();
        first.SessionId.Should().Be(first.SessionId);
        second.SessionId.Should().NotBe(first.SessionId);
        (first with { ServiceName = "copy" }).SessionId.Should().Be(first.SessionId,
            "a copy made after the id was read keeps the same session");
        first.Properties["key"] = 1;
        second.Properties.Should().BeEmpty("request contexts never share a properties dictionary");
    }

    private static PulseContextData CreateRequestContext(ServerTransportChannel channel)
        => channel.GetRequestContextTemplate() with
        {
            RequestId = Guid.NewGuid(),
            ConnectionId = channel.ConnectionId,
            ServiceName = "Hub",
            ServiceKey = string.Empty,
            MethodName = "Method",
            CancellationToken = CancellationToken.None,
            StartTimestamp = 1,
        };

    private static ClaimsPrincipal CreatePrincipal(string userId, params string[] roles)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Name, userId) };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }
}
