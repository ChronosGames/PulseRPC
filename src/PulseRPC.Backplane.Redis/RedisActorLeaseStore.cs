using System.Text;
using System.Diagnostics;
using Microsoft.Extensions.Options;
using PulseRPC.Clustering;
using PulseRPC.Abstractions.Clustering;
using StackExchange.Redis;

namespace PulseRPC.Backplane.Redis;

/// <summary>
/// 基于 Redis 单键 Lua 脚本的 <see cref="IActorLeaseStore"/> 实现。
/// </summary>
/// <remarks>
/// <para>
/// 每个 <c>(Hub, Key)</c> 使用一个带 TTL 的 Redis Hash，字段为 <c>node</c> 与 <c>lease</c>。
/// 激活、解析、续租与释放均在单个 Lua 脚本内完成，避免 owner、lease 与 TTL 被分步观察或修改。
/// </para>
/// <para>
/// 本类型不拥有也不释放注入的 <see cref="IConnectionMultiplexer"/>；应用可与 Redis Backplane
/// 共享同一个连接实例及其重连、故障转移配置。
/// </para>
/// </remarks>
public sealed class RedisActorLeaseStore : IActorLeaseStore, IActorLeaseMigration
{
    private const string ResolveScript = """
        local lease = redis.call('HMGET', KEYS[1], 'node', 'lease')
        if not lease[1] or not lease[2] then
            return {}
        end

        local ttl = redis.call('PTTL', KEYS[1])
        if ttl <= 0 and not (ttl == -1 and redis.call('HEXISTS', KEYS[1], 'migration') == 1) then
            return {}
        end

        if ttl == -1 then ttl = tonumber(redis.call('HGET', KEYS[1], 'duration')) end
        return { lease[1], lease[2], ttl, redis.call('HEXISTS', KEYS[1], 'migration') }
        """;

    private const string ActivateScript = """
        local lease = redis.call('HMGET', KEYS[1], 'node', 'lease')
        local ttl = redis.call('PTTL', KEYS[1])
        if lease[1] and lease[2] and (ttl > 0 or (ttl == -1 and redis.call('HEXISTS', KEYS[1], 'migration') == 1)) then
            if ttl == -1 then ttl = tonumber(redis.call('HGET', KEYS[1], 'duration')) end
            return { lease[1], lease[2], ttl, redis.call('HEXISTS', KEYS[1], 'migration') }
        end

        redis.call('DEL', KEYS[1])
        redis.call('HSET', KEYS[1], 'node', ARGV[1], 'lease', ARGV[2], 'duration', ARGV[3])
        redis.call('PEXPIRE', KEYS[1], ARGV[3])
        return { ARGV[1], ARGV[2], redis.call('PTTL', KEYS[1]) }
        """;

    private const string RenewScript = """
        local lease = redis.call('HMGET', KEYS[1], 'node', 'lease')
        local ttl = redis.call('PTTL', KEYS[1])
        if lease[1] == ARGV[1] and lease[2] == ARGV[2]
            and redis.call('HEXISTS', KEYS[1], 'migration') == 1 then return 1 end
        if lease[1] == ARGV[1] and lease[2] == ARGV[2] and ttl > 0 then
            redis.call('HSET', KEYS[1], 'duration', ARGV[3])
            return redis.call('PEXPIRE', KEYS[1], ARGV[3])
        end

        return 0
        """;

    private const string ReleaseScript = """
        local lease = redis.call('HMGET', KEYS[1], 'node', 'lease')
        local ttl = redis.call('PTTL', KEYS[1])
        if lease[1] == ARGV[1] and lease[2] == ARGV[2] and ttl > 0
            and redis.call('HEXISTS', KEYS[1], 'migration') == 0 then
            return redis.call('DEL', KEYS[1])
        end

        return 0
        """;

