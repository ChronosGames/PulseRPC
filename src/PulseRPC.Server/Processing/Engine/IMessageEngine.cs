using PulseRPC.Messaging;
using PulseRPC.Server.Transport;

namespace PulseRPC.Server.Processing.Engine;

public interface IMessageEngine
{
    Task StartAsync(CancellationToken cancellationToken);

    Task StopAsync();


    void RegisterConnection(IServerChannel channel);


    void UnregisterConnection(IServerChannel channel);


    bool TryEnqueueMessage(IServerChannel sourceChannel, MessagePacketHolder message);

    EngineStatistics GetStatistics();
}
