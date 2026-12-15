using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using PulseRPC.Shared;
using PulseRPC.Shared.Tcp;

namespace PulseRPC.Client.Transport;

/// <summary>
/// TCP客户端传输
/// </summary>
public class TcpClientTransport : TcpTransport, IClientTransport, IAbortableClientTransport
{
    private readonly ReconnectScheduler _reconnect;
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private string? _host;
    private int _port;
    private DateTime _connectedAt;
    private DateTime _lastActivityAt;
    private string _id;
    private readonly SemaphoreSlim _handshakeSemaphore = new SemaphoreSlim(0, 1);
    private bool _handshakeAccepted;
    private string? _handshakeRejectReason;

    public TcpClientTransport(string id, TcpTransportOptions? options = null, ILogger? logger = null)
        : base(options, logger)
    {
        _id = id;
        _connectedAt = DateTime.UtcNow;
        _lastActivityAt = DateTime.UtcNow;
        _reconnect = new ReconnectScheduler(_options,
            token => ConnectCoreAsync(_host!, _port, token, reconnecting: true),
            reason => ChangeStateWithConnectionEvents(ConnectionState.Reconnecting, reason));
        StateChanged += _reconnect.OnStateChanged;
    }

    // ITransportConnection properties
    public override string Id => _id;
    public DateTime ConnectedAt => _connectedAt;
    public DateTime LastActivityAt => _lastActivityAt;
    public TransportType TransportType => Type;

    // ITransportConnection method
    public Task CloseAsync(CancellationToken cancellationToken = default)
    {
        return DisconnectAsync(cancellationToken);
    }

    /// <summary>
    /// 连接到服务器
    /// </summary>
    public Task ConnectAsync(string host, int port, CancellationToken cancellationToken = default)
        => ConnectCoreAsync(host, port, cancellationToken, reconnecting: false);

    private async Task ConnectCoreAsync(string host, int port, CancellationToken cancellationToken, bool reconnecting)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(TcpClientTransport));
        await _connectLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_state == ConnectionState.Connected && _handshakeCompleted)
            {
                return;
            }

            if (!reconnecting) _reconnect.Start();
            cancellationToken.ThrowIfCancellationRequested();
            _host = host;
            _port = port;
            // 旧接收循环退出时会关闭 _socket，必须在替换套接字和握手状态前等它退出。
            _stream?.Dispose();
            _socket?.Dispose();
            if (_receiveTask != null)
                await _receiveTask.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            ResetHandshakeState();
            ChangeStateWithConnectionEvents(ConnectionState.Connecting);
            _socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);

            // 设置Socket选项（重要：NoDelay 禁用 Nagle 算法，避免小包延迟）
            _socket.NoDelay = _options.NoDelay;
            _socket.ReceiveBufferSize = _options.RecvBufferSize;
            _socket.SendBufferSize = _options.SendBufferSize;
            _socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, _options.KeepAlive);
            _socket.LingerState = _options.EnableLinger
                ? new LingerOption(true, _options.LingerTime)
                : new LingerOption(false, 0);

            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _cts.Token);
            linkedCts.CancelAfter(_options.ConnectionTimeout);

            // 连接到服务器
#if NET5_0_OR_GREATER
            await _socket.ConnectAsync(host, port, linkedCts.Token);
#else
            await _socket.ConnectAsync(host, port);
