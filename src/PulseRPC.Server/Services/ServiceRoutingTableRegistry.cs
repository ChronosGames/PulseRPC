using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using PulseRPC.Server.Services;

namespace PulseRPC.Server;

/// <summary>
/// 服务路由表注册中心，用于组合各程序集由 Source Generator 生成的路由表。
/// </summary>
public static class ServiceRoutingTableRegistry
{
    private static readonly Lock _lock = new();
    private static IServiceRoutingTable[] _routingTables = Array.Empty<IServiceRoutingTable>();
    private static readonly IServiceRoutingTable _compositeRoutingTable = new CompositeServiceRoutingTable();

    /// <summary>获取所有已注册路由表的组合视图。</summary>
    public static IServiceRoutingTable? Instance
    {
        get => GetSnapshot().Length == 0 ? null : _compositeRoutingTable;
    }

    /// <summary>检查是否至少注册了一个路由表。</summary>
    public static bool IsRegistered => Instance is not null;

    /// <summary>注册当前程序集生成的路由表。</summary>
    public static void Register(IServiceRoutingTable routingTable)
    {
        ArgumentNullException.ThrowIfNull(routingTable);

        using (_lock.EnterScope())
        {
            if (Array.IndexOf(_routingTables, routingTable) >= 0)
            {
                return;
            }

            var snapshot = new IServiceRoutingTable[_routingTables.Length + 1];
            _routingTables.CopyTo(snapshot, 0);
            snapshot[^1] = routingTable;
            Volatile.Write(ref _routingTables, snapshot);
            System.Diagnostics.Debug.WriteLine($"[PulseRPC] ServiceRoutingTable registered: {routingTable.GetType().FullName}");
        }
    }

    /// <summary>清除注册（仅用于测试）。</summary>
    internal static void Clear()
    {
        using (_lock.EnterScope())
        {
            Volatile.Write(ref _routingTables, Array.Empty<IServiceRoutingTable>());
        }
    }

    private static IServiceRoutingTable[] GetSnapshot()
        => Volatile.Read(ref _routingTables);

    private sealed class CompositeServiceRoutingTable : IServiceRoutingTable
    {
        public bool IsProtocolIdValid(string hub, ushort protocolId)
        {
            foreach (var routingTable in GetSnapshot())
            {
                if (routingTable.IsProtocolIdValid(hub, protocolId))
                {
                    return true;
                }
            }

            return false;
        }

        public ReadOnlySpan<ushort> EnumerateProtocolIds()
        {
            var protocolIds = new HashSet<ushort>();
            foreach (var routingTable in GetSnapshot())
            {
                foreach (var protocolId in routingTable.EnumerateProtocolIds())
                {
                    protocolIds.Add(protocolId);
                }
            }

            return protocolIds.ToArray();
        }

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            ushort protocolId,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => ResolveByProtocolId(protocolId).RouteByProtocolIdAsync(
                serviceProvider,
                protocolId,
                data,
                cancellationToken);

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            string hub,
            ushort protocolId,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => ResolveByHub(hub, protocolId).RouteByProtocolIdAsync(
                serviceProvider,
                hub,
                protocolId,
                data,
                cancellationToken);

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            ushort protocolId,
            string serviceKey,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => ResolveByProtocolId(protocolId).RouteByProtocolIdAsync(
                serviceProvider,
                protocolId,
                serviceKey,
                data,
                cancellationToken);

        public ValueTask<object?> RouteByProtocolIdAsync(
            IServiceProvider serviceProvider,
            string hub,
            ushort protocolId,
            string serviceKey,
            ReadOnlyMemory<byte> data,
            CancellationToken cancellationToken = default)
            => ResolveByHub(hub, protocolId).RouteByProtocolIdAsync(
                serviceProvider,
                hub,
                protocolId,
                serviceKey,
                data,
                cancellationToken);

        private static IServiceRoutingTable ResolveByHub(string hub, ushort protocolId)
            => ResolveSingle(hub, protocolId, byHub: true);

        private static IServiceRoutingTable ResolveByProtocolId(ushort protocolId)
            => ResolveSingle(null, protocolId, byHub: false);

        private static IServiceRoutingTable ResolveSingle(
            string? hub, ushort protocolId, bool byHub)
        {
            IServiceRoutingTable? match = null;
            var duplicate = false;
            foreach (var routingTable in GetSnapshot())
            {
                if (!(byHub ? routingTable.IsProtocolIdValid(hub!, protocolId) : ContainsProtocolId(routingTable, protocolId)))
                {
                    continue;
                }

                if (match is not null)
                {
                    duplicate = true;
                    break;
                }

                match = routingTable;
            }

            if (match is not null && !duplicate) return match;
            var routeDescription = byHub
                ? $"canonical Hub '{hub}' and protocol ID 0x{protocolId:X4}"
                : $"protocol ID 0x{protocolId:X4}";
            if (duplicate)
                throw new InvalidOperationException(
                    $"Multiple generated service routing tables contain {routeDescription}. " +
                    "Use unique canonical Hub names and protocol IDs for composed assemblies.");
            throw new ProtocolIdNotFoundException($"No generated service routing table contains {routeDescription}.");
        }

        private static bool ContainsProtocolId(IServiceRoutingTable routingTable, ushort protocolId)
        {
            foreach (var candidate in routingTable.EnumerateProtocolIds())
            {
                if (candidate == protocolId)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
