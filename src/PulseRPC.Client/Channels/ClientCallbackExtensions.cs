using PulseRPC.Abstractions.Channels;

namespace PulseRPC.Client;

/// <summary>Registers receiver callbacks with optional game or UI thread dispatch.</summary>
public static class ClientCallbackExtensions
{
    /// <summary>
    /// Registers an awaited event callback. A supplied context owns callback execution;
    /// null uses the channel worker. Custom channels must support asynchronous events.
    /// </summary>
    public static ISubscriptionToken RegisterEventHandlerAsync(
        this IClientChannel channel,
        ushort protocolId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask> deserializeAndInvoke,
        SynchronizationContext? synchronizationContext = null)
    {
        if (channel is null) throw new ArgumentNullException(nameof(channel));
        if (deserializeAndInvoke is null) throw new ArgumentNullException(nameof(deserializeAndInvoke));
        if (channel is not IAsyncEventClientChannel asynchronousChannel)
            throw new NotSupportedException("Receiver events require an IAsyncEventClientChannel.");

        return asynchronousChannel.RegisterAsyncEventHandler(protocolId, synchronizationContext is null
            ? deserializeAndInvoke
            : async (data, token) =>
            {
                await InvokeOnContextAsync(synchronizationContext, async () =>
                {
                    await deserializeAndInvoke(data, token);
                    return true;
                }, token).ConfigureAwait(false);
            });
    }

    /// <summary>Registers a reverse RPC callback on the supplied context; null uses the channel worker.</summary>
    public static ISubscriptionToken RegisterRequestHandler(
        this IClientChannel channel,
        ushort protocolId,
        Func<ReadOnlyMemory<byte>, CancellationToken, ValueTask<ReadOnlyMemory<byte>>> handler,
        SynchronizationContext? synchronizationContext)
    {
        if (channel is null) throw new ArgumentNullException(nameof(channel));
        if (handler is null) throw new ArgumentNullException(nameof(handler));
        return channel.RegisterRequestHandler(protocolId, synchronizationContext is null
            ? handler
            : (data, token) => new ValueTask<ReadOnlyMemory<byte>>(
                InvokeOnContextAsync(synchronizationContext, () => handler(data, token), token)));
    }

    private static async Task<T> InvokeOnContextAsync<T>(
        SynchronizationContext context, Func<ValueTask<T>> callback, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (ReferenceEquals(context, SynchronizationContext.Current))
            return await callback();

        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = 0;
        // Cancellation may remove a queued callback, but must not let later events
        // overtake a callback that has already started executing.
        using var registration = token.Register(() =>
        {
            if (Interlocked.CompareExchange(ref started, 2, 0) == 0)
                completion.TrySetCanceled(token);
        });
        context.Post(async _ =>
        {
            if (Interlocked.CompareExchange(ref started, 1, 0) != 0) return;
            try { completion.TrySetResult(await callback()); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { completion.TrySetCanceled(token); }
            catch (Exception error) { completion.TrySetException(error); }
        }, null);
        return await completion.Task.ConfigureAwait(false);
    }
}
