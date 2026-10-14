using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Messaging;
using PulseRPC.Routing;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Contexts;
using PulseRPC.Server.Routing;
using PulseRPC.Server.Security;
using PulseRPC.Server.Services.Management;
using PulseRPC.Server.Transport;
using Xunit;
using Xunit.Abstractions;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class NodeWireProtocolTests
{
    private readonly ITestOutputHelper _output;

    public NodeWireProtocolTests(ITestOutputHelper output) => _output = output;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TransportBackedNodeLink_V2_AllocatesAtMostFourPayloadCopies(bool ask)
    {
        const int iterations = 128;
        var transport = new CapturingVersionedTransport(NodeWireProtocol.SupportedCapabilities);
        var link = new TransportBackedNodeLink(transport);
        var small = new byte[1024];
        var large = new byte[16 * 1024];
        using var scope = PulseContext.SetContext(PulseContextData.CreateServiceContext("allocation", "node-a"));
        // Warm both sizes before measuring: MemoryPack's reusable scratch storage
        // and formatter initialization must not be charged to either payload.
        for (var index = 0; index < 64; index++)
        {
            InvokeVersionedActorSynchronously(link, ask, small);
            InvokeVersionedActorSynchronously(link, ask, large);
        }

        var smallBytes = MeasureVersionedActorAllocations(link, ask, small, iterations);
        var largeBytes = MeasureVersionedActorAllocations(link, ask, large, iterations);
        var copies = (double)(largeBytes - smallBytes) / (iterations * (large.Length - small.Length));
        _output.WriteLine($"{(ask ? "Ask" : "Send")}: small={smallBytes / iterations} B/call, large={largeBytes / iterations} B/call, copies={copies:F6}");

        copies.Should().BeLessThanOrEqualTo(4.5,
            "V2 needs the body snapshot, owned envelope, encoded argument and frame, but not another envelope clone; " +
            $"small={smallBytes / iterations} B/call, large={largeBytes / iterations} B/call");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportBackedNodeLink_V2_PreservesWireEncodingAndFrameOwnership(bool ask)
    {
        var transport = new CapturingVersionedTransport(NodeWireProtocol.SupportedCapabilities);
        var link = new TransportBackedNodeLink(transport);
        var input = new byte[] { 99, 1, 2, 3, 88 };
        var messageId = Guid.NewGuid();
        using var scope = PulseContext.SetContext(PulseContextData.CreateUserContext(
            "user-owned", "client-owned", new HashSet<string> { "room.write" }, new HashSet<string> { "player" }));
        if (ask)
            await link.AskActorAsync("node-b", "RoomHub", "room-1", 0x4321, input.AsMemory(1, 3),
                sourceNodeId: "gateway-a", replyTo: "conn-9", leaseId: "lease-owned");
        else
            await link.SendActorAsync("node-b", "RoomHub", "room-1", 0x4321, input.AsMemory(1, 3),
                sourceNodeId: "gateway-a", replyTo: "conn-9", messageId: messageId, leaseId: "lease-owned");

        var firstFrame = transport.LastFrame;
        var firstBytes = firstFrame.ToArray();
        EnvelopeRelay.TryReadHeader(firstFrame, out var header, out var methodBody).Should().BeTrue();
        header.Type.Should().Be(MessageType.Request);
        header.Hub.Should().Be(NodeWireProtocol.ClusterInternalHubName);
        header.MethodId.Should().Be(ask ? NodeWireProtocol.AskActorV2ProtocolId : NodeWireProtocol.SendActorV2ProtocolId);
        header.Flags.Should().HaveFlag(MessageFlags.RequireResponse);
        var encodedEnvelope = NodeWireProtocol.ParseByteArrayResult(methodBody.Span);
        var invocation = NodeWireProtocol.ParseActorInvocation(encodedEnvelope);
        invocation.Hub.Should().Be("RoomHub");
        invocation.Key.Should().Be("room-1");
        invocation.ProtocolId.Should().Be(0x4321);
        invocation.Body.Should().Equal(1, 2, 3);
        invocation.SourceNodeId.Should().Be("gateway-a");
        invocation.ReplyTo.Should().Be("conn-9");
        invocation.LeaseId.Should().Be("lease-owned");
        invocation.MessageId.Should().NotBe(Guid.Empty);
        if (!ask) invocation.MessageId.Should().Be(messageId);
        invocation.Caller!.UserId.Should().Be("user-owned");
        invocation.Caller.Permissions.Should().Equal("room.write");
        invocation.Caller.Roles.Should().Equal("player");
        methodBody.ToArray().Should().Equal(NodeWireProtocol.SerializeByteArrayArgument(encodedEnvelope),
            "the optimized owned-array path must produce exactly the existing Span helper's wire bytes");

        Array.Fill(input, (byte)0xFF);
        InvokeVersionedActorSynchronously(link, ask, new byte[16 * 1024]);
        firstFrame.ToArray().Should().Equal(firstBytes,
            "the transport may retain its owned frame after caller mutation and later requests");
        transport.AskCount.Should().Be(2);
        transport.SendCount.Should().Be(0);
    }

    [Fact]
    public async Task TransportBackedNodeLink_V2_SendWaitsForExecutionAcknowledgement()
    {
        var acknowledgement = new TaskCompletionSource<ReadOnlyMemory<byte>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new CapturingVersionedTransport(NodeWireProtocol.SupportedCapabilities)
        {
            ResponseTask = acknowledgement.Task,
        };
        var link = new TransportBackedNodeLink(transport);
        var pending = link.SendActorAsync("node-b", "RoomHub", "room-1", 0x4321, new byte[] { 1, 2, 3 },
            messageId: Guid.NewGuid(), leaseId: "lease-ack");

        pending.IsCompleted.Should().BeFalse("writing the owned request frame is not the execution ACK");
        transport.AskCount.Should().Be(1);
        transport.SendCount.Should().Be(0);
        acknowledgement.SetResult(ReadOnlyMemory<byte>.Empty);
        await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(3));
    }

    [Theory]
    [InlineData("valid")]
    [InlineData("replaced")]
    [InlineData("expired")]
    public async Task ActorAsk_SessionWaitMustNotBypassLeaseFencingOrReplay(string leaseChange)
    {
        var harness = CreateHarness();
        var store = new InMemoryActorLeaseStore();
        var directory = new LeaseActorDirectory(
            Options.Create(new LeaseActorDirectoryOptions { LeaseDuration = TimeSpan.FromMinutes(1) }), store);
        var original = await directory.ActivateAsync("RoomHub", "room-1", "node-local");
        harness.ActorDirectory.ActivateAsync("RoomHub", "room-1", "node-local", Arg.Any<CancellationToken>())
            .Returns(call => directory.ActivateAsync("RoomHub", "room-1", "node-local", call.Arg<CancellationToken>()));
        harness.ActorDirectory.ResolveAsync("RoomHub", "room-1", Arg.Any<CancellationToken>())
            .Returns(call => directory.ResolveAsync("RoomHub", "room-1", call.Arg<CancellationToken>()));
        var session = new TaskCompletionSource<NodeTransportSession>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transport = new CapturingVersionedTransport(NodeWireProtocol.SupportedCapabilities)
        {
            SessionTask = session.Task,
            AskHandler = async (frame, _) =>
            {
                EnvelopeRelay.TryReadHeader(frame, out var header, out var body).Should().BeTrue();
                header.MethodId.Should().Be(NodeWireProtocol.AskActorV2ProtocolId);
                var envelope = NodeWireProtocol.ParseByteArrayResult(body.Span);
                using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);
                return NodeWireProtocol.SerializeByteArrayArgument(await harness.Hub.AskActorV2Async(envelope));
            }
        };
        var local = new LocalPulseRouter(harness.ChannelManager, Substitute.For<IGroupManager>(),
            Substitute.For<IUserConnectionMapping>(), Substitute.For<IServiceProvider>(), NullLogger<LocalPulseRouter>.Instance);
        var backplane = Substitute.For<IPulseBackplane>();
        backplane.Subscribe(Arg.Any<BackplaneMessageHandler>()).Returns(Substitute.For<IDisposable>());
        using var router = new ClusterPulseRouter(local, new NodeConsistentHashRing(new[] { "node-peer", "node-local" }),
            harness.ActorDirectory, new TransportBackedNodeLink(transport), backplane,
            Options.Create(new ClusterTopologyOptions { LocalNodeId = "node-peer", CallTimeout = TimeSpan.FromSeconds(3) }),
            NullLogger<ClusterPulseRouter>.Instance);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var pending = router.AskAsync(PulseAddress.Actor("RoomHub", "room-1", "node-local"),
            0x2222, ReadOnlyMemory<byte>.Empty, deadline.Token).AsTask();
        transport.SessionCount.Should().Be(1);
        transport.AskCount.Should().Be(0);
        pending.IsCompleted.Should().BeFalse();

        if (leaseChange == "replaced")
        {
            await directory.ReleaseAsync("RoomHub", "room-1", original.NodeId, original.LeaseId);
            var replacement = await directory.ActivateAsync("RoomHub", "room-1", "node-local");
            replacement.LeaseId.Should().NotBe(original.LeaseId);
        }
        else if (leaseChange == "expired")
        {
            // Shorten only after the session gate is reached; wait for the real store's
            // expiry observation, not an assumed sleep duration or a mocked rejection.
            (await store.RenewAsync("RoomHub", "room-1", original.NodeId, original.LeaseId,
                TimeSpan.FromMilliseconds(1))).Should().BeTrue();
            while (await directory.ResolveAsync("RoomHub", "room-1") is not null)
                await Task.Delay(1, deadline.Token);
        }

        session.SetResult(new NodeTransportSession("node-local", NodeWireProtocol.CurrentWireVersion,
            NodeWireProtocol.SupportedCapabilities));
        if (leaseChange == "valid")
            (await pending).IsEmpty.Should().BeTrue();
        else
        {
            var action = async () => await pending;
            await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease fencing rejected*");
        }

        transport.AskCount.Should().Be(1);
        transport.SendCount.Should().Be(0);
        await harness.ActorDirectory.Received(1).ActivateAsync("RoomHub", "room-1", "node-local", Arg.Any<CancellationToken>());
        await harness.RoutingTable.Received(leaseChange == "valid" ? 1 : 0).RouteByProtocolIdAsync(
            Arg.Any<IServiceProvider>(), "RoomHub", 0x2222, "room-1", Arg.Any<ReadOnlyMemory<byte>>(), Arg.Any<CancellationToken>());
        EnvelopeRelay.TryReadHeader(transport.LastFrame, out _, out var sentBody).Should().BeTrue();
        NodeWireProtocol.ParseActorInvocation(NodeWireProtocol.ParseByteArrayResult(sentBody.Span))
            .LeaseId.Should().Be(original.LeaseId, "the request retains its pre-session placement snapshot");
    }

    private static long MeasureVersionedActorAllocations(TransportBackedNodeLink link, bool ask, byte[] body, int iterations)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var index = 0; index < iterations; index++)
            InvokeVersionedActorSynchronously(link, ask, body);
        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private static void InvokeVersionedActorSynchronously(TransportBackedNodeLink link, bool ask, ReadOnlyMemory<byte> body)
    {
        if (ask)
        {
            var pending = link.AskActorAsync("node-b", "RoomHub", "room-1", 0x4321, body,
                sourceNodeId: "gateway-a", replyTo: "conn-9", leaseId: "lease-allocation");
            if (!pending.IsCompletedSuccessfully) throw new InvalidOperationException("Allocation probe must remain synchronous.");
            pending.GetAwaiter().GetResult();
        }
        else
        {
            var pending = link.SendActorAsync("node-b", "RoomHub", "room-1", 0x4321, body,
                sourceNodeId: "gateway-a", replyTo: "conn-9", messageId: Guid.NewGuid(), leaseId: "lease-allocation");
            if (!pending.IsCompletedSuccessfully) throw new InvalidOperationException("Allocation probe must remain synchronous.");
            pending.GetAwaiter().GetResult();
        }
    }

    [Fact]
    public void ActorEnvelope_RoundTripsDuplicateClaimsAndClaimMetadata()
    {
        var envelope = CreateEnvelope("lease-1", CreateCaller());

        var payload = NodeWireProtocol.SerializeActorInvocation(envelope);
        var restored = NodeWireProtocol.ParseActorInvocation(payload);

        restored.WireVersion.Should().Be(NodeWireProtocol.CurrentWireVersion);
        restored.LeaseId.Should().Be("lease-1");
        restored.Caller.Should().NotBeNull();
        restored.Caller!.Identities.Should().ContainSingle();
        restored.Caller.Identities[0].AuthenticationType.Should().Be("jwt");
        restored.Caller.Identities[0].NameClaimType.Should().Be("custom-name");
        restored.Caller.Identities[0].RoleClaimType.Should().Be("custom-role");
        restored.Caller.Identities[0].Claims.Count(c => c.Type == "tenant").Should().Be(2);
        var firstTenant = restored.Caller.Identities[0].Claims.First(c => c.Value == "alpha");
        firstTenant.ValueType.Should().Be(ClaimValueTypes.String);
        firstTenant.Issuer.Should().Be("issuer-a");
        firstTenant.OriginalIssuer.Should().Be("issuer-original");
        firstTenant.Properties.Should().Contain("source", "jwt-header");
    }

    [Fact]
    public async Task TransportBackedNodeLink_V2_PreservesCallerPrincipalAndLease()
    {
        var transport = new CapturingVersionedTransport(NodeWireProtocol.SupportedCapabilities);
        var link = new TransportBackedNodeLink(transport);
        var identity = new ClaimsIdentity(
            new[]
            {
                NewClaim("tenant", "alpha", "issuer-a", "issuer-original", "source", "jwt-header"),
                NewClaim("tenant", "beta", "issuer-a", "issuer-original", "source", "jwt-body"),
                new Claim("custom-role", "admin"),
            },
            "jwt",
            "custom-name",
            "custom-role");
        var authentication = new AuthenticationContext("client-1");
        authentication.SetClientAuthentication(
            "user-7",
            "Player Seven",
            token: "bearer-must-not-cross-node",
            principal: new ClaimsPrincipal(identity));
        using var contextScope = PulseContext.SetContext(
            PulseContextData.FromAuthenticationContext(authentication) with
            {
                CallerId = "user-7",
                UserId = "user-7",
                Permissions = new HashSet<string> { "room.write" },
                Roles = new HashSet<string> { "admin" },
                ExpiresAt = DateTime.UtcNow.AddMinutes(5),
            });

        await link.SendActorAsync(
            "node-b",
            "RoomHub",
            "room-1",
            0x4321,
            new byte[] { 1, 2, 3 },
            sourceNodeId: "gateway-a",
            replyTo: "conn-9",
            messageId: Guid.NewGuid(),
            leaseId: "lease-42");

        EnvelopeRelay.TryReadHeader(transport.LastFrame, out var header, out var methodBody).Should().BeTrue();
        header.Hub.Should().Be(NodeWireProtocol.ClusterInternalHubName);
        header.MethodId.Should().Be(NodeWireProtocol.SendActorV2ProtocolId);
        header.Type.Should().Be(MessageType.Request);
        header.Flags.Should().HaveFlag(MessageFlags.RequireResponse);
        transport.AskCount.Should().Be(1, "V2 Send must wait for the execution ACK");
        transport.SendCount.Should().Be(0);
        var innerPayload = NodeWireProtocol.ParseByteArrayResult(methodBody.Span);
        var envelope = NodeWireProtocol.ParseActorInvocation(innerPayload);

        envelope.LeaseId.Should().Be("lease-42");
        envelope.Caller!.UserId.Should().Be("user-7");
        envelope.Caller.Permissions.Should().Contain("room.write");
        envelope.Caller.Roles.Should().Contain("admin");
        envelope.Caller.Identities[0].Claims.Count(c => c.Type == "tenant").Should().Be(2);
        typeof(NodeCallerContextSnapshot).GetProperty("Token").Should().BeNull(
            "bearer credentials must never be part of the caller wire snapshot");
    }

    [Fact]
    public async Task TransportBackedNodeLink_ExternalCallerWithoutClaimsCapability_FailsClosed()
    {
        var capabilities = NodeWireProtocol.SupportedCapabilities & ~NodeTransportCapabilities.ClaimsPrincipal;
        var transport = new CapturingVersionedTransport(capabilities);
        var link = new TransportBackedNodeLink(transport);
        using var contextScope = PulseContext.SetContext(
            PulseContextData.CreateUserContext("user-1", connectionId: "client-1"));

        var act = async () => await link.SendActorAsync(
            "node-b", "RoomHub", "room-1", 0x1001, Array.Empty<byte>(), leaseId: "lease-1");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*ClaimsPrincipal*拒绝*");
        transport.LastFrame.IsEmpty.Should().BeTrue();
    }

    [Fact]
    public async Task NegotiateAsync_RecordsVersionAndCapabilitiesOnAuthenticatedConnection()
    {
        var harness = CreateHarness();
        var authentication = CreateNodeAuthentication();
        var channel = Substitute.For<IServerChannel>();
        channel.AuthenticationContext.Returns(authentication);
        harness.ChannelManager.GetChannel("peer-conn-1").Returns(channel);

        using var nodeScope = EnterNodeScope(authentication, negotiated: false);
        var responsePayload = await harness.Hub.NegotiateAsync(
            NodeWireProtocol.SerializeNegotiationRequest(
                "node-peer",
                NodeWireProtocol.SupportedCapabilities));
        var response = NodeWireProtocol.ParseNegotiationResponse(responsePayload);

        response.Accepted.Should().BeTrue();
        response.NodeId.Should().Be("node-local");
        response.SelectedWireVersion.Should().Be(NodeWireProtocol.CurrentWireVersion);
        response.Capabilities.Should().Be(NodeWireProtocol.SupportedCapabilities);
        response.Credential.Should().Equal(1, 2, 3, 4);
        authentication.Properties[NodeWireProtocol.NegotiatedWireVersionPropertyName]
            .Should().Be(NodeWireProtocol.CurrentWireVersion);
        authentication.Properties[NodeWireProtocol.NegotiatedCapabilitiesPropertyName]
            .Should().Be(NodeWireProtocol.SupportedCapabilities);
    }

    [Fact]
    public async Task SendActorV2_HubProtocolMismatch_IsRejectedBeforeLeaseAndExecution()
    {
        var harness = CreateHarness(protocolIsValid: false);
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);

        var act = async () => await harness.Hub.SendActorV2Async(
            NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("lease-1", caller: null)));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not belong*");
        await harness.ActorDirectory.DidNotReceiveWithAnyArgs()
            .ResolveAsync(default!, default!, default);
        harness.LeaseHeartbeat.DidNotReceiveWithAnyArgs()
            .Track(default!, default!, default);
        await harness.RoutingTable.DidNotReceiveWithAnyArgs()
            .RouteByProtocolIdAsync(default!, default!, default, default!, default, default);
    }

    [Fact]
    public async Task SendActorV2_LeaseMismatch_IsRejectedBeforeExecution()
    {
        var harness = CreateHarness(placementLeaseId: "new-lease");
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);

        var act = async () => await harness.Hub.SendActorV2Async(
            NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("stale-lease", caller: null)));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*lease fencing rejected*");
        await harness.RoutingTable.DidNotReceiveWithAnyArgs()
            .RouteByProtocolIdAsync(default!, default!, default, default!, default, default);
        harness.LeaseHeartbeat.DidNotReceiveWithAnyArgs()
            .Track(default!, default!, default);
    }

    [Theory]
    [InlineData("missing", false)]
    [InlineData("missing", true)]
    [InlineData("migrating", false)]
    [InlineData("migrating", true)]
    [InlineData("expired", false)]
    [InlineData("expired", true)]
    [InlineData("owner", false)]
    [InlineData("owner", true)]
    [InlineData("generation", false)]
    [InlineData("generation", true)]
    public async Task ActorV2_InvalidPlacementMustRejectBeforeBusinessWithoutLeaseMutation(string reason, bool ask)
    {
        var harness = CreateHarness();
        ActorPlacement? placement = reason == "missing" ? null : new ActorPlacement(
            reason == "owner" ? "node-other" : "node-local",
            reason == "generation" ? "lease-new" : "lease-1",
            DateTime.UtcNow.AddMinutes(reason == "expired" ? -1 : 1).Ticks,
            isMigrating: reason == "migrating");
        harness.ActorDirectory.ResolveAsync("RoomHub", "room-1", Arg.Any<CancellationToken>()).Returns(placement);
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);
        var envelope = NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("lease-1", caller: null));

        Func<Task> action = async () =>
        {
            if (ask) await harness.Hub.AskActorV2Async(envelope);
            else await harness.Hub.SendActorV2Async(envelope);
        };
        await action.Should().ThrowAsync<InvalidOperationException>().WithMessage("*lease fencing rejected*");

        await harness.RoutingTable.DidNotReceiveWithAnyArgs()
            .RouteByProtocolIdAsync(default!, default!, default, default!, default, default);
        harness.LeaseHeartbeat.DidNotReceiveWithAnyArgs().Track(default!, default!, default);
        await harness.ActorDirectory.DidNotReceiveWithAnyArgs().ActivateAsync(default!, default!, default!, default);
        await harness.ActorDirectory.DidNotReceiveWithAnyArgs().ReleaseAsync(default!, default!, default!, default!, default);
        await harness.ActorDirectory.DidNotReceiveWithAnyArgs().RenewAsync(default!, default!, default!, default!, default);
    }

    [Fact]
    public async Task SendActorV2_ActivationFailure_ReleasesLeaseWithoutStartingHeartbeat()
    {
        var harness = CreateHarness();
        harness.RoutingTable.RouteByProtocolIdAsync(
                Arg.Any<IServiceProvider>(),
                "RoomHub",
                0x2222,
                "room-1",
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                ServiceActivationScope.MarkFailed();
                throw new InvalidOperationException("start failed");
            });
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);

        var action = async () => await harness.Hub.SendActorV2Async(
            NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("lease-1", caller: null)));

        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("start failed");
        await harness.ActorDirectory.Received(1).ReleaseAsync(
            "RoomHub",
            "room-1",
            "node-local",
            "lease-1",
            Arg.Any<CancellationToken>());
        harness.LeaseHeartbeat.DidNotReceive().Track(
            Arg.Any<string>(),
            Arg.Any<string>(),
            Arg.Any<ActorPlacement>());
    }

    [Fact]
    public async Task SendActorV2_CallerOverConfiguredIdentityLimit_IsRejectedBeforeLease()
    {
        var harness = CreateHarness();
        var caller = CreateCaller();
        caller.Identities = Enumerable.Range(0, 9)
            .Select(_ => new NodeClaimsIdentitySnapshot
            {
                AuthenticationType = "jwt",
                NameClaimType = ClaimTypes.Name,
                RoleClaimType = ClaimTypes.Role,
            })
            .ToArray();
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);

        var act = async () => await harness.Hub.SendActorV2Async(
            NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("lease-1", caller)));

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*identity count exceeds*");
        await harness.ActorDirectory.DidNotReceiveWithAnyArgs()
            .ResolveAsync(default!, default!, default);
        harness.LeaseHeartbeat.DidNotReceiveWithAnyArgs()
            .Track(default!, default!, default);
    }

    [Fact]
    public async Task SendActorV2_RestoresExternalPrincipalWithoutNodeOrBearerCredentials()
    {
        var harness = CreateHarness();
        PulseContextData? captured = null;
        harness.RoutingTable.RouteByProtocolIdAsync(
                Arg.Any<IServiceProvider>(),
                "RoomHub",
                0x2222,
                "room-1",
                Arg.Any<ReadOnlyMemory<byte>>(),
                Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                captured = PulseContext.Current as PulseContextData;
                return new ValueTask<object?>((object?)null);
            });
        using var nodeScope = EnterNodeScope(CreateNodeAuthentication(), negotiated: true);

        await harness.Hub.SendActorV2Async(
            NodeWireProtocol.SerializeActorInvocation(CreateEnvelope("lease-1", CreateCaller())));

        captured.Should().NotBeNull();
        captured!.SourceType.Should().Be(CallSourceType.ExternalUser);
        captured.UserId.Should().Be("user-7");
        captured.CallerId.Should().Be("user-7");
        captured.Token.Should().BeNull();
        captured.Permissions.Should().Contain("room.write");
        captured.Roles.Should().Contain("admin");
        captured.User.Should().NotBeNull();
        captured.User!.Claims.Count(c => c.Type == "tenant").Should().Be(2);
        captured.User.IsInRole("admin").Should().BeTrue();
        captured.User.Claims.First(c => c.Value == "alpha").Properties
            .Should().Contain("source", "jwt-header");
        captured.AuthenticationContext!.Token.Should().BeNull();
        harness.LeaseHeartbeat.Received(1).Track(
            "RoomHub",
            "room-1",
            Arg.Is<ActorPlacement>(p => p.NodeId == "node-local" && p.LeaseId == "lease-1"));
    }

    [Fact]
    public void Authenticate_IsTheOnlyClientFacingClusterInternalMethod()
    {
        var methods = typeof(IClusterInternalHub).GetMethods();

        methods.Single(m => m.Name == nameof(IClusterInternalHub.AuthenticateAsync))
            .GetCustomAttribute<ClientFacingAttribute>()
            .Should().NotBeNull();
        methods.Where(m => m.Name != nameof(IClusterInternalHub.AuthenticateAsync))
            .Should().OnlyContain(m => m.GetCustomAttribute<ClientFacingAttribute>() == null);
    }

    private static TestHarness CreateHarness(
        bool protocolIsValid = true,
        string placementLeaseId = "lease-1")
    {
        var authenticator = Substitute.For<INodeAuthenticator>();
        authenticator.CreateCredentialAsync("node-local", Arg.Any<CancellationToken>())
            .Returns(new ReadOnlyMemory<byte>(new byte[] { 1, 2, 3, 4 }));
        var channelManager = Substitute.For<IServerChannelManager>();
        var nodeLink = Substitute.For<INodeLink>();
        var serviceProvider = Substitute.For<IServiceProvider>();
        var routingTable = Substitute.For<IServiceRoutingTable>();
        routingTable.IsProtocolIdValid("RoomHub", 0x2222).Returns(protocolIsValid);
        var actorDirectory = Substitute.For<IActorDirectory>();
        var leaseHeartbeat = Substitute.For<IActorLeaseHeartbeat>();
        actorDirectory.ResolveAsync("RoomHub", "room-1", Arg.Any<CancellationToken>())
            .Returns(new ActorPlacement(
                "node-local",
                placementLeaseId,
                DateTime.UtcNow.AddMinutes(1).Ticks));
        var hub = new ClusterInternalHub(
            authenticator,
            channelManager,
            nodeLink,
            serviceProvider,
            NullLogger<ClusterInternalHub>.Instance,
            routingTable,
            actorDirectory: actorDirectory,
            topologyOptions: Options.Create(new ClusterTopologyOptions { LocalNodeId = "node-local" }),
            wireOptions: Options.Create(new ClusterNodeWireOptions()),
            leaseHeartbeat: leaseHeartbeat);
        return new TestHarness(hub, channelManager, routingTable, actorDirectory, leaseHeartbeat);
    }

    private static AuthenticationContext CreateNodeAuthentication()
    {
        var authentication = new AuthenticationContext("peer-conn-1");
        authentication.SetServiceAuthentication(
            "node-peer",
            "node-peer",
            token: NodeConnectionGate.NodeConnectionScope,
            scopes: new[] { NodeConnectionGate.NodeConnectionScope });
        return authentication;
    }

    private static IDisposable EnterNodeScope(
        AuthenticationContext authentication,
        bool negotiated)
    {
        if (negotiated)
        {
            authentication.Properties[NodeWireProtocol.NegotiatedNodeIdPropertyName] = "node-peer";
            authentication.Properties[NodeWireProtocol.NegotiatedWireVersionPropertyName] = NodeWireProtocol.CurrentWireVersion;
            authentication.Properties[NodeWireProtocol.NegotiatedCapabilitiesPropertyName] = NodeWireProtocol.SupportedCapabilities;
        }

        return PulseContext.SetContext(PulseContextData.FromAuthenticationContext(authentication) with
        {
            ConnectionId = "peer-conn-1",
        });
    }

    private static NodeActorInvocationEnvelope CreateEnvelope(
        string leaseId,
        NodeCallerContextSnapshot? caller)
        => new()
        {
            WireVersion = NodeWireProtocol.CurrentWireVersion,
            Hub = "RoomHub",
            Key = "room-1",
            ProtocolId = 0x2222,
            Body = new byte[] { 1, 2, 3 },
            MessageId = Guid.NewGuid(),
            LeaseId = leaseId,
            Caller = caller,
        };

    private static NodeCallerContextSnapshot CreateCaller()
        => new()
        {
            UserId = "user-7",
            CallerId = "user-7",
            Permissions = new[] { "room.write" },
            Roles = new[] { "admin" },
            ExpiresAtUtcTicks = DateTime.UtcNow.AddMinutes(5).Ticks,
            Identities = new[]
            {
                new NodeClaimsIdentitySnapshot
                {
                    AuthenticationType = "jwt",
                    NameClaimType = "custom-name",
                    RoleClaimType = "custom-role",
                    Claims = new[]
                    {
                        new NodeClaimSnapshot
                        {
                            Type = "custom-name",
                            Value = "Player Seven",
                            ValueType = ClaimValueTypes.String,
                            Issuer = "issuer-a",
                            OriginalIssuer = "issuer-original",
                        },
                        new NodeClaimSnapshot
                        {
                            Type = "custom-role",
                            Value = "admin",
                            ValueType = ClaimValueTypes.String,
                            Issuer = "issuer-a",
                            OriginalIssuer = "issuer-original",
                        },
                        new NodeClaimSnapshot
                        {
                            Type = "tenant",
                            Value = "alpha",
                            ValueType = ClaimValueTypes.String,
                            Issuer = "issuer-a",
                            OriginalIssuer = "issuer-original",
                            Properties = new() { ["source"] = "jwt-header" },
                        },
                        new NodeClaimSnapshot
                        {
                            Type = "tenant",
                            Value = "beta",
                            ValueType = ClaimValueTypes.String,
                            Issuer = "issuer-a",
                            OriginalIssuer = "issuer-original",
                            Properties = new() { ["source"] = "jwt-body" },
                        },
                    },
                },
            },
        };

    private static Claim NewClaim(
        string type,
        string value,
        string issuer,
        string originalIssuer,
        string propertyName,
        string propertyValue)
    {
        var claim = new Claim(type, value, ClaimValueTypes.String, issuer, originalIssuer);
        claim.Properties[propertyName] = propertyValue;
        return claim;
    }

    private sealed record TestHarness(
        ClusterInternalHub Hub,
        IServerChannelManager ChannelManager,
        IServiceRoutingTable RoutingTable,
        IActorDirectory ActorDirectory,
        IActorLeaseHeartbeat LeaseHeartbeat);

    private sealed class CapturingVersionedTransport : IVersionedNodeTransport
    {
        private readonly NodeTransportCapabilities _capabilities;

        public CapturingVersionedTransport(NodeTransportCapabilities capabilities)
        {
            _capabilities = capabilities;
        }

        public ReadOnlyMemory<byte> LastFrame { get; private set; }
        public int SendCount { get; private set; }
        public int AskCount { get; private set; }
        public int SessionCount { get; private set; }
        public Task<NodeTransportSession>? SessionTask { get; init; }
        public Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>>? AskHandler { get; init; }
        public Task<ReadOnlyMemory<byte>>? ResponseTask { get; init; }

        public ValueTask<NodeTransportSession> GetSessionAsync(
            string targetNodeId,
            CancellationToken cancellationToken = default)
        {
            SessionCount++;
            return SessionTask is not null
                ? new ValueTask<NodeTransportSession>(SessionTask.WaitAsync(cancellationToken))
                : new ValueTask<NodeTransportSession>(new NodeTransportSession(
                targetNodeId,
                NodeWireProtocol.CurrentWireVersion,
                _capabilities));
        }

        public ValueTask SendFrameAsync(
            string targetNodeId,
            ReadOnlyMemory<byte> framedPacket,
            CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            SendCount++;
            return default;
        }

        public ValueTask<ReadOnlyMemory<byte>> AskFrameAsync(
            string targetNodeId,
            ReadOnlyMemory<byte> framedPacket,
            CancellationToken cancellationToken = default)
        {
            LastFrame = framedPacket;
            AskCount++;
            if (AskHandler is not null) return AskHandler(framedPacket, cancellationToken);
            return ResponseTask is null
                ? new ValueTask<ReadOnlyMemory<byte>>(ReadOnlyMemory<byte>.Empty)
                : new ValueTask<ReadOnlyMemory<byte>>(ResponseTask);
        }
    }
}
