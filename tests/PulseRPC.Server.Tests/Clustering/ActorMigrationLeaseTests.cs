using FluentAssertions;
using PulseRPC.Abstractions.Clustering;
using PulseRPC.Server.Clustering;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class ActorMigrationLeaseTests
{
    [Fact]
    public async Task PendingMigration_OutlivesLeaseUntilExplicitCompletion()
    {
        var store = new InMemoryActorLeaseStore();
        var source = await store.ActivateAsync("Room", "one", "a", TimeSpan.FromMilliseconds(80));
        await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", "slow");
        await store.TransferMigrationAsync("Room", "one", "slow");
        await Task.Delay(160);

        var contender = await store.ActivateAsync("Room", "one", "c", TimeSpan.FromSeconds(10));
        contender.NodeId.Should().Be("b");
        contender.IsMigrating.Should().BeTrue();
        var committed = await store.CompleteMigrationAsync("Room", "one", "slow");
        committed.Should().NotBeNull();
        committed!.Value.IsMigrating.Should().BeFalse();
        await Task.Delay(160);
        (await store.ResolveAsync("Room", "one")).Should().BeNull();
    }

    [Fact]
    public async Task SharedDirectory_ReservationTransferAndConfirmation_KeepOneGeneration()
    {
        var directory = new LeaseActorDirectory();
        var migration = (IActorLeaseMigration)directory;
        var source = await directory.ActivateAsync("Room", "one", "a");
        (await migration.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", "transfer-1")).Should().BeTrue();
        var contender = await directory.ActivateAsync("Room", "one", "c");
        contender.NodeId.Should().Be("a");
        contender.IsMigrating.Should().BeTrue();

        await directory.ReleaseAsync("Room", "one", "a", source.LeaseId);
        (await directory.ResolveAsync("Room", "one")).Should().NotBeNull("source cleanup must not erase the handoff reservation");
        var transferred = await migration.TransferMigrationAsync("Room", "one", "transfer-1");
        transferred!.Value.NodeId.Should().Be("b");
        transferred.Value.LeaseId.Should().NotBe(source.LeaseId);
        transferred.Value.IsMigrating.Should().BeTrue();
        (await migration.TransferMigrationAsync("Room", "one", "transfer-1"))!.Value.LeaseId.Should().Be(transferred.Value.LeaseId);

        var committed = await migration.CompleteMigrationAsync("Room", "one", "transfer-1");
        committed!.Value.IsMigrating.Should().BeFalse();
        (await migration.CompleteMigrationAsync("Room", "one", "transfer-1")).Should().Be(committed);
        (await migration.RollbackMigrationAsync("Room", "one", "transfer-1")).Should().BeNull("a committed target must never be rolled back");
        (await directory.RenewAsync("Room", "one", "a", source.LeaseId)).Should().BeFalse();
    }

    [Fact]
    public async Task SharedDirectory_RollbackCreatesFreshReservedSourceGeneration()
    {
        var directory = new LeaseActorDirectory();
        var migration = (IActorLeaseMigration)directory;
        var source = await directory.ActivateAsync("Room", "one", "a");
        await migration.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", "transfer-2");
        var target = await migration.TransferMigrationAsync("Room", "one", "transfer-2");

        var rollback = await migration.RollbackMigrationAsync("Room", "one", "transfer-2");

        rollback!.Value.NodeId.Should().Be("a");
        rollback.Value.IsMigrating.Should().BeTrue();
        rollback.Value.LeaseId.Should().NotBe(source.LeaseId).And.NotBe(target!.Value.LeaseId);
        (await migration.TransferMigrationAsync("Room", "one", "transfer-2")).Should().BeNull("late target confirmation must not revive a rolled-back transfer");
        (await migration.RollbackMigrationAsync("Room", "one", "transfer-2"))!.Value.LeaseId.Should().Be(rollback.Value.LeaseId);
        (await migration.CompleteMigrationAsync("Room", "one", "transfer-2"))!.Value.IsMigrating.Should().BeFalse();
    }
}