#endif

            // 创建网络流
            _stream = new NetworkStream(_socket, true);

            // 更新状态
            _connectedAt = DateTime.UtcNow;
            ChangeStateWithConnectionEvents(ConnectionState.Connected);

            // 启动接收循环
            _receiveTask = ReceiveLoopAsync();

            // 发送握手请求
            var handshakeSuccess = await SendHandshakeRequestAsync($"PulseRPC-Client-{_id}", linkedCts.Token);
            if (!handshakeSuccess)
            {
                _logger.LogError("发送握手请求失败");
                throw new InvalidOperationException("握手失败");
            }

            // 等待握手完成（服务端返回握手响应）
            var handshakeCompleted = await WaitForHandshakeAsync(linkedCts.Token);
            if (!handshakeCompleted)
            {
                _logger.LogError("握手超时或被拒绝");
                throw new InvalidOperationException("握手超时或被拒绝");
            }

            // 握手完成后启动发送任务（高并发发送优化）
            _reconnect.Connected();
            StartSendTask();

            _logger.LogInformation("已连接到服务器并完成握手: {Host}:{Port}", host, port);
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
            if (!reconnecting)
                await DisconnectAsync().ConfigureAwait(false);
            throw new OperationCanceledException(cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "连接到服务器失败: {Host}:{Port}", host, port);

            ChangeStateWithConnectionEvents(ConnectionState.Failed, $"连接失败: {ex.Message}", ex);

            throw;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    /// <summary>
    /// 断开连接
    /// </summary>
    public Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        _ = _reconnect.Stop();

        if (_state is ConnectionState.Disconnected or ConnectionState.Disconnecting)
        {
            return Task.CompletedTask;
        }

        ChangeStateWithConnectionEvents(ConnectionState.Disconnecting);

        try
        {
            // 关闭Socket
            if (_socket?.Connected == true)
            {
                _socket.Shutdown(SocketShutdown.Both);
                _socket.Close();
            }

            // 更新状态
            ChangeStateWithConnectionEvents(ConnectionState.Disconnected);

            _logger.LogInformation("已断开连接");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "断开连接异常");

            // 即使出现异常，也更新状态
            ChangeStateWithConnectionEvents(ConnectionState.Disconnected, $"断开异常: {ex.Message}", ex);

            throw;
        }

        return Task.CompletedTask;
    }

    void IAbortableClientTransport.Abort()
    {
        _ = _reconnect.Stop();

        if (_state is not ConnectionState.Disconnected and not ConnectionState.Disconnecting)
        {
            ChangeStateWithConnectionEvents(ConnectionState.Disconnecting);
        }

        _cts.Cancel();
        try
        {
            if (_socket is not null)
            {
                _socket.LingerState = new LingerOption(true, 0);
                _socket.Close(0);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Abortive TCP socket close failed");
        }
        finally
        {
            _stream?.Dispose();
            ChangeStateWithConnectionEvents(ConnectionState.Disconnected, "Abortive disconnect");
        }
    }

    private void ResetHandshakeState()
    {
        _handshakeAccepted = false;
        _handshakeCompleted = false;
        ResetWireHandshake();
        _handshakeRejectReason = null;
        while (_handshakeSemaphore.Wait(0))
        {
        }
    }

    /// <summary>
    /// 处理握手消息（服务端响应）
    /// </summary>
    protected override async Task HandleHandshakeMessageAsync(FrameHeader header, ReadOnlyMemory<byte> data)
    {
        try
        {
            if (header.Flags == ProtocolConstants.HandshakeResponseFlag)
            {
                // 解析握手响应
                var response = HandshakeResponse.FromBytes(data.Span);

                _logger.LogInformation(
                    "收到握手响应: Accepted={Accepted}, ServerVersion={Version}, Reason={Reason}",
                    response.Accepted, response.ServerProtocolVersion, response.Reason ?? "N/A");

                var versionAccepted = response.ServerProtocolVersion == ProtocolConstants.CurrentProtocolVersion;
                var wireAccepted = false;
                string? wireReason = null;
                if (response.Accepted && versionAccepted)
                    wireAccepted = TryCompleteWireHandshake(response.Extensions, out wireReason);

                _handshakeAccepted = response.Accepted && versionAccepted && wireAccepted;
                _handshakeRejectReason = !versionAccepted
                    ? $"服务端协议版本 {response.ServerProtocolVersion} 与客户端要求的破坏性 v{ProtocolConstants.CurrentProtocolVersion} 不一致"
                    : !response.Accepted
                        ? response.Reason
                        : wireReason;

                if (_handshakeAccepted)
                {
                    _handshakeCompleted = true;
                }

                // 释放等待握手的信号量
                try
                {
                    _handshakeSemaphore.Release();
                }
                catch (SemaphoreFullException)
                {
                    // 信号量已经释放过，忽略
                }
            }
            else if (header.Flags == ProtocolConstants.HandshakeRequestFlag)
            {
                _logger.LogWarning("客户端不应该收到握手请求");
            }
            else
            {
                _logger.LogWarning("未知的握手消息类型: Flags=0x{Flags:X4}", header.Flags);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "处理握手响应异常");
        }

        await Task.CompletedTask;
    }

    /// <summary>
    /// 等待握手完成
    /// </summary>
    private async Task<bool> WaitForHandshakeAsync(CancellationToken cancellationToken)
    {
        try
        {
            // 等待握手响应（最多等待5秒）
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            cts.CancelAfter(ProtocolConstants.HandshakeTimeoutMs);

            await _handshakeSemaphore.WaitAsync(cts.Token);

            if (_handshakeAccepted)
            {
                _logger.LogInformation("握手成功");
                return true;
            }
            else
            {
                _logger.LogWarning("握手被拒绝: {Reason}", _handshakeRejectReason ?? "未知原因");
                return false;
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogWarning("握手超时");
            return false;
        }
    }

    /// <summary>
    /// 重写状态变更方法以触发正确的事件类型
    /// </summary>
    protected void ChangeStateWithConnectionEvents(ConnectionState newState, string? reason = null, Exception? exception = null)
    {
        var oldState = _state;
        if (oldState == newState) return;

        // 更新最后活动时间
        _lastActivityAt = DateTime.UtcNow;

        // 调用基类的状态变更方法
        ChangeState(newState, reason, exception);
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public override void Dispose()
    {
        if (_disposed) return;
        StateChanged -= _reconnect.OnStateChanged;
        _ = _reconnect.DisposeAfterStopAsync(_connectLock, _handshakeSemaphore);
        base.Dispose();
    }
}
