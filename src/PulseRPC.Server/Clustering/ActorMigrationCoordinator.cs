using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PulseRPC.Clustering;
using PulseRPC.Abstractions.Clustering;
using PulseRPC.Server.Services;
using PulseRPC.Server.Services.Management;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// L3 Actor 状态迁移协调器 —— 在 keyed Actor 的属主从本节点<strong>优雅转移</strong>到目标节点时，
/// 完成"预留地址 → 静默排空 → 捕获快照 → 原子交接租约 → 托管恢复 → 确认发布"的编排，
/// 实现<strong>跨激活状态保留</strong>（超越 L2"重新激活即空状态"的语义）。
/// </summary>
/// <remarks>
/// <para>
/// <strong>在途消息接管</strong>由三条既有机制协同保证，无需侵入邮箱内部：
/// </para>
/// <list type="number">
/// <item><description><em>迁出侧已入队消息</em>：<see cref="MigrateOutAsync"/> 先 <c>StopAsync</c>，其语义即
/// "等待队列中的消息处理完成"——排空后再捕获快照，故这些消息的效果已包含在快照中；</description></item>
/// <item><description><em>迁移窗口内新到达的消息</em>：明确拒绝接入，调用方按业务幂等策略稍后重试；
/// 不自动重放结果不明的请求。</description></item>
/// <item><description><em>状态连续性</em>：由 <see cref="IActorStateSnapshot"/> 快照在迁入节点恢复。</description></item>
/// </list>
/// <para>
/// 需要 <see cref="IActorMigrationTransport"/>、支持 <see cref="IActorLeaseMigration"/> 的共享目录以及
/// <see cref="PulseServiceManager"/>。传输必须绑定经过节点认证的内部 RPC。中断且尚未确认的迁移保持隔离，
/// 通过同一协调器重试恢复；快照不替代业务持久化。
/// </para>
/// </remarks>
public sealed class ActorMigrationCoordinator
{
    private readonly IActorDirectory _directory;
    private readonly IActorStateTransport _stateTransport;
    private readonly IActorLeaseHeartbeat? _leaseHeartbeat;
    private readonly string _localNodeId;
    private readonly PulseServiceManager? _serviceManager;
    private readonly TimeSpan _operationTimeout;
    private readonly ConcurrentDictionary<(string Hub, string Key), (string Id, byte[] Snapshot)> _prepared = new();
    private readonly ConcurrentDictionary<(string Hub, string Key), OutgoingMigration> _outgoing = new();
    private readonly SemaphoreSlim _outgoingSlots = new(16, 16);
    private readonly SemaphoreSlim _preparedSlots = new(16, 16);
    private const int MaxSnapshotBytes = 4 * 1024 * 1024;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _migrationGates = new(StringComparer.Ordinal);

    /// <summary>创建迁移协调器。</summary>
    public ActorMigrationCoordinator(
        IActorDirectory directory,
        IActorStateTransport stateTransport,
        IOptions<ClusterTopologyOptions> topologyOptions,
        ILogger<ActorMigrationCoordinator> logger)
        : this(directory, stateTransport, topologyOptions, null, logger)
    {
    }

    /// <summary>创建迁移协调器，并在迁入成功后接管 Actor 租约心跳。</summary>
    public ActorMigrationCoordinator(
        IActorDirectory directory,
        IActorStateTransport stateTransport,
        IOptions<ClusterTopologyOptions> topologyOptions,
        IActorLeaseHeartbeat? leaseHeartbeat,
        ILogger<ActorMigrationCoordinator> logger)
        : this(directory, stateTransport, topologyOptions, leaseHeartbeat, null, logger)
    {
    }

