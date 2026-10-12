using FluentAssertions;
using Microsoft.Extensions.Options;
using PulseRPC.Backplane.Redis;
using StackExchange.Redis;
using Xunit;

namespace PulseRPC.Backplane.Redis.Tests;

internal sealed class RedisIntegrationFactAttribute : FactAttribute
{
    internal const string ConnectionStringEnvironmentVariable = "PULSERPC_TEST_REDIS";

    public RedisIntegrationFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(ConnectionStringEnvironmentVariable)))
        {
            Skip = $"设置 {ConnectionStringEnvironmentVariable} 后才运行真实 Redis 集成测试。";
        }
    }
}

public sealed class RedisActorLeaseStoreIntegrationTests
{
    [RedisIntegrationFact]
    public async Task RealRedis_MigrationReservationSurvivesOriginalTtl_AndCommitRestartsExpiry()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(
            RedisIntegrationFactAttribute.ConnectionStringEnvironmentVariable)!);
        var store = new RedisActorLeaseStore(connection,
            Options.Create(new RedisActorLeaseStoreOptions { KeyPrefix = $"pulserpc-tests:{Guid.NewGuid():N}" }));
        var duration = TimeSpan.FromMilliseconds(300);
        var source = await store.ActivateAsync("Room", "one", "a", duration);
        var id = Guid.NewGuid().ToString("N");
        (await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", id)).Should().BeTrue();
        await Task.Delay(450);
        var contender = await store.ActivateAsync("Room", "one", "c", duration);
        contender.NodeId.Should().Be("a", "migration must preserve the snapshot reservation across the original TTL");
        contender.IsMigrating.Should().BeTrue();
        contender.ExpiresAtUtcTicks.Should().BeLessThan(DateTime.UtcNow.AddSeconds(1).Ticks,
            "a persistent shared reservation must still give local actors a finite execution deadline");
        var target = (await store.TransferMigrationAsync("Room", "one", id))!.Value;
        target.IsMigrating.Should().BeTrue();
        target.ExpiresAtUtcTicks.Should().BeLessThan(DateTime.UtcNow.AddSeconds(1).Ticks);
        await Task.Delay(450);
        (await store.ResolveAsync("Room", "one"))!.Value.LeaseId.Should().Be(target.LeaseId);

        var committed = (await store.CompleteMigrationAsync("Room", "one", id))!.Value;
        committed.IsMigrating.Should().BeFalse();
        committed.ExpiresAtUtcTicks.Should().BeLessThan(DateTime.UtcNow.AddSeconds(1).Ticks);
        await Task.Delay(450);
        var replacement = await store.ActivateAsync("Room", "one", "c", duration);
        replacement.NodeId.Should().Be("c", "normal finite lease expiry must resume after publication");
        await store.ReleaseAsync("Room", "one", replacement.NodeId, replacement.LeaseId);
    }

    [RedisIntegrationFact]
    public async Task RealRedis_MigrationCommit_PreservesReservationAndFencesSource()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(
            RedisIntegrationFactAttribute.ConnectionStringEnvironmentVariable)!);
        var store = new RedisActorLeaseStore(connection,
            Options.Create(new RedisActorLeaseStoreOptions { KeyPrefix = $"pulserpc-tests:{Guid.NewGuid():N}" }));
        var duration = TimeSpan.FromSeconds(10);
        var source = await store.ActivateAsync("Room", "one", "a", duration);
        var id = Guid.NewGuid().ToString("N");
        (await store.ReserveMigrationAsync("Room", "one", "a", "stale", "b", id)).Should().BeFalse();
        (await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", id)).Should().BeTrue();
        (await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", id)).Should().BeTrue();
        (await store.ValidateMigrationAsync("Room", "one", "b", id)).Should().BeTrue();
        (await store.ValidateMigrationAsync("Room", "one", "c", id)).Should().BeFalse();
        (await store.ValidateMigrationAsync("Room", "one", "b", "other")).Should().BeFalse();
        (await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "c", "other")).Should().BeFalse();
        await store.ReleaseAsync("Room", "one", "a", source.LeaseId);
        var blocked = await store.ActivateAsync("Room", "one", "c", duration);
        blocked.NodeId.Should().Be("a");
        blocked.IsMigrating.Should().BeTrue();
        (await store.TransferMigrationAsync("Room", "one", "other")).Should().BeNull();

        var target = (await store.TransferMigrationAsync("Room", "one", id))!.Value;
        target.NodeId.Should().Be("b");
        target.LeaseId.Should().NotBe(source.LeaseId);
        target.IsMigrating.Should().BeTrue();
        (await store.TransferMigrationAsync("Room", "one", id))!.Value.LeaseId.Should().Be(target.LeaseId);
        (await store.RenewAsync("Room", "one", "a", source.LeaseId, duration)).Should().BeFalse();
        var committed = (await store.CompleteMigrationAsync("Room", "one", id))!.Value;
        committed.IsMigrating.Should().BeFalse();
        (await store.CompleteMigrationAsync("Room", "one", id))!.Value.LeaseId.Should().Be(committed.LeaseId);
        (await store.RollbackMigrationAsync("Room", "one", id)).Should().BeNull();
        await store.ReleaseAsync("Room", "one", committed.NodeId, committed.LeaseId);
    }

    [RedisIntegrationFact]
    public async Task RealRedis_MigrationRollback_RejectsLateTransferAndBothOldLeases()
    {
        using var connection = await ConnectionMultiplexer.ConnectAsync(Environment.GetEnvironmentVariable(
            RedisIntegrationFactAttribute.ConnectionStringEnvironmentVariable)!);
        var store = new RedisActorLeaseStore(connection,
            Options.Create(new RedisActorLeaseStoreOptions { KeyPrefix = $"pulserpc-tests:{Guid.NewGuid():N}" }));
        var duration = TimeSpan.FromSeconds(10);
        var source = await store.ActivateAsync("Room", "one", "a", duration);
        var id = Guid.NewGuid().ToString("N");
        (await store.ReserveMigrationAsync("Room", "one", "a", source.LeaseId, "b", id)).Should().BeTrue();
        var target = (await store.TransferMigrationAsync("Room", "one", id))!.Value;
        var rollback = (await store.RollbackMigrationAsync("Room", "one", id))!.Value;
        rollback.NodeId.Should().Be("a");
        rollback.IsMigrating.Should().BeTrue();
        rollback.LeaseId.Should().NotBe(source.LeaseId).And.NotBe(target.LeaseId);
        (await store.ValidateMigrationAsync("Room", "one", "b", id)).Should().BeFalse();
        (await store.RollbackMigrationAsync("Room", "one", id))!.Value.LeaseId.Should().Be(rollback.LeaseId);
        (await store.TransferMigrationAsync("Room", "one", id)).Should().BeNull();
        (await store.RenewAsync("Room", "one", "a", source.LeaseId, duration)).Should().BeFalse();
        (await store.RenewAsync("Room", "one", "b", target.LeaseId, duration)).Should().BeFalse();
        var committed = (await store.CompleteMigrationAsync("Room", "one", id))!.Value;
        committed.NodeId.Should().Be("a");
        committed.IsMigrating.Should().BeFalse();
        (await store.CompleteMigrationAsync("Room", "one", id))!.Value.LeaseId.Should().Be(committed.LeaseId);
        await store.ReleaseAsync("Room", "one", committed.NodeId, committed.LeaseId);
    }

    [RedisIntegrationFact]
    public async Task RealRedis_EnforcesCasRenewReleaseAndTtlTakeover()
    {
        var connectionString = Environment.GetEnvironmentVariable(
            RedisIntegrationFactAttribute.ConnectionStringEnvironmentVariable)!;
        using var connection = await ConnectionMultiplexer.ConnectAsync(connectionString);
        var prefix = $"pulserpc-tests:{Guid.NewGuid():N}";
        var options = Options.Create(new RedisActorLeaseStoreOptions { KeyPrefix = prefix });
        var storeA = new RedisActorLeaseStore(connection, options);
        var storeB = new RedisActorLeaseStore(connection, options);

        var contenders = await Task.WhenAll(
            Enumerable.Range(0, 64)
                .Select(index => (index % 2 == 0 ? storeA : storeB)
                    .ActivateAsync(
                        "RoomHub",
                        "room-race",
                        $"node-{index}",
                        TimeSpan.FromSeconds(5))
                    .AsTask()));

        contenders.Select(item => item.NodeId).Distinct(StringComparer.Ordinal).Should().ContainSingle();
        contenders.Select(item => item.LeaseId).Distinct(StringComparer.Ordinal).Should().ContainSingle();
        var winner = contenders[0];

        (await storeB.RenewAsync(
            "RoomHub", "room-race", "wrong-node", winner.LeaseId, TimeSpan.FromSeconds(5))).Should().BeFalse();
        await storeB.ReleaseAsync("RoomHub", "room-race", winner.NodeId, "wrong-lease");
        var stillOwned = (await storeA.ResolveAsync("RoomHub", "room-race"))!.Value;
        stillOwned.NodeId.Should().Be(winner.NodeId);
        stillOwned.LeaseId.Should().Be(winner.LeaseId);

        (await storeB.RenewAsync(
            "RoomHub", "room-race", winner.NodeId, winner.LeaseId, TimeSpan.FromSeconds(5))).Should().BeTrue();
        await storeA.ReleaseAsync("RoomHub", "room-race", winner.NodeId, winner.LeaseId);
        (await storeB.ResolveAsync("RoomHub", "room-race")).Should().BeNull();

        var expiring = await storeA.ActivateAsync(
            "RoomHub", "room-expiring", "node-old", TimeSpan.FromMilliseconds(150));
        await Task.Delay(350);
        var replacement = await storeB.ActivateAsync(
            "RoomHub", "room-expiring", "node-new", TimeSpan.FromSeconds(2));

        replacement.NodeId.Should().Be("node-new");
        replacement.LeaseId.Should().NotBe(expiring.LeaseId);
        await storeB.ReleaseAsync("RoomHub", "room-expiring", replacement.NodeId, replacement.LeaseId);
    }
}
