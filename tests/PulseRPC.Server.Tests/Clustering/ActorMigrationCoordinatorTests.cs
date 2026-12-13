using System;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using PulseRPC.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Server.Services;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

/// <summary>
/// P7 L3：<see cref="ActorMigrationCoordinator"/> —— keyed Actor 的优雅迁出/迁入（静默排空 → 捕获快照 →
/// 跨节点搬运 → 目标恢复+激活 → 释放租约），实现跨激活状态保留。
/// </summary>
public class ActorMigrationCoordinatorTests
{
    private const string Local = "node-local";
    private const string Target = "node-target";
    private const string Hub = "RoomHub";
    private const string Key = "room-42";

    /// <summary>可迁移的假 Actor：记录生命周期调用顺序，状态为一个字符串。</summary>
    private sealed class FakeMigratableActor : IPulseService, IActorStateSnapshot
    {
        public string State = string.Empty;
        public readonly ConcurrentQueue<string> Calls = new();
        public bool FailOnStart { get; init; }

        public string ServiceType => "Room";
        public string ServiceId => Key;
        ServiceLifecycleState IPulseService.State => ServiceLifecycleState.Running;

        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("Start");
            return FailOnStart
                ? Task.FromException(new InvalidOperationException("start failed"))
                : Task.CompletedTask;
        }
        public Task StopAsync(CancellationToken cancellationToken = default) { Calls.Enqueue("Stop"); return Task.CompletedTask; }
        public ValueTask DisposeAsync() { Calls.Enqueue("Dispose"); return default; }

        public ValueTask<byte[]> CaptureStateAsync(CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("Capture");
            return new ValueTask<byte[]>(Encoding.UTF8.GetBytes(State));
        }

        public ValueTask RestoreStateAsync(byte[] state, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue("Restore");
            State = Encoding.UTF8.GetString(state);
            return default;
        }
    }

    private static ActorMigrationCoordinator Create(
        IActorDirectory directory,
        IActorStateTransport transport,
        string localNodeId = Local,
        IActorLeaseHeartbeat? heartbeat = null)
        => new(directory, transport, Options.Create(new ClusterTopologyOptions { LocalNodeId = localNodeId }),
            heartbeat,
            NullLogger<ActorMigrationCoordinator>.Instance);

    [Fact]
    public async Task MigrateIn_LegacyDirectActivationIsRejectedBeforeCreatingParallelInstance()
    {
        var directory = new LeaseActorDirectory();
        await directory.ActivateAsync(Hub, Key, Local);
        var actor = new FakeMigratableActor();
        var action = () => Create(directory, Substitute.For<IActorStateTransport>())
            .MigrateInAsync(Hub, Key, Encoding.UTF8.GetBytes("state"), actor);
        await action.Should().ThrowAsync<NotSupportedException>();
        actor.Calls.Should().BeEmpty();
    }

    [Fact]
    public async Task MigrateOut_LegacyTransportIsRejectedBeforeStoppingSource()
    {
        var directory = new LeaseActorDirectory();
        await directory.ActivateAsync(Hub, Key, Local);
        var actor = new FakeMigratableActor { State = "score=42" };
        var coordinator = Create(directory, Substitute.For<IActorStateTransport>());

        var action = async () => await coordinator.MigrateOutAsync(Hub, Key, Target, actor);

        await action.Should().ThrowAsync<NotSupportedException>();
        actor.Calls.Should().BeEmpty("an unsupported migration must leave the running source untouched");
        (await directory.ResolveAsync(Hub, Key))!.Value.NodeId.Should().Be(Local);
    }

    [Fact]
    public async Task MigrateOut_ToLocalNode_Throws()
    {
        var coordinator = Create(Substitute.For<IActorDirectory>(), Substitute.For<IActorStateTransport>());
        var act = async () => await coordinator.MigrateOutAsync(Hub, Key, Local, new FakeMigratableActor());
        await act.Should().ThrowAsync<InvalidOperationException>();
    }


}