    /// <summary>Creates a migration coordinator that publishes restored instances through the normal service manager.</summary>
    public ActorMigrationCoordinator(IActorDirectory directory, IActorStateTransport stateTransport,
        IOptions<ClusterTopologyOptions> topologyOptions, IActorLeaseHeartbeat? leaseHeartbeat,
        PulseServiceManager? serviceManager, ILogger<ActorMigrationCoordinator> logger)
    {
        _directory = directory ?? throw new ArgumentNullException(nameof(directory));
        _stateTransport = stateTransport ?? throw new ArgumentNullException(nameof(stateTransport));
        _leaseHeartbeat = leaseHeartbeat;
        _serviceManager = serviceManager;
        ArgumentNullException.ThrowIfNull(logger);

        ArgumentNullException.ThrowIfNull(topologyOptions);
        _localNodeId = topologyOptions.Value?.LocalNodeId ?? string.Empty;
        _operationTimeout = topologyOptions.Value?.CallTimeout ?? TimeSpan.FromSeconds(30);
        if (_operationTimeout <= TimeSpan.Zero || _operationTimeout.TotalMilliseconds > uint.MaxValue - 1)
            throw new ArgumentOutOfRangeException(nameof(topologyOptions), "CallTimeout must be a positive supported timeout.");
        if (string.IsNullOrEmpty(_localNodeId))
        {
            throw new InvalidOperationException("ClusterTopologyOptions.LocalNodeId 未配置。");
        }
    }

    /// <summary>
    /// 把本节点持有的 <paramref name="localActor"/>（<c>(hub, key)</c>）优雅迁出到 <paramref name="targetNodeId"/>。
    /// </summary>
    /// <param name="hub">目标 Hub 名称。</param>
    /// <param name="key">Actor 实例键。</param>
    /// <param name="targetNodeId">迁入目标节点。</param>
    /// <param name="localActor">本地 Actor 实例（其 <c>StopAsync</c> 用于排空在途消息；若实现
    /// <see cref="IActorStateSnapshot"/> 则捕获其状态一并迁移）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    public async Task MigrateOutAsync(string hub, string key, string targetNodeId, IPulseService localActor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(hub);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentException.ThrowIfNullOrEmpty(targetNodeId);
        ArgumentNullException.ThrowIfNull(localActor);

