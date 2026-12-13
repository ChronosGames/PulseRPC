using System.Threading;
using System.Threading.Tasks;
using PulseRPC.Clustering;

namespace PulseRPC.Abstractions.Clustering;

/// <summary>Optional atomic migration operations supported by a shared Actor directory and its lease store.</summary>
/// <remarks>Pending reservations do not expire in storage. Returned placements still have a finite local execution deadline,
/// which must be refreshed while preparing or draining; loss of backend contact must fence local execution.</remarks>
public interface IActorLeaseMigration
{
    /// <summary>Reserves the current source generation without expiry until explicit completion; normal routing must reject the reserved placement.</summary>
    ValueTask<bool> ReserveMigrationAsync(string hub, string key, string sourceNodeId, string sourceLeaseId,
        string targetNodeId, string migrationId, CancellationToken cancellationToken = default);

    /// <summary>Checks that a pending migration names this target and identifier without changing its owner.</summary>
    ValueTask<bool> ValidateMigrationAsync(string hub, string key, string targetNodeId, string migrationId,
        CancellationToken cancellationToken = default);

    /// <summary>Transfers a reserved lease to the target after the source has been disposed. Repeated calls are idempotent.</summary>
    ValueTask<ActorPlacement?> TransferMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default);

    /// <summary>Publishes a restored target or rollback generation for normal routing and restarts its ordinary lease duration.</summary>
    ValueTask<ActorPlacement?> CompleteMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default);

    /// <summary>Reserves a fresh source generation for rollback, only after the target has confirmed it is stopped.</summary>
    ValueTask<ActorPlacement?> RollbackMigrationAsync(string hub, string key, string migrationId,
        CancellationToken cancellationToken = default);
}

/// <summary>Two-phase snapshot transport. Implementations invoke the target coordinator over authenticated node RPC.</summary>
public interface IActorMigrationTransport : IActorStateTransport
{
    /// <summary>Reserves the target address and retains its snapshot without executing business code.</summary>
    ValueTask PrepareMigrationAsync(string targetNodeId, string hub, string key, string migrationId, byte[] snapshot,
        CancellationToken cancellationToken = default);

    /// <summary>Restores, starts and publishes the prepared generation. Repeating confirmation must not recreate it.</summary>
    ValueTask<ActorPlacement> CompleteMigrationAsync(string targetNodeId, string hub, string key, string migrationId,
        CancellationToken cancellationToken = default);

    /// <summary>Stops and removes an uncommitted target; returns false if it has already committed and must not be rolled back.</summary>
    ValueTask<bool> AbortMigrationAsync(string targetNodeId, string hub, string key, string migrationId,
        CancellationToken cancellationToken = default);
}