    private const string MigrationScript = """
        local state = redis.call('HMGET', KEYS[1], 'node', 'lease', 'migration', 'source', 'target')
        local ttl = redis.call('PTTL', KEYS[1])
        local operation = ARGV[1]
        local id = ARGV[2]
        if not state[1] or not state[2] or (ttl <= 0 and not (ttl == -1 and state[3])) then
            if operation == 'reserve' or operation == 'validate' then return 0 else return {} end
        end
        if operation == 'validate' then
            if state[3] == id and state[5] == ARGV[3] and state[2] ~= id .. ':rollback' then return 1 else return 0 end
        end
        if operation == 'reserve' then
            if state[1] ~= ARGV[3] or state[2] ~= ARGV[4]
                or (state[3] and (state[3] ~= id or state[5] ~= ARGV[5])) then return 0 end
            redis.call('HSET', KEYS[1], 'migration', id, 'source', ARGV[3], 'target', ARGV[5])
            if not redis.call('HGET', KEYS[1], 'duration') then redis.call('HSET', KEYS[1], 'duration', ttl) end
            redis.call('PERSIST', KEYS[1])
            return 1
        end
        if operation == 'complete' then
            if (state[3] and state[3] ~= id) or (state[2] ~= id and state[2] ~= id .. ':rollback') then return {} end
            if state[3] then redis.call('PEXPIRE', KEYS[1], redis.call('HGET', KEYS[1], 'duration')) end
            redis.call('HDEL', KEYS[1], 'migration', 'source', 'target')
            return { state[1], state[2], redis.call('PTTL', KEYS[1]), 0 }
        end
        if state[3] ~= id then return {} end
        if ttl == -1 then ttl = tonumber(redis.call('HGET', KEYS[1], 'duration')) end
        if operation == 'transfer' then
            if state[2] == id .. ':rollback' then return {} end
            redis.call('HSET', KEYS[1], 'node', state[5], 'lease', id)
            return { state[5], id, ttl, 1 }
        end
        if operation == 'rollback' then
            redis.call('HSET', KEYS[1], 'node', state[4], 'lease', id .. ':rollback')
            return { state[4], id .. ':rollback', ttl, 1 }
        end
        return {}
        """;

    private readonly IDatabase _database;
    private readonly string _keyPrefix;

    /// <summary>创建 Redis Actor 租约存储。</summary>
    public RedisActorLeaseStore(
        IConnectionMultiplexer connection,
        IOptions<RedisActorLeaseStoreOptions> options)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(options);

        var value = options.Value ?? throw new ArgumentException("Redis Actor 租约配置不能为空。", nameof(options));
        if (string.IsNullOrWhiteSpace(value.KeyPrefix))
        {
            throw new ArgumentException("Redis Actor 租约键前缀不能为空或空白。", nameof(options));
        }

        if (value.Database < -1)
        {
            throw new ArgumentOutOfRangeException(nameof(options), value.Database, "Redis 数据库编号必须为 -1 或非负数。");
        }