        if (string.Equals(targetNodeId, _localNodeId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("迁出目标不能是本节点。");
        }

        if (_stateTransport is not IActorMigrationTransport transport || _directory is not IActorLeaseMigration leases
            || _serviceManager is null)
            throw new NotSupportedException("Safe migration requires a migration-capable transport, shared lease store and service manager.");

        var migrationGate = GetMigrationGate(hub, key);
        await migrationGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(_operationTimeout);
            var token = deadline.Token;
            if (!_outgoing.TryGetValue((hub, key), out var outgoing))
            {
                var source = await _directory.ResolveAsync(hub, key, token).ConfigureAwait(false);
                if (source is null || source.Value.NodeId != _localNodeId || source.Value.IsMigrating)
                    throw new InvalidOperationException("Migration requires the current unreserved local lease.");
                var id = Guid.NewGuid().ToString("N");
                if (!_outgoingSlots.Wait(0))
                    throw new InvalidOperationException("The coordinator already has 16 pending outgoing migrations.");
                // Reserve the exact managed source before recording the transaction.
                try
                {
                    await _serviceManager.ReserveMigrationAsync(hub, key, id, localActor, token).ConfigureAwait(false);
                }
                catch { _outgoingSlots.Release(); throw; }
                outgoing = new OutgoingMigration(id, targetNodeId, source.Value.LeaseId, localActor);
                _outgoing[(hub, key)] = outgoing;
            }
            if (outgoing.Target != targetNodeId)
                throw new InvalidOperationException("A pending migration cannot change its target.");
            if (!ReferenceEquals(outgoing.Source, localActor))
                throw new InvalidOperationException("A pending migration must resume with its original source instance.");

            if (outgoing.Snapshot is null)
            {
                bool reserved;
                try
                {
                    reserved = await leases.ReserveMigrationAsync(hub, key, _localNodeId, outgoing.SourceLeaseId,
                        targetNodeId, outgoing.Id, token).AsTask().WaitAsync(token).ConfigureAwait(false);
                }
                catch
                {
                    // A lost reserve ACK may already have frozen the shared lease. Keep
                    // the same transaction and only freeze local execution after proof.
                    using var confirmation = new CancellationTokenSource(_operationTimeout);
                    if (await leases.ValidateMigrationAsync(hub, key, targetNodeId, outgoing.Id, confirmation.Token)
                            .AsTask().WaitAsync(confirmation.Token).ConfigureAwait(false)
                        && await _directory.ResolveAsync(hub, key, confirmation.Token).AsTask().WaitAsync(confirmation.Token).ConfigureAwait(false) is { } pending)
                        SetMigrationPlacement(hub, key, pending);
                    throw;
                }
                if (!reserved)
                {
                    FinishOutgoing(hub, key, outgoing.Id);
                    throw new InvalidOperationException("The source lease changed before migration could reserve it.");
                }
                var pendingSource = await _directory.ResolveAsync(hub, key, token).AsTask().WaitAsync(token).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The reserved source lease could not be confirmed.");
                SetMigrationPlacement(hub, key, pendingSource);
            }
            try
            {
                if (outgoing.Snapshot is null)
                {
                    if (outgoing.Capture is null || outgoing.Capture.IsFaulted || outgoing.Capture.IsCanceled)
                        outgoing.Capture = CaptureDrainedStateAsync(localActor, token);
                    outgoing.Snapshot = await outgoing.Capture.WaitAsync(token).ConfigureAwait(false);
                }
                var current = await _directory.ResolveAsync(hub, key, token).ConfigureAwait(false);
                if (IsCommittedTarget(current, targetNodeId, outgoing.Id))
                {
                    var published = await transport.CompleteMigrationAsync(targetNodeId, hub, key, outgoing.Id, token)
                        .AsTask().WaitAsync(token).ConfigureAwait(false);
                    if (!IsCommittedTarget(published, targetNodeId, outgoing.Id))
                        throw new InvalidOperationException("The target did not confirm the transferred generation.");
                    FinishOutgoing(hub, key, outgoing.Id);
                    return;
                }

                if (current is { } source && source.NodeId == _localNodeId && source.LeaseId != outgoing.Id + ":rollback")
                {
                    await transport.PrepareMigrationAsync(targetNodeId, hub, key, outgoing.Id, outgoing.Snapshot, token)
                        .AsTask().WaitAsync(token).ConfigureAwait(false);
                    await _serviceManager.RetireMigrationAsync(hub, key, outgoing.Id).AsTask().WaitAsync(token).ConfigureAwait(false);
                    _leaseHeartbeat?.Untrack(hub, key, source.LeaseId);
                    current = await leases.TransferMigrationAsync(hub, key, outgoing.Id, token).ConfigureAwait(false);
                }
                if (current is null || current.Value.NodeId != targetNodeId || current.Value.LeaseId != outgoing.Id)
                    throw new InvalidOperationException("The migration reservation was lost before target activation.");

                Exception? failure = null;
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var target = await transport.CompleteMigrationAsync(targetNodeId, hub, key, outgoing.Id, token)
                            .AsTask().WaitAsync(token).ConfigureAwait(false);
                        if (!IsCommittedTarget(target, targetNodeId, outgoing.Id))
                            throw new InvalidOperationException("The target did not confirm the transferred generation.");
                        FinishOutgoing(hub, key, outgoing.Id);
                        return;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failure = ex;
                    }
                }
                throw failure!;
            }
            catch (Exception original)
            {
                if (outgoing.Snapshot is null)
                    throw new InvalidOperationException($"Migration {outgoing.Id} has not captured a drained snapshot; the source remains reserved and has not been disposed.", original);
                using var recovery = new CancellationTokenSource(_operationTimeout);
                // Directory commit plus target confirmation proves publication. Never
                // roll back an unknown live target after an ambiguous ACK.
                var current = await _directory.ResolveAsync(hub, key, recovery.Token).ConfigureAwait(false);
                if (IsCommittedTarget(current, targetNodeId, outgoing.Id))
                {
                    try
                    {
                        var published = await transport.CompleteMigrationAsync(targetNodeId, hub, key, outgoing.Id, recovery.Token)
                            .AsTask().WaitAsync(recovery.Token).ConfigureAwait(false);
                        if (!IsCommittedTarget(published, targetNodeId, outgoing.Id))
                            throw new InvalidOperationException("The target did not confirm the transferred generation.");
                        FinishOutgoing(hub, key, outgoing.Id);
                        return;
                    }
                    catch (Exception confirmationFailure)
                    {
                        throw new AggregateException($"Migration {outgoing.Id} committed its lease but still needs target publication confirmation.", original, confirmationFailure);
                    }
                }
                if (current is { IsMigrating: false } rollback && rollback.NodeId == _localNodeId
                    && rollback.LeaseId == outgoing.Id + ":rollback")
                {
                    SetMigrationPlacement(hub, key, rollback);
                    FinishOutgoing(hub, key, outgoing.Id);
                    throw;
                }
                try
                {
                    if (!await transport.AbortMigrationAsync(targetNodeId, hub, key, outgoing.Id, recovery.Token)
                            .AsTask().WaitAsync(recovery.Token).ConfigureAwait(false))
                        throw new InvalidOperationException("Target outcome is uncertain; its lease must not be rolled back.");
                    await _serviceManager.RetireMigrationAsync(hub, key, outgoing.Id).AsTask().WaitAsync(recovery.Token).ConfigureAwait(false);
                    if (current is { } previous && previous.NodeId == _localNodeId)
                        _leaseHeartbeat?.Untrack(hub, key, previous.LeaseId);
                    var restored = await leases.RollbackMigrationAsync(hub, key, outgoing.Id, recovery.Token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Migration lease was lost; automatic source restoration is unsafe.");
                    await RestoreManagedAsync(hub, key, outgoing.Id, outgoing.Snapshot, restored, recovery.Token).ConfigureAwait(false);
                    var committed = await leases.CompleteMigrationAsync(hub, key, outgoing.Id, recovery.Token).ConfigureAwait(false)
                        ?? throw new InvalidOperationException("Source rollback lost its lease before publication.");
                    SetMigrationPlacement(hub, key, committed);
                    FinishOutgoing(hub, key, outgoing.Id);
                }
                catch (Exception rollbackFailure)
                {
                    throw new AggregateException($"Migration {outgoing.Id} needs confirmation before routing can resume.", original, rollbackFailure);
                }
                throw;
            }
        }
        finally
        {
            migrationGate.Release();
        }
    }

    private sealed class OutgoingMigration(string id, string target, string sourceLeaseId, IPulseService source)
    {
        internal readonly string Id = id;
        internal readonly string Target = target;
        internal readonly string SourceLeaseId = sourceLeaseId;
        internal readonly IPulseService Source = source;
        internal byte[]? Snapshot;
        internal Task<byte[]>? Capture;
    }

    private static async Task<byte[]> CaptureDrainedStateAsync(IPulseService actor, CancellationToken token)
    {
        await actor.StopAsync(token).ConfigureAwait(false);
        var snapshot = actor is IActorStateSnapshot state
            ? await state.CaptureStateAsync(token).ConfigureAwait(false) : Array.Empty<byte>();
        if (snapshot.Length > MaxSnapshotBytes)
            throw new InvalidOperationException("An Actor migration snapshot cannot exceed 4 MiB.");
        return snapshot;
    }
    private static bool IsCommittedTarget(ActorPlacement? placement, string targetNodeId, string id)
        => placement is { } current && current.IsValidAt(DateTime.UtcNow) && !current.IsMigrating
            && current.NodeId == targetNodeId && current.LeaseId == id;

    private void SetMigrationPlacement(string hub, string key, ActorPlacement placement)
    {
        if (_leaseHeartbeat is IActorLeaseBinding binding) binding.SetMigrationPlacement(hub, key, placement);
        else _leaseHeartbeat?.Track(hub, key, placement);
    }
    private void FinishOutgoing(string hub, string key, string id)
    {
        _serviceManager!.CompleteMigration(hub, key, id);
        if (_outgoing.TryRemove((hub, key), out _)) _outgoingSlots.Release();
    }

    private async ValueTask RestoreManagedAsync(string hub, string key, string id, byte[] snapshot,
        ActorPlacement placement, CancellationToken cancellationToken)
    {
        await _serviceManager!.ActivateMigrationAsync(hub, key, id, async (service, token) =>
        {
            (_leaseHeartbeat as IActorLeaseBinding)?.BindService(hub, key, placement, service);
            // The shared reservation cannot expire, but local execution still has a
            // finite observation deadline. Renew it during slow restore/start too.
            SetMigrationPlacement(hub, key, placement);
            if (snapshot.Length > 0)
            {
                if (service is not IActorStateSnapshot state)
                    throw new InvalidOperationException("The target service cannot restore this Actor snapshot.");
                await state.RestoreStateAsync(snapshot, token).ConfigureAwait(false);
            }
        }, cancellationToken).ConfigureAwait(false);
        SetMigrationPlacement(hub, key, placement);
    }

    /// <summary>Stages a snapshot under a managed address reservation. Normal calls cannot create an empty parallel instance.</summary>
    public async ValueTask PrepareMigrationInAsync(string hub, string key, string migrationId, byte[] snapshot,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentException.ThrowIfNullOrEmpty(migrationId);
        if (snapshot.Length > MaxSnapshotBytes)
            throw new ArgumentOutOfRangeException(nameof(snapshot), "An Actor migration snapshot cannot exceed 4 MiB.");
        var manager = _serviceManager ?? throw new NotSupportedException("Migration requires a service manager.");
        var leases = _directory as IActorLeaseMigration ?? throw new NotSupportedException("The directory does not support migration.");
        var gate = GetMigrationGate(hub, key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!await leases.ValidateMigrationAsync(hub, key, _localNodeId, migrationId, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException("No active source migration reservation exists for this snapshot.");
            if (_prepared.TryGetValue((hub, key), out var previous))
            {
                if (previous.Id != migrationId || !previous.Snapshot.AsSpan().SequenceEqual(snapshot))
                    throw new InvalidOperationException("Another migration or snapshot already reserves this target.");
                return;
            }
            if (!_preparedSlots.Wait(0))
                throw new InvalidOperationException("The coordinator already has 16 prepared migrations.");
            try
            {
                await manager.ReserveMigrationAsync(hub, key, migrationId, null, cancellationToken).ConfigureAwait(false);
                _prepared[(hub, key)] = (migrationId, snapshot.ToArray());
            }
            catch { _preparedSlots.Release(); throw; }
        }
        finally { gate.Release(); }
    }

    /// <summary>Restores and publishes a prepared target after atomic lease transfer. Repeated confirmation is idempotent.</summary>
    public async ValueTask<ActorPlacement> CompleteMigrationInAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default)
    {
        var leases = _directory as IActorLeaseMigration ?? throw new NotSupportedException("The directory does not support migration.");
        var manager = _serviceManager ?? throw new NotSupportedException("Migration requires a service manager.");
        var gate = GetMigrationGate(hub, key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var placement = await _directory.ResolveAsync(hub, key, cancellationToken).ConfigureAwait(false);
            if (IsCommittedTarget(placement, _localNodeId, migrationId))
            {
                SetMigrationPlacement(hub, key, placement!.Value);
                manager.CompleteMigration(hub, key, migrationId);
                if (_prepared.TryRemove((hub, key), out _)) _preparedSlots.Release();
                return placement!.Value;
            }
            if (placement is null || placement.Value.NodeId != _localNodeId || placement.Value.LeaseId != migrationId
                || !placement.Value.IsMigrating || !_prepared.TryGetValue((hub, key), out var prepared) || prepared.Id != migrationId)
                throw new InvalidOperationException("No matching prepared snapshot and transferred target lease exist.");
            await RestoreManagedAsync(hub, key, migrationId, prepared.Snapshot, placement.Value, cancellationToken).ConfigureAwait(false);
            var committed = await leases.CompleteMigrationAsync(hub, key, migrationId, cancellationToken).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Target lost its lease before publication.");
            SetMigrationPlacement(hub, key, committed);
            manager.CompleteMigration(hub, key, migrationId);
            if (_prepared.TryRemove((hub, key), out _)) _preparedSlots.Release();
            return committed;
        }
        finally { gate.Release(); }
    }

    /// <summary>Confirms that an uncommitted target is fully stopped before the source may roll back its lease.</summary>
    public async ValueTask<bool> AbortMigrationInAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default)
    {
        var manager = _serviceManager ?? throw new NotSupportedException("Migration requires a service manager.");
        var leases = _directory as IActorLeaseMigration ?? throw new NotSupportedException("The directory does not support migration.");
        var gate = GetMigrationGate(hub, key);
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var placement = await _directory.ResolveAsync(hub, key, cancellationToken).ConfigureAwait(false);
            if (IsCommittedTarget(placement, _localNodeId, migrationId)) return false;
            if (_prepared.TryGetValue((hub, key), out var prepared))
            {
                if (prepared.Id != migrationId) throw new InvalidOperationException("Another migration owns this target.");
                await manager.RetireMigrationAsync(hub, key, migrationId).AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                _leaseHeartbeat?.Untrack(hub, key, migrationId);
                manager.CompleteMigration(hub, key, migrationId);
                if (_prepared.TryRemove((hub, key), out _)) _preparedSlots.Release();
            }
            // Fence late Prepare/Complete packets before acknowledging a stopped target.
            // Source rollback repeats this same CAS idempotently before restoring state.
            if (await leases.ValidateMigrationAsync(hub, key, _localNodeId, migrationId, cancellationToken).ConfigureAwait(false)
                && await leases.RollbackMigrationAsync(hub, key, migrationId, cancellationToken).ConfigureAwait(false) is null)
                throw new InvalidOperationException("The target could not fence its aborted migration.");
            return true;
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// 兼容旧签名。直接导入外部 Actor 无法安全发布到服务管理器，始终拒绝；请使用准备/确认迁入接口。
    /// </summary>
    /// <param name="hub">目标 Hub 名称。</param>
    /// <param name="key">Actor 实例键。</param>
    /// <param name="snapshot">迁出节点捕获的状态快照（可能为空）。</param>
    /// <param name="localActor">本节点新建的 Actor 实例（若实现 <see cref="IActorStateSnapshot"/> 则恢复状态）。</param>
    /// <param name="cancellationToken">取消令牌。</param>
    /// <returns>迁入后取得的放置信息。</returns>
    public Task<ActorPlacement> MigrateInAsync(string hub, string key, byte[] snapshot, IPulseService localActor, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(hub);
        ArgumentException.ThrowIfNullOrEmpty(key);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(localActor);
        throw new NotSupportedException("Direct Actor import cannot safely publish an externally created instance. Use PrepareMigrationInAsync and CompleteMigrationInAsync with a service manager.");
    }
    private SemaphoreSlim GetMigrationGate(string hub, string key)
        => _migrationGates.GetOrAdd($"{hub}:{key}", static _ => new SemaphoreSlim(1, 1));

}
