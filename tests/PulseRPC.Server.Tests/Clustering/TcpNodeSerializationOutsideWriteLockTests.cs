using System.Buffers;
using System.Net.Sockets;
using System.Reflection;
using FluentAssertions;
using PulseRPC.Benchmark.Clustering;
using PulseRPC.Server.Clustering;
using PulseRPC.Shared.Tcp;
using Xunit;

namespace PulseRPC.Server.Tests.Clustering;

public sealed class TcpNodeSerializationOutsideWriteLockTests
{
    [Fact]
    public async Task SerializeCallback_MustRunWhileAnotherWriteStillHoldsTheConnectionWriteLock()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        await using var topology = await ThreeNodeTcpTopology.StartAsync(cancellationToken: timeout.Token);
        var owner = (TcpNodeTransport)topology.GetNodeTransport(ThreeNodeTcpTopology.NodeB);
        var (connection, client) = await AcquireConnectionAsync(owner, timeout.Token);
        using var original = GetClientField<NetworkStream>(client, "_stream");
        using var stream = new GatedWriteStream(GetClientField<Socket>(client, "_socket"));
        SetStream(client, stream);

        var blockedWrite = client.SendSerializedNodeFrameAsync((writer, _) => writer.Write(new byte[] { 1 }), timeout.Token);
        await stream.Entered.Task.WaitAsync(timeout.Token);

        // The write lock is now held by the blocked frame. Serialization of the next frame
        // only needs a write slot; it must not wait for the lock.
        var serialized = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondWrite = client.SendSerializedNodeFrameAsync((writer, _) =>
        {
            writer.Write(new byte[] { 2, 3 });
            serialized.TrySetResult();
        }, timeout.Token);
        try
        {
            var completed = await Task.WhenAny(serialized.Task, Task.Delay(TimeSpan.FromSeconds(3), timeout.Token));
            completed.Should().BeSameAs(serialized.Task, "serialization must not queue behind the in-flight write");
            stream.WriteCalls.Should().Be(1, "the second frame may be serialized but not written while the lock is held");
            secondWrite.IsCompleted.Should().BeFalse();
        }
        finally
        {
            stream.Release();
            await Task.WhenAll(blockedWrite, secondWrite).WaitAsync(timeout.Token);
            await connection.CloseAsync().WaitAsync(timeout.Token);
        }

        stream.WriteCalls.Should().Be(2);
        (await blockedWrite).Should().BeTrue();
        (await secondWrite).Should().BeTrue();
    }

    private static async Task<(TcpNodeTransportConnection Connection, TcpNodeClient Client)> AcquireConnectionAsync(
        TcpNodeTransport owner, CancellationToken token)
    {
        var operation = typeof(TcpNodeTransport).GetMethod("GetPeerAsync", BindingFlags.Instance | BindingFlags.NonPublic)!
            .Invoke(owner, new object[] { ThreeNodeTcpTopology.NodeC, token })!;
        var task = (Task)operation.GetType().GetMethod("AsTask")!.Invoke(operation, null)!;
        await task.WaitAsync(token);
        var peer = task.GetType().GetProperty("Result")!.GetValue(task)!;
        var connection = (TcpNodeTransportConnection)peer.GetType().GetProperty("Connection")!.GetValue(peer)!;
        var client = (TcpNodeClient)typeof(TcpNodeTransportConnection)
            .GetField("_transport", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(connection)!;
        return (connection, client);
    }

    private static T GetClientField<T>(TcpNodeClient client, string name)
        => (T)typeof(TcpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(client)!;

    private static void SetStream(TcpNodeClient client, NetworkStream stream)
        => typeof(TcpTransport).GetField("_stream", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(client, stream);

    private sealed class GatedWriteStream(Socket socket) : NetworkStream(socket, ownsSocket: false)
    {
        private readonly TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _writeCalls;
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int WriteCalls => Volatile.Read(ref _writeCalls);
        public void Release() => _gate.TrySetResult();

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref _writeCalls);
            Entered.TrySetResult();
            return new ValueTask(_gate.Task);
        }
    }
}
