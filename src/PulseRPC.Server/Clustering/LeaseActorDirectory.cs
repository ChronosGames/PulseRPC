using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using PulseRPC.Clustering;
using PulseRPC.Abstractions.Clustering;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// <see cref="LeaseActorDirectory"/> 的配置项。
/// </summary>
public sealed class LeaseActorDirectoryOptions
{
    /// <summary>每次激活/续租授予的租约时长。默认 30 秒。</summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// 是否允许多节点拓扑继续使用 <see cref="InMemoryActorLeaseStore"/>。默认 <c>false</c>。
    /// </summary>
    /// <remarks>
    /// 仅供本地开发和同进程测试使用。生产多节点必须注册提供原子 CAS + TTL 的共享后端，
    /// 例如 <c>AddRedisActorLeases</c>；否则各进程拥有彼此独立的租约表，无法保证单一激活。
    /// </remarks>
    public bool AllowInMemoryStoreForMultiNode { get; set; }
}

/// <summary>
/// <see cref="IActorDirectory"/> 首版实现 —— 基于可插拔租约存储的单一激活（single-activation）保证。
/// </summary>
/// <remarks>
/// <para>
/// Phase D 起，目录本身只负责编排 <c>(Hub, Key)</c> 到 owner node 的租约语义；实际 CAS + TTL 持久化由
/// <see cref="IActorLeaseStore"/> 提供。默认 <see cref="InMemoryActorLeaseStore"/> 用于单进程和测试；生产环境可替换为
/// Redis/Etcd/数据库实现。
/// </para>
/// </remarks>
public sealed class LeaseActorDirectory : IActorDirectory, IActorLeaseMigration
{
    private readonly IActorLeaseStore _leaseStore;
    private readonly TimeSpan _leaseDuration;

    /// <summary>创建租约目录。</summary>
    public LeaseActorDirectory(IOptions<LeaseActorDirectoryOptions>? options = null, IActorLeaseStore? leaseStore = null)
    {
        var configured = options?.Value?.LeaseDuration ?? TimeSpan.FromSeconds(30);
        _leaseDuration = configured > TimeSpan.Zero ? configured : TimeSpan.FromSeconds(30);
        _leaseStore = leaseStore ?? new InMemoryActorLeaseStore();
    }

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> ResolveAsync(string hub, string key, CancellationToken cancellationToken = default)
        => _leaseStore.ResolveAsync(hub, key, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement> ActivateAsync(string hub, string key, string candidateNodeId, CancellationToken cancellationToken = default)
        => _leaseStore.ActivateAsync(hub, key, candidateNodeId, _leaseDuration, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> RenewAsync(string hub, string key, string nodeId, string leaseId, CancellationToken cancellationToken = default)
        => _leaseStore.RenewAsync(hub, key, nodeId, leaseId, _leaseDuration, cancellationToken);

    /// <inheritdoc/>
    public ValueTask ReleaseAsync(string hub, string key, string nodeId, string leaseId, CancellationToken cancellationToken = default)
        => _leaseStore.ReleaseAsync(hub, key, nodeId, leaseId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> ReserveMigrationAsync(string hub, string key, string sourceNodeId, string sourceLeaseId,
        string targetNodeId, string migrationId, CancellationToken cancellationToken = default)
        => MigrationStore.ReserveMigrationAsync(hub, key, sourceNodeId, sourceLeaseId, targetNodeId, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<bool> ValidateMigrationAsync(string hub, string key, string targetNodeId, string migrationId,
        CancellationToken cancellationToken = default)
        => MigrationStore.ValidateMigrationAsync(hub, key, targetNodeId, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> TransferMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => MigrationStore.TransferMigrationAsync(hub, key, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> CompleteMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => MigrationStore.CompleteMigrationAsync(hub, key, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> RollbackMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => MigrationStore.RollbackMigrationAsync(hub, key, migrationId, cancellationToken);

    private IActorLeaseMigration MigrationStore => _leaseStore as IActorLeaseMigration
        ?? throw new NotSupportedException("The Actor lease store does not support atomic migration.");
}
