using System.Buffers.Binary;
using PulseRPC.Server;
using PulseRPC.Server.Contexts;

namespace PulseRPC.Benchmark.Soak;

[Channel("ClientSoak")]
public interface IClientSoakHub : IPulseHub
{
    Task<byte[]> EchoAsync(byte[] payload, bool push, CancellationToken cancellationToken = default);
    Task<byte[]> SnapshotAsync(byte[] command, int responseBytes, CancellationToken cancellationToken = default);
}

[Channel("CLIENT")]
public interface IClientSoakReceiver : IPulseHub
{
    Task OnSignalAsync(long sequence, CancellationToken cancellationToken = default);
}

[PulseClientGeneration(typeof(IClientSoakHub))]
[PulseClientGeneration(typeof(IClientSoakReceiver))]
public partial class ClientSoakRegistration { }

public sealed class ClientSoakHub(IHubContext<IClientSoakReceiver> receivers) : IClientSoakHub
{
    internal const int CommandBytes = 64;
    internal const int MaximumResponseBytes = 64 * 1024;

    public async Task<byte[]> EchoAsync(byte[] payload, bool push, CancellationToken cancellationToken = default)
    {
        if (push)
        {
            var connection = PulseContext.CurrentConnectionId ?? throw new InvalidOperationException("Missing client connection.");
            await receivers.Clients.Single(connection)
                .OnSignalAsync(BinaryPrimitives.ReadInt64LittleEndian(payload), cancellationToken);
        }
        return payload;
    }

    public Task<byte[]> SnapshotAsync(byte[] command, int responseBytes, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(command);
        if (command.Length != CommandBytes)
            throw new ArgumentException("Snapshot commands must be exactly 64 bytes.", nameof(command));
        if (responseBytes is < CommandBytes or > MaximumResponseBytes)
            throw new ArgumentOutOfRangeException(nameof(responseBytes));
        // One business-result array per request is part of the workload, not a runtime allocation.
        // Its zero-initialized tail needs no template array or additional full-response copy.
        var response = new byte[responseBytes];
        command.CopyTo(response, 0);
        return Task.FromResult(response);
    }

    internal static bool IsSnapshotResponse(ReadOnlySpan<byte> command, ReadOnlySpan<byte> response, int responseBytes)
        => command.Length == CommandBytes && response.Length == responseBytes && response.Length >= CommandBytes
            && response[..CommandBytes].SequenceEqual(command)
            && response[CommandBytes..].IndexOfAnyExcept((byte)0) < 0;
}
