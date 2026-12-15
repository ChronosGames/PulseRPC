using PulseRPC.Shared;

namespace PulseRPC.Client.Transport;

/// <summary>同一连接最多保留一次待执行重试，只有握手成功才重置次数。</summary>
internal sealed class ReconnectScheduler
{
    private readonly object _sync = new();
    private readonly TransportOptions _options;
    private readonly Func<CancellationToken, Task> _connect;
    private readonly Action<string> _notify;
    private CancellationTokenSource? _session;
    private Task _worker = Task.CompletedTask;
    private bool _scheduled;
    private int _attempts;

    internal ReconnectScheduler(TransportOptions options, Func<CancellationToken, Task> connect, Action<string> notify)
    {
        _options = options;
        _connect = connect;
        _notify = notify;
    }

    internal void Start()
    {
        Stop();
        lock (_sync)
        {
            _attempts = 0;
            if (_options.AutoReconnect)
                _session = new CancellationTokenSource();
        }
    }

    internal void Connected()
    {
        lock (_sync) _attempts = 0;
    }

    internal void OnStateChanged(object? sender, TransportStateEventArgs args)
    {
        if (args.CurrentState != ConnectionState.Failed &&
            !(args.CurrentState == ConnectionState.Disconnected && args.PreviousState == ConnectionState.Connected))
            return;

        int attempt;
        CancellationToken token;
        var limit = _options.MaxReconnectAttempts;
        lock (_sync)
        {
            if (_session == null || _scheduled || (limit != 0 && _attempts >= limit))
                return;

            _scheduled = true;
            attempt = ++_attempts;
            token = _session.Token;
        }

        _notify($"尝试重连({attempt}/{(limit == 0 ? "∞" : limit.ToString())})");
        lock (_sync)
        {
            if (_session != null && _session.Token == token)
                _worker = Task.Run(() => RetryAsync(token));
        }
    }

    private async Task RetryAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(_options.ReconnectInterval, token).ConfigureAwait(false);
            lock (_sync)
            {
                if (_session == null || _session.Token != token) return;
                _scheduled = false;
            }
            await _connect(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception)
        {
            // 传输已记录连接错误并通过 Failed 事件调度下一次重试。
        }
    }

    // 状态事件可能在重连任务自身触发 Dispose，不能同步等待该任务。
    internal async Task DisposeAfterStopAsync(SemaphoreSlim connectLock, SemaphoreSlim? handshake = null)
    {
        await Stop().ConfigureAwait(false);
        await connectLock.WaitAsync().ConfigureAwait(false);
        handshake?.Dispose();
        connectLock.Dispose();
    }

    internal Task Stop()
    {
        CancellationTokenSource? session;
        Task worker;
        lock (_sync)
        {
            session = _session;
            _session = null;
            _scheduled = false;
            worker = _worker;
        }
        session?.Cancel();
        session?.Dispose();
        return worker;
    }
}