        _keyPrefix = value.KeyPrefix;
        _database = connection.GetDatabase(value.Database);
    }

    /// <inheritdoc/>
    public async ValueTask<ActorPlacement?> ResolveAsync(
        string hub,
        string key,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);

        var startedAt = Stopwatch.GetTimestamp();
        var result = await EvaluateAsync(
            ResolveScript,
            BuildRedisKey(hub, key),
            Array.Empty<RedisValue>(),
            cancellationToken).ConfigureAwait(false);
        return ParsePlacement(result, allowEmpty: true, startedAt);
    }

    /// <inheritdoc/>
    public async ValueTask<ActorPlacement> ActivateAsync(
        string hub,
        string key,
        string candidateNodeId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(candidateNodeId, nameof(candidateNodeId));
        var leaseMilliseconds = GetLeaseMilliseconds(leaseDuration);
        var candidateLeaseId = Guid.NewGuid().ToString("N");

        var startedAt = Stopwatch.GetTimestamp();
        var result = await EvaluateAsync(
            ActivateScript,
            BuildRedisKey(hub, key),
            new RedisValue[] { candidateNodeId, candidateLeaseId, leaseMilliseconds },
            cancellationToken).ConfigureAwait(false);
        return ParsePlacement(result, allowEmpty: false, startedAt)
            ?? throw new InvalidOperationException("Redis 激活脚本未返回 Actor 租约。");
    }

    /// <inheritdoc/>
    public async ValueTask<bool> RenewAsync(
        string hub,
        string key,
        string nodeId,
        string leaseId,
        TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(nodeId, nameof(nodeId));
        ValidateRequired(leaseId, nameof(leaseId));
        var leaseMilliseconds = GetLeaseMilliseconds(leaseDuration);

        var result = await EvaluateAsync(
            RenewScript,
            BuildRedisKey(hub, key),
            new RedisValue[] { nodeId, leaseId, leaseMilliseconds },
            cancellationToken).ConfigureAwait(false);
        return ParseBooleanResult(result, "续租");
    }

    /// <inheritdoc/>
    public async ValueTask ReleaseAsync(
        string hub,
        string key,
        string nodeId,
        string leaseId,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(nodeId, nameof(nodeId));
        ValidateRequired(leaseId, nameof(leaseId));

        var result = await EvaluateAsync(
            ReleaseScript,
            BuildRedisKey(hub, key),
            new RedisValue[] { nodeId, leaseId },
            cancellationToken).ConfigureAwait(false);
        _ = ParseBooleanResult(result, "释放");
    }

    private async Task<RedisResult> EvaluateAsync(
        string script,
        RedisKey key,
        RedisValue[] values,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var operation = _database.ScriptEvaluateAsync(
            script,
            new[] { key },
            values,
            CommandFlags.DemandMaster);
        return await operation.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ReserveMigrationAsync(string hub, string key, string sourceNodeId, string sourceLeaseId,
        string targetNodeId, string migrationId, CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(sourceNodeId, nameof(sourceNodeId));
        ValidateRequired(sourceLeaseId, nameof(sourceLeaseId));
        ValidateRequired(targetNodeId, nameof(targetNodeId));
        ValidateRequired(migrationId, nameof(migrationId));
        var result = await EvaluateAsync(MigrationScript, BuildRedisKey(hub, key),
            new RedisValue[] { "reserve", migrationId, sourceNodeId, sourceLeaseId, targetNodeId }, cancellationToken).ConfigureAwait(false);
        return ParseBooleanResult(result, "预留迁移");
    }

    /// <inheritdoc/>
    public async ValueTask<bool> ValidateMigrationAsync(string hub, string key, string targetNodeId, string migrationId,
        CancellationToken cancellationToken = default)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(targetNodeId, nameof(targetNodeId));
        ValidateRequired(migrationId, nameof(migrationId));
        var result = await EvaluateAsync(MigrationScript, BuildRedisKey(hub, key),
            new RedisValue[] { "validate", migrationId, targetNodeId }, cancellationToken).ConfigureAwait(false);
        return ParseBooleanResult(result, "验证迁移");
    }

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> TransferMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => ChangeMigrationAsync("transfer", hub, key, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> CompleteMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => ChangeMigrationAsync("complete", hub, key, migrationId, cancellationToken);

    /// <inheritdoc/>
    public ValueTask<ActorPlacement?> RollbackMigrationAsync(string hub, string key, string migrationId, CancellationToken cancellationToken = default)
        => ChangeMigrationAsync("rollback", hub, key, migrationId, cancellationToken);

    private async ValueTask<ActorPlacement?> ChangeMigrationAsync(string operation, string hub, string key,
        string migrationId, CancellationToken cancellationToken)
    {
        ValidateIdentity(hub, key);
        ValidateRequired(migrationId, nameof(migrationId));
        var startedAt = Stopwatch.GetTimestamp();
        var result = await EvaluateAsync(MigrationScript, BuildRedisKey(hub, key),
            new RedisValue[] { operation, migrationId }, cancellationToken).ConfigureAwait(false);
        return ParsePlacement(result, allowEmpty: true, startedAt);
    }

    private RedisKey BuildRedisKey(string hub, string key)
        => $"{_keyPrefix}:actor-leases:{EncodeKeyPart(hub)}:{EncodeKeyPart(key)}";

    private static string EncodeKeyPart(string value)
        => Convert.ToBase64String(Encoding.UTF8.GetBytes(value))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');

    private static ActorPlacement? ParsePlacement(RedisResult result, bool allowEmpty, long startedAt)
    {
        if (result.IsNull || result.Length == 0)
        {
            if (allowEmpty)
            {
                return null;
            }

            throw new InvalidOperationException("Redis Actor 租约脚本返回了空结果。");
        }

        RedisResult[]? values;
        try
        {
            values = (RedisResult[]?)result;
        }
        catch (Exception ex) when (ex is InvalidCastException or InvalidOperationException)
        {
            throw new InvalidOperationException("Redis Actor 租约脚本返回值不是数组。", ex);
        }

        if (values is null)
        {
            throw new InvalidOperationException("Redis Actor 租约脚本返回值不是数组。");
        }

        if (values.Length is not 3 and not 4)
        {
            throw new InvalidOperationException($"Redis Actor 租约脚本返回了 {values.Length} 个字段，预期为 3 个。");
        }

        var nodeId = (string?)values[0];
        var leaseId = (string?)values[1];
        var ttlMilliseconds = (long)values[2];
        var migrating = values.Length == 4 && (long)values[3] != 0;
        if (string.IsNullOrWhiteSpace(nodeId)
            || string.IsNullOrWhiteSpace(leaseId)
            || ttlMilliseconds <= 0)
        {
            throw new InvalidOperationException("Redis Actor 租约脚本返回了无效的 owner、lease 或 TTL。");
        }

        // Redis reports TTL at script execution, not at response receipt. Deduct the
        // entire round trip conservatively so a delayed response never extends ownership.
        var observedAtUtcTicks = DateTime.UtcNow.Ticks;
        var remainingTicks = Math.Min(ttlMilliseconds, long.MaxValue / TimeSpan.TicksPerMillisecond)
            * TimeSpan.TicksPerMillisecond - Stopwatch.GetElapsedTime(startedAt).Ticks;
        if (remainingTicks <= 0)
        {
            if (allowEmpty) return null;
            throw new TimeoutException("The Redis Actor lease expired before its response was received.");
        }
        var expiresAt = observedAtUtcTicks + Math.Min(remainingTicks, DateTime.MaxValue.Ticks - observedAtUtcTicks);
        return new ActorPlacement(nodeId, leaseId, expiresAt, migrating);
    }

    private static bool ParseBooleanResult(RedisResult result, string operation)
    {
        if (result.IsNull)
        {
            throw new InvalidOperationException($"Redis Actor 租约{operation}脚本返回了空结果。");
        }

        long value;
        try
        {
            value = (long)result;
        }
        catch (Exception ex) when (ex is InvalidCastException or InvalidOperationException)
        {
            throw new InvalidOperationException($"Redis Actor 租约{operation}脚本返回值不是整数。", ex);
        }

        return value switch
        {
            0 => false,
            1 => true,
            _ => throw new InvalidOperationException($"Redis Actor 租约{operation}脚本返回了无效状态 {value}。"),
        };
    }

    private static long GetLeaseMilliseconds(TimeSpan leaseDuration)
    {
        if (leaseDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "Actor 租约时长必须大于零。");
        }

        var milliseconds = leaseDuration.Ticks / TimeSpan.TicksPerMillisecond;
        if (leaseDuration.Ticks % TimeSpan.TicksPerMillisecond != 0)
        {
            milliseconds++;
        }

        return milliseconds;
    }

    private static void ValidateIdentity(string hub, string key)
    {
        ValidateRequired(hub, nameof(hub));
        ValidateRequired(key, nameof(key));
    }

    private static void ValidateRequired(string value, string parameterName)
    {
        ArgumentNullException.ThrowIfNull(value, parameterName);
        if (string.IsNullOrWhiteSpace(value))
        {
            throw new ArgumentException("值不能为空或空白。", parameterName);
        }
    }
}
