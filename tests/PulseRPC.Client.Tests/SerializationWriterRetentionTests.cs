using System.Buffers;
using System.Reflection;
using PulseRPC.Client.Channels;
using PulseRPC.Client.Tests.Helpers;
using PulseRPC.Serialization;
using Xunit;

namespace PulseRPC.Client.Tests;

#pragma warning disable CS0618 // Verify the legacy ArrayBufferWriter rental contract.

public sealed class SerializationWriterRetentionTests
{
    [Fact]
    public void LargeWriter_MustNotBeRetainedAfterReturn()
    {
        using var channel = CreateChannel();
        var writer = Assert.IsType<ArrayBufferWriter<byte>>(channel.RentSerializationBuffer());
        writer.GetSpan(1024 * 1024);
        channel.ReturnSerializationBuffer(writer);

        Assert.Empty(CachedWriters(channel));
        var next = Assert.IsType<ArrayBufferWriter<byte>>(channel.RentSerializationBuffer());
        Assert.NotSame(writer, next);
        Assert.True(next.Capacity <= 64 * 1024);
        channel.ReturnSerializationBuffer(next);
    }

    [Fact]
    public async Task ConcurrentReturns_MustBoundActualIdleCapacityAndCount()
    {
        using var channel = CreateChannel();
        var writers = Enumerable.Range(0, 96).Select(_ =>
        {
            var writer = Assert.IsType<ArrayBufferWriter<byte>>(channel.RentSerializationBuffer());
            // WrittenCount stays zero: the retained bound must use allocated Capacity.
            writer.GetSpan(64 * 1024 - writer.Capacity);
            Assert.Equal(64 * 1024, writer.Capacity);
            return writer;
        }).ToArray();
        await Task.WhenAll(writers.Select(writer => Task.Run(() => channel.ReturnSerializationBuffer(writer))));

        var cached = CachedWriters(channel);
        Assert.InRange(cached.Length, 1, 32);
        Assert.True(cached.Sum(writer => (long)writer.Capacity) <= 256 * 1024,
            "The cache must bound actual idle bytes, not only writer count or WrittenCount.");
        Assert.All(cached, writer => Assert.InRange(writer.Capacity, 1, 64 * 1024));
        Assert.Equal(cached.Length, cached.Distinct().Count());
    }

    [Fact]
    public void SmallWriter_IsClearedAndReused()
    {
        using var channel = CreateChannel();
        var writer = Assert.IsType<ArrayBufferWriter<byte>>(channel.RentSerializationBuffer());
        writer.GetSpan(3)[..3].Fill(0xA1);
        writer.Advance(3);
        channel.ReturnSerializationBuffer(writer);

        var next = Assert.IsType<ArrayBufferWriter<byte>>(channel.RentSerializationBuffer());
        Assert.Same(writer, next);
        Assert.Equal(0, next.WrittenCount);
        Assert.Equal(new byte[3], next.GetSpan(3)[..3].ToArray());
        channel.ReturnSerializationBuffer(next);
    }

    [Fact]
    public void Dispose_ClearsIdleWriters_AndLateReturnCannotRepopulateCache()
    {
        using var channel = CreateChannel();
        var cached = channel.RentSerializationBuffer();
        var outstanding = channel.RentSerializationBuffer();
        channel.ReturnSerializationBuffer(cached);
        Assert.Single(CachedWriters(channel));

        channel.Dispose();

        Assert.Empty(CachedWriters(channel));
        channel.ReturnSerializationBuffer(outstanding);
        Assert.Empty(CachedWriters(channel));
    }

    private static TransportChannel CreateChannel()
        => new(new MockClientTransport(), PulseRPCSerializerProvider.Instance,
            new TransportChannelOptions { HeartbeatInterval = TimeSpan.Zero });

    private static ArrayBufferWriter<byte>[] CachedWriters(TransportChannel channel)
    {
        var pool = typeof(TransportChannel).GetField("_bufferWriterPool", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(channel)!;
        var items = pool.GetType().GetField("_objects", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pool);
        return Assert.IsAssignableFrom<IEnumerable<ArrayBufferWriter<byte>>>(items).ToArray();
    }
}
