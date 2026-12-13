using Microsoft.Extensions.Logging;
using PulseRPC.Messaging;
using PulseRPC.Server.Transport;

namespace PulseRPC.Server.Processing.Engine;

/// <summary>
/// Generation-scoped connection state shared by queued messages.
/// </summary>
internal sealed class MessageConnectionLease
{
    private readonly object _gate = new();
    private readonly CancellationTokenSource _cancellation;
    private readonly ILogger _logger;
    private Task? _deactivateTask;
    private int _pendingMessages;
    private int _active = 1;
    private bool _cancellationCompleted;
    private bool _disposed;

    public MessageConnectionLease(
        IServerChannel channel,
        int shardIndex,
        CancellationToken shardToken,
        ILogger logger)
    {
        ShardIndex = shardIndex;
        Channel = channel;
        _logger = logger;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(shardToken);
    }

    public string ConnectionId => Channel.ConnectionId;
    public int ShardIndex { get; }
    public IServerChannel Channel { get; }
    public bool IsActive => Volatile.Read(ref _active) != 0;
    public CancellationToken CancellationToken => _cancellation.Token;
    internal int PendingMessageCount
    {
        get
        {
            lock (_gate)
            {
                return _pendingMessages;
            }
        }
    }

    internal bool IsDisposed
    {
        get
        {
            lock (_gate)
            {
                return _disposed;
            }
        }
    }

    public bool TryAcquire()
    {
        lock (_gate)
        {
            if (_active == 0)
            {
                return false;
            }

            _pendingMessages++;
            return true;
        }
    }

    public void Release()
    {
        var dispose = false;
        lock (_gate)
        {
            if (_pendingMessages <= 0)
            {
                throw new InvalidOperationException("连接消息租约被重复释放。");
            }

            _pendingMessages--;
            if (_active == 0 &&
                _pendingMessages == 0 &&
                _cancellationCompleted &&
                !_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            _cancellation.Dispose();
        }
    }

    public Task DeactivateAsync()
    {
        lock (_gate)
        {
            if (_deactivateTask != null)
            {
                return _deactivateTask;
            }

            Volatile.Write(ref _active, 0);
            _deactivateTask = DeactivateCoreAsync();
            return _deactivateTask;
        }
    }

    private async Task DeactivateCoreAsync()
    {
        await Task.Yield();

        try
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                _logger.LogError(ex,
                    "取消连接消息租约时回调异常: ConnectionId={ConnectionId}",
                    ConnectionId);
            }
            catch
            {
                // Cancellation completion and CTS disposal must continue.
            }
        }

        var dispose = false;
        lock (_gate)
        {
            _cancellationCompleted = true;
            if (_pendingMessages == 0 && !_disposed)
            {
                _disposed = true;
                dispose = true;
            }
        }

        if (dispose)
        {
            _cancellation.Dispose();
        }
    }
}

/// <summary>
/// Message payload and metadata queued by the server message engine.
/// </summary>
public struct MessageSlot
{
    public Guid MessageId { get; set; }
    public string ConnectionId { get; set; }
    public MessageHeader Header { get; set; }
    public ReadOnlyMemory<byte> Payload { get; set; }
    public IDisposable? PayloadOwner { get; set; }
    public long EnqueueTime { get; set; }

    internal MessageConnectionLease? ConnectionLease { get; set; }
}
