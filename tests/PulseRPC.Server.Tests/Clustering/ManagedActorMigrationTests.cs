using System.Collections.Concurrent;
using System.Reflection;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Abstractions.Clustering;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Processing;
using PulseRPC.Server.Services;
using PulseRPC.Server.Services.Management;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ManagedActorMigrationTests
{
    private const string Hub = "MigrationRoom";
    private const string Key = "one";

    [Fact]
    public async Task MigrateOut_ToLocalNode_Throws()
    {
        await using var cluster = await Cluster.CreateAsync();
        var action = () => cluster.Source.MigrateOutAsync(Hub, Key, "a", cluster.Actor);

        await action.Should().ThrowAsync<InvalidOperationException>();
        cluster.Actor.Captures.Should().Be(0);
        cluster.Actor.Disposed.Should().BeFalse();
    }

    [Fact]
    public async Task ReserveAppliedThenReplyLost_RetryKeepsSameMigrationAndSource()
    {
        var store = new FaultingStore { LoseReserveReply = true };
        await using var cluster = await Cluster.CreateAsync(store: store);
        var first = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await first.Should().ThrowAsync<IOException>();
        cluster.Actor.Captures.Should().Be(0);
        cluster.Actor.Disposed.Should().BeFalse();
        (await cluster.Directory.ResolveAsync(Hub, Key))!.Value.IsMigrating.Should().BeTrue();

        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        ((Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key)).Value.Should().Be("score=42");
    }

    [Fact]
    public async Task CommitAppliedThenReplyLost_RetryFinishesTargetPublication()
    {
        var store = new FaultingStore { LoseCommitReply = true };
        await using var cluster = await Cluster.CreateAsync(store: store);
        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);

        var target = (Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key);
        target.Value.Should().Be("score=42");
        target.Starts.Should().Be(1);
        cluster.Link.Confirmations.Should().Be(2);
        cluster.Link.Aborts.Should().Be(0);
    }

    [Fact]
    public async Task RepeatedCaptureTimeouts_ReuseOneUncooperativeOperation()
    {
        await using var cluster = await Cluster.CreateAsync(TimeSpan.FromMilliseconds(80));
        var capture = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.Actor.OnCapture = () => capture.Task;
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var action = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
                await action.Should().ThrowAsync<InvalidOperationException>();
            }
            cluster.Actor.Captures.Should().Be(1);
        }
        finally { capture.TrySetResult(Encoding.UTF8.GetBytes("score=42")); }
        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        ((Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key)).Value.Should().Be("score=42");
    }

    [Fact]
    public async Task Prepare_ValidatesReservationAndBoundsPendingSnapshots()
    {
        await using var cluster = await Cluster.CreateAsync();
        var leases = (IActorLeaseMigration)cluster.Directory;
        for (var index = 0; index < 17; index++)
        {
            var key = "prepared-" + index;
            var source = await cluster.Directory.ActivateAsync(Hub, key, "a");
            await leases.ReserveMigrationAsync(Hub, key, "a", source.LeaseId, "b", key);
            if (index < 16) await cluster.Link.Target.PrepareMigrationInAsync(Hub, key, key, new byte[1]);
        }
        var overflow = async () => await cluster.Link.Target.PrepareMigrationInAsync(Hub, "prepared-16", "prepared-16", new byte[1]);
        await overflow.Should().ThrowAsync<InvalidOperationException>().WithMessage("*16*");
        await cluster.Link.Target.AbortMigrationInAsync(Hub, "prepared-0", "prepared-0");
        await cluster.Link.Target.PrepareMigrationInAsync(Hub, "prepared-16", "prepared-16", new byte[1]);
        var wrongId = async () => await cluster.Link.Target.PrepareMigrationInAsync(Hub, "prepared-1", "wrong", new byte[1]);
        await wrongId.Should().ThrowAsync<InvalidOperationException>();
        var oversized = async () => await cluster.Link.Target.PrepareMigrationInAsync(Hub, Key, "large", new byte[4 * 1024 * 1024 + 1]);
        await oversized.Should().ThrowAsync<ArgumentOutOfRangeException>();
        var latePrepare = async () => await cluster.Link.Target.PrepareMigrationInAsync(Hub, "prepared-0", "prepared-0", new byte[1]);
        await latePrepare.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task CaptureFailure_RetryResumesSameReservedMigration()
    {
        await using var cluster = await Cluster.CreateAsync();
        cluster.Actor.CaptureFailures = 1;
        var first = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await first.Should().ThrowAsync<InvalidOperationException>();
        cluster.Actor.Disposed.Should().BeFalse();
        (await cluster.Directory.ResolveAsync(Hub, Key))!.Value.IsMigrating.Should().BeTrue();

        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        ((Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key)).Value.Should().Be("score=42");
    }

    [Fact]
    public async Task StopFailure_DoesNotCaptureDisposeOrReleaseReservation()
    {
        await using var cluster = await Cluster.CreateAsync();
        cluster.Actor.FailStop = true;
        var action = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await action.Should().ThrowAsync<InvalidOperationException>();
        cluster.Actor.Captures.Should().Be(0);
        cluster.Actor.Disposed.Should().BeFalse();
        var route = async () => await cluster.SourceManager.GetOrCreateServiceAsync(Hub, Key);
        await route.Should().ThrowAsync<RpcAdmissionException>();
        (await cluster.Directory.ResolveAsync(Hub, Key))!.Value.IsMigrating.Should().BeTrue();
        cluster.Actor.FailStop = false;
    }

    [Fact]
    public async Task UncooperativeTargetStartup_TimesOutWhileKeepingReservationUntilRetry()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var cluster = await Cluster.CreateAsync(TimeSpan.FromMilliseconds(150), () => new Actor
        {
            OnStart = async () => { started.TrySetResult(); await release.Task; }
        });
        var migration = cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(2));
            var result = await Task.WhenAny(migration, Task.Delay(TimeSpan.FromSeconds(2)));
            result.Should().BeSameAs(migration, "uncooperative startup must not make the migration wait forever");
            var failed = async () => await migration;
            await failed.Should().ThrowAsync<AggregateException>();
            (await cluster.Directory.ActivateAsync(Hub, Key, "c")).IsMigrating.Should().BeTrue();
            cluster.TargetManager.GetService(Hub, Key).Should().BeNull();
        }
        finally { release.TrySetResult(); }

        // The timed-out cleanup continues under the reservation; explicit retry can
        // restore the retained snapshot and confirm a single managed target.
        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        ((Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key)).Value.Should().Be("score=42");
    }

    [Fact]
    public async Task Retirement_ClearsCompletedCreationBeforeMigrationRetry()
    {
        await using var manager = new PulseServiceManager(
            Substitute.For<IServiceProvider>(), NullLogger<PulseServiceManager>.Instance);
        manager.Register<Actor>((_, _) => new Actor());
        const string migrationId = "retry";
        await manager.ReserveMigrationAsync(Hub, Key, migrationId, null, CancellationToken.None);
        var snapshot = Encoding.UTF8.GetBytes("score=42");
        ValueTask Restore(IPulseService service, CancellationToken token)
            => ((Actor)service).RestoreStateAsync(snapshot, token);
        var first = (Actor)await manager.ActivateMigrationAsync(
            Hub, Key, migrationId, Restore, CancellationToken.None);

        // Hold the state between creation completion and its asynchronous pending-entry cleanup.
        var pending = (ConcurrentDictionary<string, Lazy<Task<IPulseService>>>)typeof(PulseServiceManager)
            .GetField("_pendingCreations", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(manager)!;
        pending.TryAdd($"{Hub}:{Key}", new Lazy<Task<IPulseService>>(() => Task.FromResult<IPulseService>(first)))
            .Should().BeTrue();

        await manager.RetireMigrationAsync(Hub, Key, migrationId);
        first.Disposed.Should().BeTrue();
        var retry = (Actor)await manager.ActivateMigrationAsync(
            Hub, Key, migrationId, Restore, CancellationToken.None);
        retry.Should().NotBeSameAs(first);
        retry.Value.Should().Be("score=42");
        manager.CompleteMigration(Hub, Key, migrationId);
        (await manager.GetOrCreateServiceAsync(Hub, Key)).Should().BeSameAs(retry);
    }

    [Fact]
    public async Task SharedDirectory_MigrationPublishesRestoredInstanceForNormalRouting()
    {
        await using var cluster = await Cluster.CreateAsync();
        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);

        var target = (Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key);
        target.Value.Should().Be("score=42");
        target.Starts.Should().Be(1);
        cluster.Actor.Disposed.Should().BeTrue();
        cluster.SourceManager.GetService(Hub, Key).Should().BeNull();
        var lease = (await cluster.Directory.ResolveAsync(Hub, Key))!.Value;
        lease.NodeId.Should().Be("b");
        lease.IsMigrating.Should().BeFalse();
        cluster.Link.SawReservedTarget.Should().BeTrue();
    }

    [Fact]
    public async Task SharedDirectory_PrepareFailureRestoresSourceThroughManager()
    {
        await using var cluster = await Cluster.CreateAsync();
        cluster.Link.FailPrepare = true;

        var action = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await action.Should().ThrowAsync<IOException>();

        var restored = (Actor)await cluster.SourceManager.GetOrCreateServiceAsync(Hub, Key);
        restored.Should().NotBeSameAs(cluster.Actor);
        restored.Value.Should().Be("score=42");
        cluster.TargetManager.GetService(Hub, Key).Should().BeNull();
        var lease = (await cluster.Directory.ResolveAsync(Hub, Key))!.Value;
        lease.NodeId.Should().Be("a");
        lease.IsMigrating.Should().BeFalse();
    }

    [Fact]
    public async Task SharedDirectory_ConfirmationFailureStopsTargetBeforeRestoringSource()
    {
        await using var cluster = await Cluster.CreateAsync();
        cluster.Link.FailConfirmation = true;

        var action = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await action.Should().ThrowAsync<IOException>();

        cluster.Link.Confirmations.Should().Be(3);
        ((Actor)await cluster.SourceManager.GetOrCreateServiceAsync(Hub, Key)).Value.Should().Be("score=42");
        cluster.TargetManager.GetService(Hub, Key).Should().BeNull();
        (await cluster.Directory.ResolveAsync(Hub, Key))!.Value.NodeId.Should().Be("a");
    }

    [Fact]
    public async Task SharedDirectory_LostConfirmationAckDoesNotRestartOrRollBackTarget()
    {
        await using var cluster = await Cluster.CreateAsync();
        cluster.Link.LoseConfirmationAck = true;

        var first = () => cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);
        await first.Should().ThrowAsync<AggregateException>();
        cluster.Link.Confirmations.Should().Be(4);
        cluster.Link.LoseConfirmationAck = false;
        await cluster.Source.MigrateOutAsync(Hub, Key, "b", cluster.Actor);

        var target = (Actor)await cluster.TargetManager.GetOrCreateServiceAsync(Hub, Key);
        target.Starts.Should().Be(1);
        target.Value.Should().Be("score=42");
        cluster.Link.Confirmations.Should().Be(5);
        cluster.Link.Aborts.Should().Be(0);
        (await cluster.Directory.ResolveAsync(Hub, Key))!.Value.NodeId.Should().Be("b");
    }

    [PulseService(DisplayName = Hub, InstanceScope = ServiceInstanceScope.MultiInstance)]
    private sealed class Actor : IPulseService, IActorStateSnapshot
    {
        public string Value = string.Empty;
        public int Starts;
        public bool Disposed;
        public bool FailStop;
        public int CaptureFailures;
        public int Captures;
        public Func<Task>? OnStart;
        public Func<Task<byte[]>>? OnCapture;
        public string ServiceType => Hub;
        public string ServiceId => Key;
        public ServiceLifecycleState State { get; private set; } = ServiceLifecycleState.Created;
        public async Task StartAsync(CancellationToken cancellationToken = default)
        { Starts++; if (OnStart is not null) await OnStart(); State = ServiceLifecycleState.Running; }
        public Task StopAsync(CancellationToken cancellationToken = default)
        { if (FailStop) throw new InvalidOperationException("drain failed"); State = ServiceLifecycleState.Stopped; return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Disposed = true; return default; }
        public ValueTask<byte[]> CaptureStateAsync(CancellationToken cancellationToken = default)
        { Captures++; if (CaptureFailures-- > 0) throw new IOException("capture failed"); return OnCapture is null ? ValueTask.FromResult(Encoding.UTF8.GetBytes(Value)) : new ValueTask<byte[]>(OnCapture()); }
        public ValueTask RestoreStateAsync(byte[] state, CancellationToken cancellationToken = default)
        { Value = Encoding.UTF8.GetString(state); return default; }
    }

    private sealed class Link : IActorMigrationTransport
    {
        public ActorMigrationCoordinator Target = null!;
        public PulseServiceManager Manager = null!;
        public bool FailPrepare;
        public bool FailConfirmation;
        public bool LoseConfirmationAck;
        public bool SawReservedTarget;
        public int Confirmations;
        public int Aborts;
        public async ValueTask PrepareMigrationAsync(string targetNodeId, string hub, string key, string migrationId, byte[] snapshot, CancellationToken cancellationToken = default)
        {
            await Target.PrepareMigrationInAsync(hub, key, migrationId, snapshot, cancellationToken);
            var ordinaryRoute = async () => await Manager.GetOrCreateServiceAsync(hub, key, cancellationToken);
            await ordinaryRoute.Should().ThrowAsync<RpcAdmissionException>();
            SawReservedTarget = true;
            if (FailPrepare) throw new IOException("prepare reply lost");
        }
        public async ValueTask<ActorPlacement> CompleteMigrationAsync(string targetNodeId, string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        {
            Confirmations++;
            if (FailConfirmation) throw new IOException("confirmation unavailable");
            var placement = await Target.CompleteMigrationInAsync(hub, key, migrationId, cancellationToken);
            if (LoseConfirmationAck) throw new IOException("confirmation ACK lost after commit");
            return placement;
        }
        public ValueTask<bool> AbortMigrationAsync(string targetNodeId, string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        { Aborts++; return Target.AbortMigrationInAsync(hub, key, migrationId, cancellationToken); }
    }

    private sealed class Cluster : IAsyncDisposable
    {
        public readonly LeaseActorDirectory Directory;
        public readonly PulseServiceManager SourceManager = new(Substitute.For<IServiceProvider>(), NullLogger<PulseServiceManager>.Instance);
        public readonly PulseServiceManager TargetManager = new(Substitute.For<IServiceProvider>(), NullLogger<PulseServiceManager>.Instance);
        public readonly Link Link = new();
        public Actor Actor = null!;
        public ActorMigrationCoordinator Source = null!;
        private Cluster(IActorLeaseStore? store) { Directory = new LeaseActorDirectory(leaseStore: store); }
        public static async Task<Cluster> CreateAsync(TimeSpan? timeout = null, Func<Actor>? targetFactory = null, IActorLeaseStore? store = null)
        {
            var result = new Cluster(store);
            result.SourceManager.Register<Actor>((_, _) => new Actor());
            result.TargetManager.Register<Actor>((_, _) => targetFactory?.Invoke() ?? new Actor());
            result.Actor = (Actor)await result.SourceManager.GetOrCreateServiceAsync(Hub, Key);
            result.Actor.Value = "score=42";
            await result.Directory.ActivateAsync(Hub, Key, "a");
            result.Source = result.Coordinator("a", result.SourceManager, timeout);
            result.Link.Target = result.Coordinator("b", result.TargetManager, timeout);
            result.Link.Manager = result.TargetManager;
            return result;
        }
        private ActorMigrationCoordinator Coordinator(string node, PulseServiceManager manager, TimeSpan? timeout)
            => new(Directory, Link, Options.Create(new ClusterTopologyOptions { LocalNodeId = node, CallTimeout = timeout ?? TimeSpan.FromSeconds(30) }), manager);
        public async ValueTask DisposeAsync()
        { await SourceManager.DisposeAsync(); await TargetManager.DisposeAsync(); }
    }

    private sealed class FaultingStore : IActorLeaseStore, IActorLeaseMigration
    {
        private readonly InMemoryActorLeaseStore _store = new();
        public bool LoseReserveReply;
        public bool LoseCommitReply;
        public ValueTask<ActorPlacement?> ResolveAsync(string hub, string key, CancellationToken cancellationToken = default)
            => _store.ResolveAsync(hub, key, cancellationToken);
        public ValueTask<ActorPlacement> ActivateAsync(string hub, string key, string candidateNodeId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => _store.ActivateAsync(hub, key, candidateNodeId, leaseDuration, cancellationToken);
        public ValueTask<bool> RenewAsync(string hub, string key, string nodeId, string leaseId, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
            => _store.RenewAsync(hub, key, nodeId, leaseId, leaseDuration, cancellationToken);
        public ValueTask ReleaseAsync(string hub, string key, string nodeId, string leaseId, CancellationToken cancellationToken = default)
            => _store.ReleaseAsync(hub, key, nodeId, leaseId, cancellationToken);
        public async ValueTask<bool> ReserveMigrationAsync(string hub, string key, string sourceNodeId, string sourceLeaseId, string targetNodeId, string migrationId, CancellationToken cancellationToken = default)
        {
            var reserved = await _store.ReserveMigrationAsync(hub, key, sourceNodeId, sourceLeaseId, targetNodeId, migrationId, cancellationToken);
            if (LoseReserveReply) { LoseReserveReply = false; throw new IOException("reserve applied, reply lost"); }
            return reserved;
        }
        public ValueTask<bool> ValidateMigrationAsync(string hub, string key, string targetNodeId, string migrationId, CancellationToken cancellationToken = default)
            => _store.ValidateMigrationAsync(hub, key, targetNodeId, migrationId, cancellationToken);
        public ValueTask<ActorPlacement?> TransferMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
            => _store.TransferMigrationAsync(hub, key, migrationId, cancellationToken);
        public ValueTask<ActorPlacement?> RollbackMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
            => _store.RollbackMigrationAsync(hub, key, migrationId, cancellationToken);
        public async ValueTask<ActorPlacement?> CompleteMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        {
            var committed = await _store.CompleteMigrationAsync(hub, key, migrationId, cancellationToken);
            if (LoseCommitReply) { LoseCommitReply = false; throw new IOException("commit applied, reply lost"); }
            return committed;
        }
    }
}
