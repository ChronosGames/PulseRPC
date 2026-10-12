using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using PulseRPC.Clustering;
using PulseRPC.Abstractions.Clustering;

namespace PulseRPC.Server.Clustering;

/// <summary>
/// 基于内存表的 <see cref="IActorLeaseStore"/> 实现，用于单进程、测试和静态集群首版验证。
/// </summary>
public sealed class InMemoryActorLeaseStore : IActorLeaseStore, IActorLeaseMigration
{
    private sealed record LeaseEntry
    {
        public required string NodeId { get; init; }
        public required string LeaseId { get; init; }
        public required long ExpiresAtUtcTicks { get; init; }
        public required long LeaseDurationTicks { get; init; }
        public string? MigrationId { get; init; }
        public string? SourceNodeId { get; init; }
        public string? TargetNodeId { get; init; }
    }

    private readonly ConcurrentDictionary<string, LeaseEntry> _leases = new(StringComparer.Ordinal);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> ResolveAsync(string hub, string key, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(key);

        if (_leases.TryGetValue(BuildKey(hub, key), out var entry) && entry.ExpiresAtUtcTicks > DateTime.UtcNow.Ticks)
        {
            return new ValueTask<ActorPlacement?>(Placement(entry));
        }

        return new ValueTask<ActorPlacement?>((ActorPlacement?)null);
    }

    /// <inheritdoc/>
    public ValueTask<ActorPlacement> ActivateAsync(
        string hub,
        string key,
        string candidateNodeId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(candidateNodeId);

        var addressKey = BuildKey(hub, key);

        while (true)
        {
            var now = DateTime.UtcNow;

            if (_leases.TryGetValue(addressKey, out var existing))
            {
                if (existing.ExpiresAtUtcTicks > now.Ticks)
                {
                    return new ValueTask<ActorPlacement>(Placement(existing));
                }

                var replacement = NewEntry(candidateNodeId, now, leaseDuration);
                if (_leases.TryUpdate(addressKey, replacement, existing))
                {
                    return new ValueTask<ActorPlacement>(new ActorPlacement(replacement.NodeId, replacement.LeaseId, replacement.ExpiresAtUtcTicks));
                }

                continue;
            }

            var created = NewEntry(candidateNodeId, now, leaseDuration);
            if (_leases.TryAdd(addressKey, created))
            {
                return new ValueTask<ActorPlacement>(new ActorPlacement(created.NodeId, created.LeaseId, created.ExpiresAtUtcTicks));
            }
        }
    }

    /// <inheritdoc/>
    public ValueTask<bool> RenewAsync(
        string hub,
        string key,
        string nodeId,
        string leaseId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(nodeId);
        ArgumentNullException.ThrowIfNull(leaseId);

        var addressKey = BuildKey(hub, key);
        if (!_leases.TryGetValue(addressKey, out var existing)
            || !string.Equals(existing.NodeId, nodeId, StringComparison.Ordinal)
            || !string.Equals(existing.LeaseId, leaseId, StringComparison.Ordinal)
            || existing.ExpiresAtUtcTicks <= DateTime.UtcNow.Ticks)
        {
            return new ValueTask<bool>(false);
        }

        var renewed = existing with
        {
            ExpiresAtUtcTicks = existing.MigrationId is null ? (DateTime.UtcNow + leaseDuration).Ticks : DateTime.MaxValue.Ticks,
            LeaseDurationTicks = leaseDuration.Ticks,
        };

        return new ValueTask<bool>(_leases.TryUpdate(addressKey, renewed, existing));
    }

    /// <inheritdoc/>
    public ValueTask ReleaseAsync(string hub, string key, string nodeId, string leaseId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(hub);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(nodeId);
        ArgumentNullException.ThrowIfNull(leaseId);

        var addressKey = BuildKey(hub, key);
        if (_leases.TryGetValue(addressKey, out var existing)
            && existing.MigrationId is null
            && string.Equals(existing.NodeId, nodeId, StringComparison.Ordinal)
            && string.Equals(existing.LeaseId, leaseId, StringComparison.Ordinal))
        {
            _leases.TryRemove(new KeyValuePair<string, LeaseEntry>(addressKey, existing));
        }

        return default;
    }

    /// <inheritdoc/>
    public ValueTask<bool> ReserveMigrationAsync(string hub, string key, string sourceNodeId, string sourceLeaseId,
        string targetNodeId, string migrationId, CancellationToken cancellationToken = default)
    {
        var result = ChangeMigration(hub, key, cancellationToken, current =>
            current.NodeId != sourceNodeId || current.LeaseId != sourceLeaseId
                || (current.MigrationId is not null && (current.MigrationId != migrationId || current.TargetNodeId != targetNodeId))
                ? null
                : current with { MigrationId = migrationId, SourceNodeId = sourceNodeId, TargetNodeId = targetNodeId,
                    ExpiresAtUtcTicks = DateTime.MaxValue.Ticks });
        return ValueTask.FromResult(result is not null);
    }

    /// <inheritdoc/>
    public ValueTask<bool> ValidateMigrationAsync(string hub, string key, string targetNodeId, string migrationId,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_leases.TryGetValue(BuildKey(hub, key), out var current)
            && current.MigrationId == migrationId && current.TargetNodeId == targetNodeId
            && current.LeaseId != migrationId + ":rollback");
    }

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> TransferMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ChangeMigration(hub, key, cancellationToken, current =>
            current.MigrationId != migrationId || current.LeaseId == migrationId + ":rollback"
                ? null : current with { NodeId = current.TargetNodeId!, LeaseId = migrationId }));

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> CompleteMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ChangeMigration(hub, key, cancellationToken, current =>
            (current.MigrationId is not null && current.MigrationId != migrationId)
                || (current.LeaseId != migrationId && current.LeaseId != migrationId + ":rollback")
                ? null : current with { MigrationId = null, SourceNodeId = null, TargetNodeId = null,
                    ExpiresAtUtcTicks = current.MigrationId is null ? current.ExpiresAtUtcTicks : DateTime.UtcNow.Ticks + current.LeaseDurationTicks }));

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> RollbackMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(ChangeMigration(hub, key, cancellationToken, current =>
            current.MigrationId != migrationId ? null
                : current with { NodeId = current.SourceNodeId!, LeaseId = migrationId + ":rollback" }));

    private ActorPlacement? ChangeMigration(string hub, string key, CancellationToken cancellationToken,
        Func<LeaseEntry, LeaseEntry?> change)
    {
        var address = BuildKey(hub, key);
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_leases.TryGetValue(address, out var current) || current.ExpiresAtUtcTicks <= DateTime.UtcNow.Ticks) return null;
            var changed = change(current);
            if (changed is null) return null;
            if (_leases.TryUpdate(address, changed, current)) return Placement(changed);
        }
    }

    private static ActorPlacement Placement(LeaseEntry entry)
        => new(entry.NodeId, entry.LeaseId,
            entry.MigrationId is null ? entry.ExpiresAtUtcTicks : DateTime.UtcNow.Ticks + entry.LeaseDurationTicks,
            entry.MigrationId is not null);

    private static string BuildKey(string hub, string key) => $"{hub}:{key}";

    private static LeaseEntry NewEntry(string nodeId, DateTime utcNow, TimeSpan leaseDuration)
        => new()
        {
            NodeId = nodeId,
            LeaseId = Guid.NewGuid().ToString("N"),
            ExpiresAtUtcTicks = (utcNow + leaseDuration).Ticks,
            LeaseDurationTicks = leaseDuration.Ticks,
        };
}
