using System.Buffers;
using PulseRPC.Channels;

namespace PulseRPC.Client.Channels;

internal sealed class TypedResponseContext : ResponseContext
{
    private readonly TaskCompletionSource<OwnedResponse> _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<OwnedResponse> Task => _completion.Task;

    internal bool TryComplete(ReadOnlyMemory<byte> payload, ref IMemoryOwner<byte>? owner)
    {
        if (!_completion.TrySetResult(new OwnedResponse(payload, owner))) return false;
        owner = null;
        return true;
    }

    internal bool TryFail(Exception exception) => _completion.TrySetException(exception);
    internal bool TryCancel(CancellationToken token) => _completion.TrySetCanceled(token);

    internal async Task ReleaseResponseAsync()
    {
        // A response can win the dictionary race before its request's send fails.
        try { (await Task.ConfigureAwait(false)).Dispose(); }
        catch { }
    }
}

internal sealed class OwnedResponse : IDisposable
{
    private IMemoryOwner<byte>? _owner;
    internal ReadOnlyMemory<byte> Payload { get; }

    internal OwnedResponse(ReadOnlyMemory<byte> payload, IMemoryOwner<byte>? owner)
    {
        Payload = payload;
        _owner = owner;
    }

    public void Dispose() => Interlocked.Exchange(ref _owner, null)?.Dispose();
}
