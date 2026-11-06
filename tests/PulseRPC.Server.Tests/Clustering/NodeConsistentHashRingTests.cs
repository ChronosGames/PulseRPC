using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using PulseRPC.Server.Clustering;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

/// <summary>
/// 回归测试：<see cref="NodeConsistentHashRing"/> 对任意 Key 的属主解析必须确定且跨环实例一致
/// （§P4：静态成员 + 一致性哈希，全部节点各自构建的哈希环必须对同一 Key 算出相同属主）。
/// </summary>
public class NodeConsistentHashRingTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(150)]
    public void GetOwner_MustPreserveExistingHashPlacement(int virtualNodes)
    {
        var nodes = new[] { "node-a", "node-b", "节点-c" };
        var ring = new NodeConsistentHashRing(nodes, virtualNodes);
        var legacy = new SortedDictionary<ulong, string>();
        foreach (var node in nodes.OrderBy(n => n, StringComparer.Ordinal))
            for (var v = 0; v < virtualNodes; v++)
                legacy[Hash($"{node}#{v}")] = node;

        var keys = Enumerable.Range(0, 4096).Select(i => $"RoomHub|房间-{i}")
            .Concat(new[] { "", "node-a#0", "节点-c#0", new string('x', 256), new string('房', 256), "\uD800" });
        foreach (var key in keys)
        {
            var hash = Hash(key);
            var expected = legacy.FirstOrDefault(p => p.Key >= hash).Value ?? legacy.First().Value;
            ring.GetOwner(key).Should().Be(expected, $"placement must remain stable for '{key}'");
        }

        static ulong Hash(string key) => System.IO.Hashing.XxHash64.HashToUInt64(System.Text.Encoding.UTF8.GetBytes(key));
    }

    [Fact]
    public void GetOwner_ShortKeys_MustNotAllocatePerLookup()
    {
        var ring = new NodeConsistentHashRing(new[] { "node-a", "node-b", "node-c" });
        var keys = new[] { "RoomHub|room-42", "RoomHub|房间-42", "" };
        for (var i = 0; i < 1024; i++) ring.GetOwner(keys[i % keys.Length]);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10000; i++) ring.GetOwner(keys[i % keys.Length]);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        allocated.Should().Be(0, "routing a short key must not allocate a tree traversal stack or UTF-8 array");
    }

    [Fact]
    public void GetOwner_SameKey_MustAlwaysResolveToSameNode()
    {
        var ring = new NodeConsistentHashRing(new[] { "node-a", "node-b", "node-c" });

        var first = ring.GetOwner("room-42");
        var second = ring.GetOwner("room-42");

        second.Should().Be(first);
    }

    [Fact]
    public void GetOwner_DifferentRingInstances_WithSameNodes_MustAgreeOnOwner()
    {
        // 模拟集群内每个节点各自独立构建一份哈希环：只要节点集合相同，结果必须一致（无需协调）。
        var ringOnNodeA = new NodeConsistentHashRing(new[] { "node-a", "node-b", "node-c" });
        var ringOnNodeB = new NodeConsistentHashRing(new[] { "node-c", "node-a", "node-b" });

        foreach (var key in new[] { "room-1", "room-2", "actor-xyz", "guild-99" })
        {
            ringOnNodeA.GetOwner(key).Should().Be(ringOnNodeB.GetOwner(key), $"Key='{key}' 在两个环实例上应算出相同属主");
        }
    }

    [Fact]
    public void GetOwner_MustOnlyReturnKnownNodes()
    {
        var nodes = new[] { "node-a", "node-b", "node-c" };
        var ring = new NodeConsistentHashRing(nodes);

        foreach (var key in Enumerable.Range(0, 200).Select(i => $"key-{i}"))
        {
            ring.GetOwner(key).Should().BeOneOf(nodes);
        }
    }

    [Fact]
    public void GetOwner_ManyKeys_MustDistributeAcrossAllNodes()
    {
        var nodes = new[] { "node-a", "node-b", "node-c" };
        var ring = new NodeConsistentHashRing(nodes);

        var counts = new Dictionary<string, int>();
        foreach (var key in Enumerable.Range(0, 3000).Select(i => $"key-{i}"))
        {
            var owner = ring.GetOwner(key);
            counts[owner] = counts.GetValueOrDefault(owner) + 1;
        }

        counts.Keys.Should().BeEquivalentTo(nodes, "大量随机 Key 应覆盖到全部节点");
        counts.Values.Should().OnlyContain(c => c > 0);
    }

    [Fact]
    public void Constructor_EmptyNodeList_MustThrow()
    {
        var act = () => new NodeConsistentHashRing(Array.Empty<string>());

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Constructor_DuplicateAndEmptyEntries_MustBeIgnored()
    {
        var ring = new NodeConsistentHashRing(new[] { "node-a", "node-a", "", "node-b" });

        ring.Nodes.Should().BeEquivalentTo(new[] { "node-a", "node-b" });
    }

    [Fact]
    public void GetOwner_NodeSetChange_OnlyAffectsFractionOfKeys()
    {
        // 一致性哈希的核心特性：新增一个节点后，大部分 Key 的属主应保持不变（少数 Key 迁移到新节点）。
        var before = new NodeConsistentHashRing(new[] { "node-a", "node-b", "node-c" });
        var after = new NodeConsistentHashRing(new[] { "node-a", "node-b", "node-c", "node-d" });

        var keys = Enumerable.Range(0, 1000).Select(i => $"key-{i}").ToArray();
        var unchanged = keys.Count(k => before.GetOwner(k) == after.GetOwner(k));

        // 4 节点中新增 1 个，理论上约 75% 保持不变；放宽阈值以避免哈希分布抖动导致的脆弱断言。
        unchanged.Should().BeGreaterThan((int)(keys.Length * 0.5));
    }
}
