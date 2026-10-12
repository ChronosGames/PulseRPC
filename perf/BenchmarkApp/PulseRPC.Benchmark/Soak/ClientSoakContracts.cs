using System.Buffers.Binary;
using PulseRPC.Server;
using PulseRPC.Server.Contexts;

namespace PulseRPC.Benchmark.Soak;

[Channel("ClientSoak")]
public interface IClientSoakHub : IPulseHub
{
    Task<byte[]> EchoAsync(byte[] payload, bool push, CancellationToken cancellationToken = default);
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
}
