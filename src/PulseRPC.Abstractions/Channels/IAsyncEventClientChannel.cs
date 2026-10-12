using PulseRPC.Client;

namespace PulseRPC.Abstractions.Channels;

/// <summary>Optional channel capability for awaiting asynchronous receiver events.</summary>
public interface IAsyncEventClientChannel : IClientChannel
{
    /// <summary>Registers an event callback whose completion is part of ordered dispatch.</summary>
    ISubscriptionToken RegisterAsyncEventHandler(
        ushort protocolId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> handler);
}
