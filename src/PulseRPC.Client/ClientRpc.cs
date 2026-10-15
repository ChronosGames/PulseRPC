using MemoryPack;
using PulseRPC.Client.Channels;

namespace PulseRPC.Client;

/// <summary>Strongly typed calls used by generated Hub proxies.</summary>
public static class ClientRpc
{
    /// <summary>Serializes a request and deserializes its response within the channel's buffer lifetime.</summary>
    /// <typeparam name="TRequest">The MemoryPack request type.</typeparam>
    /// <typeparam name="TResponse">The MemoryPack response type.</typeparam>
    /// <param name="channel">The client channel.</param>
    /// <param name="hub">The canonical Hub name.</param>
    /// <param name="protocolId">The method protocol identifier.</param>
    /// <param name="request">The request value.</param>
    /// <param name="cancellationToken">The call cancellation token.</param>
    /// <returns>The deserialized response.</returns>
    public static ValueTask<TResponse> InvokeAsync<TRequest, TResponse>(
        IClientChannel channel, string hub, ushort protocolId, TRequest request,
        CancellationToken cancellationToken = default)
    {
        Validate(channel, hub, cancellationToken);
        return channel is TransportChannel transport
            ? transport.InvokeTypedAsync<TRequest, TResponse>(hub, protocolId, request, cancellationToken)
            : InvokeFallbackAsync<TRequest, TResponse>(GetAddressedChannel(channel), hub, protocolId, request, cancellationToken);
    }

    /// <summary>Serializes and sends a one-way command.</summary>
    /// <typeparam name="TRequest">The MemoryPack command type.</typeparam>
    /// <param name="channel">The client channel.</param>
    /// <param name="hub">The canonical Hub name.</param>
    /// <param name="protocolId">The method protocol identifier.</param>
    /// <param name="request">The command value.</param>
    /// <param name="cancellationToken">The send cancellation token.</param>
    /// <returns>A task that completes after the send finishes.</returns>
    public static ValueTask SendAsync<TRequest>(
        IClientChannel channel, string hub, ushort protocolId, TRequest request,
        CancellationToken cancellationToken = default)
    {
        Validate(channel, hub, cancellationToken);
        return channel is TransportChannel transport
            ? transport.SendTypedCommandAsync(hub, protocolId, request, cancellationToken)
            : GetAddressedChannel(channel).SendHubCommandAsync(
                hub, protocolId, MemoryPackSerializer.Serialize(request), cancellationToken);
    }

    private static async ValueTask<TResponse> InvokeFallbackAsync<TRequest, TResponse>(
        IHubAddressedClientChannel channel, string hub, ushort protocolId, TRequest request,
        CancellationToken cancellationToken)
    {
        // Custom channels may consume the input until their raw call completes.
        var payload = MemoryPackSerializer.Serialize(request);
        var response = await channel.InvokeHubRawAsync(hub, protocolId, payload, cancellationToken);
        return MemoryPackSerializer.Deserialize<TResponse>(response.Span)!;
    }

    private static IHubAddressedClientChannel GetAddressedChannel(IClientChannel channel)
        => channel as IHubAddressedClientChannel
            ?? throw new InvalidOperationException("Generated PulseRPC stubs require IHubAddressedClientChannel for strict Hub routing.");

    private static void Validate(IClientChannel channel, string hub, CancellationToken token)
    {
        if (channel is null) throw new ArgumentNullException(nameof(channel));
        if (string.IsNullOrWhiteSpace(hub)) throw new ArgumentException("Canonical Hub cannot be empty.", nameof(hub));
        token.ThrowIfCancellationRequested();
    }
}
