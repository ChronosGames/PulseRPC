using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Options;
using PulseRPC.Messaging;
using PulseRPC.Server.Processing.Engine;
using PulseRPC.Server.Transport;
using PulseRPC.Shared;
using PulseRPC.Server.Services.Scheduling;
using ConnectionState = PulseRPC.Shared.ConnectionState;

namespace PulseRPC.Server.Processing;

/// <summary>
/// 增强的服务器通道管理器 - 集成高吞吐量消息处理器
/// </summary>
internal interface IServerChannelRegistryLifetime
{
    bool RemoveChannel(IServerChannel channel);
    void StopAcceptingChannelsAndCloseAll();
}

internal class ServerChannelManager : IServerChannelManager, IServerChannelRegistryLifetime
{
    private readonly ConcurrentDictionary<string, IServerChannel> _channels;
    private readonly object _channelMutationLock = new();
    private readonly ILogger<ServerChannelManager> _logger;
    private readonly ILoggerFactory? _loggerFactory;
    private readonly Timer _cleanupTimer;
    private volatile bool _disposed;
    private bool _acceptingChannels = true;
    private OwnedMessageReceiver? _messageReceiver;
    private readonly SemaphoreSlim _broadcastDispatchGate = new(1, 1);

    // 统计信息
    private long _totalChannelsCreated;
    private long _totalChannelsRemoved;

    /// <summary>
    /// 通道超时时间（毫秒）
    /// </summary>
    public TimeSpan ChannelTimeout { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// 当前连接数
    /// </summary>
    public int ConnectionCount => _channels.Count;

    /// <summary>
    /// 所有连接ID
    /// </summary>
    public IEnumerable<string> ConnectionIds => _channels.Keys.ToList();

    /// <summary>
    /// 通道连接事件
    /// </summary>
    public event EventHandler<ChannelEventArgs>? ChannelConnected;

    /// <summary>
    /// 通道断开事件
    /// </summary>
    public event EventHandler<ChannelEventArgs>? ChannelDisconnected;

    /// <summary>
    /// 通道消息解析
    /// </summary>
    public event EventHandler<PulseRPC.Server.Transport.MessageParsedEventArgs>? ChannelMessageParsed;

    /// <summary>
    /// 通道认证事件
    /// </summary>
#pragma warning disable CS0067 // 认证事件属于公开管理器契约，认证管线接入前保留。
    public event EventHandler<ChannelAuthenticatedEventArgs>? ChannelAuthenticated;
#pragma warning restore CS0067

    public ServerChannelManager(
        ILogger<ServerChannelManager> logger,
        ILoggerFactory? loggerFactory = null)
    {
        _channels = new ConcurrentDictionary<string, IServerChannel>();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loggerFactory = loggerFactory;

        // 启动清理定时器，每60秒清理一次过期连接
        _cleanupTimer = new Timer(CleanupExpiredChannels, null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
    }

    internal void RegisterMessageReceiver(OwnedMessageReceiver receiver)
    {
        lock (_channelMutationLock)
        {
            if (_messageReceiver is not null)
                throw new InvalidOperationException("Channel manager already has a message owner.");
            _messageReceiver = receiver;
        }
    }

    internal void UnregisterMessageReceiver(OwnedMessageReceiver receiver)
    {
        lock (_channelMutationLock)
        {
            if (_messageReceiver == receiver) _messageReceiver = null;
        }
    }

    private OwnedMessageReceiver? GetOwnedMessageReceiver()
        => ChannelMessageParsed is null ? Volatile.Read(ref _messageReceiver) : null;

    private void SubscribeChannelMessages(IServerChannel channel)
    {
        if (channel is ServerTransportChannel runtimeChannel)
        {
            runtimeChannel.RuntimeMessageParsed += OnChannelMessageParsed;
            runtimeChannel.OwnedMessageReceiverProvider = GetOwnedMessageReceiver;
        }
        else
            channel.MessageParsed += OnChannelMessageParsed;
    }

    /// <summary>
    /// 添加新的传输通道
    /// </summary>
    /// <param name="transport">服务器连接</param>
    /// <returns>创建的传输通道</returns>
    public IServerChannel AddChannel(IServerTransport transport)
    {
        ArgumentNullException.ThrowIfNull(transport);
        ObjectDisposedException.ThrowIf(_disposed, nameof(ServerChannelManager));

        // 创建通道专用的日志器
        var channelLogger = _loggerFactory?.CreateLogger<ServerTransportChannel>();
        var channel = new ServerTransportChannel(transport, channelLogger);

        try
        {
            lock (_channelMutationLock)
            {
                ObjectDisposedException.ThrowIf(_disposed, nameof(ServerChannelManager));
                ThrowIfNotAcceptingChannels();

                channel.StateChanged += OnChannelStateChanged;
                SubscribeChannelMessages(channel);

                if (_channels.TryAdd(transport.Id, channel))
                {
                    Interlocked.Increment(ref _totalChannelsCreated);

                    TryLog(() => _logger.LogInformation(
                        "已添加传输通道: {ConnectionId}, 总数: {TotalCount}",
                        transport.Id,
                        _channels.Count));

                    RaiseChannelConnected(channel);
                    return channel;
                }

            }
        }
        catch
        {
            // The manager has not published this candidate. It still owns the wrapper and
            // underlying transport even when Dispose/Stop wins between construction and lock entry.
            if (!ReferenceEquals(GetChannel(transport.Id), channel))
            {
                CleanupUnpublishedChannel(channel, transport.Id);
            }
            throw;
        }

        // 如果添加失败，说明连接ID冲突，释放新创建的通道
        CleanupUnpublishedChannel(channel, transport.Id);
        throw new InvalidOperationException($"连接ID冲突: {transport.Id}");
    }

    /// <inheritdoc/>
    public IServerChannel GetOrRegisterVirtualChannel(string connectionId, Func<string, IServerChannel> factory)
    {
        if (string.IsNullOrEmpty(connectionId)) throw new ArgumentException("连接 Id 不能为空。", nameof(connectionId));
        ArgumentNullException.ThrowIfNull(factory);
        ObjectDisposedException.ThrowIf(_disposed, nameof(ServerChannelManager));

        lock (_channelMutationLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, nameof(ServerChannelManager));
            ThrowIfNotAcceptingChannels();

            if (_channels.TryGetValue(connectionId, out var existingChannel))
            {
                return existingChannel;
            }

            IServerChannel? candidate = null;
            try
            {
                candidate = factory(connectionId)
                    ?? throw new InvalidOperationException(
                        $"虚拟通道工厂为连接 '{connectionId}' 返回了 null。");
                if (!StringComparer.Ordinal.Equals(candidate.Id, connectionId))
                {
                    throw new InvalidOperationException(
                        $"虚拟通道 Id '{candidate.Id}' 与注册键 '{connectionId}' 不一致。");
                }

                candidate.StateChanged += OnChannelStateChanged;
                SubscribeChannelMessages(candidate);
                _channels[connectionId] = candidate;
                Interlocked.Increment(ref _totalChannelsCreated);

                TryLog(() => _logger.LogInformation(
                    "已注册虚拟通道: {ConnectionId}, 总数: {TotalCount}",
                    connectionId,
                    _channels.Count));
                RaiseChannelConnected(candidate);
                return candidate;
            }
            catch
            {
                if (candidate is not null && !_channels.ContainsKey(connectionId))
                {
                    CleanupUnpublishedChannel(candidate, connectionId);
                }

                throw;
            }
        }
    }

    /// <summary>
    /// 获取指定的传输通道
    /// </summary>
    /// <param name="connectionId">连接ID</param>
    /// <returns>传输通道，如果不存在则返回null</returns>
    public IServerChannel? GetChannel(string connectionId)
    {
        if (string.IsNullOrEmpty(connectionId))
            return null;

        _channels.TryGetValue(connectionId, out var channel);
        return channel;
    }

    /// <summary>
    /// 移除指定的传输通道
    /// </summary>
    /// <param name="connectionId">连接ID</param>
    /// <returns>是否成功移除</returns>
    public bool RemoveChannel(string connectionId)
        => RemoveChannelCore(connectionId, expectedChannel: null);

    bool IServerChannelRegistryLifetime.RemoveChannel(IServerChannel channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        return RemoveChannelCore(channel.Id, channel);
    }

    private bool RemoveChannelCore(string connectionId, IServerChannel? expectedChannel)
    {
        if (string.IsNullOrEmpty(connectionId))
            return false;

        IServerChannel channel;
        int remainingCount;
        lock (_channelMutationLock)
        {
            if (!_channels.TryGetValue(connectionId, out channel!) ||
                (expectedChannel is not null && !ReferenceEquals(channel, expectedChannel)) ||
                !_channels.TryRemove(new KeyValuePair<string, IServerChannel>(connectionId, channel)))
                return false;

            Interlocked.Increment(ref _totalChannelsRemoved);
            remainingCount = _channels.Count;
            ReleaseRemovedChannelResources(channel, connectionId);
        }

        TryLog(() => _logger.LogInformation(
            "已移除传输通道: {ConnectionId}, 剩余: {RemainingCount}",
            connectionId,
            remainingCount));
        RaiseChannelDisconnectedSafely(channel, connectionId);

        return true;
    }

    void IServerChannelRegistryLifetime.StopAcceptingChannelsAndCloseAll()
        => StopAcceptingChannelsAndCloseAll();

    internal void StopAcceptingChannelsAndCloseAll()
    {
        List<KeyValuePair<string, IServerChannel>> channels;
        lock (_channelMutationLock)
        {
            _acceptingChannels = false;
            _cleanupTimer.Dispose();
            channels = TakeAllChannelsLocked();
            foreach (var entry in channels)
            {
                ReleaseRemovedChannelResources(entry.Value, entry.Key);
            }
        }

        foreach (var entry in channels)
        {
            RaiseChannelDisconnectedSafely(entry.Value, entry.Key);
        }
    }

    /// <summary>
    /// 获取所有传输通道
    /// </summary>
    /// <returns>所有传输通道的集合</returns>
    public IEnumerable<IServerChannel> GetAllChannels()
    {
        return _channels.Values.ToList();
    }

    /// <summary>
    /// 获取所有已认证的传输通道
    /// </summary>
    /// <returns>已认证的传输通道集合</returns>
    public IEnumerable<IServerChannel> GetAuthenticatedChannels()
    {
        return _channels.Values.Where(c => c.IsAuthenticated).ToList();
    }

    /// <summary>
    /// 广播消息到所有已认证的通道
    /// </summary>
    /// <param name="data">要发送的数据</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>成功发送的通道数量</returns>
    public async Task<int> BroadcastAsync(ReadOnlyMemory<byte> data, CancellationToken cancellationToken = default)
    {
        var authenticatedChannels = GetAuthenticatedChannels().ToList();
        if (authenticatedChannels.Count == 0) return 0;

        try
        {
            await _broadcastDispatchGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return 0;
        }
        var dispatchReleased = 0;
        var nextTarget = -1;
        var remainingStarts = authenticatedChannels.Count;
        var successes = 0;
        Exception? loggingFailure = null;
        try
        {
            var tasks = new Task[Math.Min(32, authenticatedChannels.Count)];
            for (var i = 0; i < tasks.Length; i++) tasks[i] = SendWorkerAsync();
            await Task.WhenAll(tasks).ConfigureAwait(false);
            if (loggingFailure is not null) ExceptionDispatchInfo.Capture(loggingFailure).Throw();
            return successes;
        }
        finally
        {
            ReleaseDispatch();
        }

        async Task SendWorkerAsync()
        {
            while (true)
            {
                var index = Interlocked.Increment(ref nextTarget);
                if (index >= authenticatedChannels.Count) return;
                var channel = authenticatedChannels[index];
                try
                {
                    Task<bool> send;
                    try { send = channel.SendAsync(data, cancellationToken); }
                    finally
                    {
                        if (Interlocked.Decrement(ref remainingStarts) == 0) ReleaseDispatch();
                    }
                    if (await send.ConfigureAwait(false)) Interlocked.Increment(ref successes);
                }
                catch (Exception ex)
                {
                    try { _logger.LogWarning(ex, "向通道 {ConnectionId} 发送广播消息失败", channel.Id); }
                    catch (Exception logException)
                    {
                        // Preserve the logging failure, but still drain every target before
                        // returning borrowed data to the caller.
                        Interlocked.CompareExchange(ref loggingFailure, logException, null);
                    }
                }
            }
        }

        void ReleaseDispatch()
        {
            if (Interlocked.Exchange(ref dispatchReleased, 1) == 0) _broadcastDispatchGate.Release();
        }
    }

    /// <summary>
    /// 获取引擎统计信息
    /// </summary>
    public Dictionary<string, object?> GetEngineStats()
    {
        // 同步版本 - 返回基础统计信息
        return new Dictionary<string, object?>();
    }

    /// <summary>
    /// 获取通道管理器统计信息
    /// </summary>
    public ChannelManagerStats GetChannelManagerStats()
    {
        var engineStats = GetEngineStats();
        // 注意：引擎统计格式可能不同，这里返回基础统计
        var totalProcessed = 0L;
        var totalDropped = 0L;

        return new ChannelManagerStats
        {
            ActiveChannels = _channels.Count,
            TotalChannelsCreated = Interlocked.Read(ref _totalChannelsCreated),
            TotalChannelsRemoved = Interlocked.Read(ref _totalChannelsRemoved),
            TotalMessageEnginesCreated = engineStats.Count,
            TotalMessagesProcessed = totalProcessed,
            TotalMessagesDropped = totalDropped
        };
    }

    private void RaiseChannelConnected(IServerChannel channel)
    {
        var handlers = ChannelConnected;
        if (handlers is null)
        {
            return;
        }

        var args = new ChannelEventArgs(channel);
        foreach (EventHandler<ChannelEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                TryLog(() => _logger.LogError(
                    ex,
                    "ChannelConnected 处理器失败: {ConnectionId}",
                    channel.Id));
            }
        }
    }

    private void RaiseChannelDisconnected(IServerChannel channel)
    {
        var handlers = ChannelDisconnected;
        if (handlers is null)
        {
            return;
        }

        var args = new ChannelEventArgs(channel);
        foreach (EventHandler<ChannelEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(this, args);
            }
            catch (Exception ex)
            {
                TryLog(() => _logger.LogError(
                    ex,
                    "ChannelDisconnected 处理器失败: {ConnectionId}",
                    channel.Id));
            }
        }
    }

    /// <summary>
    /// 处理通道状态变更事件
    /// </summary>
    private void OnChannelStateChanged(object? sender, TransportStateEventArgs e)
    {
        if (sender is not IServerChannel channel)
            return;

        TryLog(() => _logger.LogDebug(
            "通道状态变更: {ConnectionId} - {OldState} -> {NewState}",
            channel.Id,
            e.PreviousState,
            e.CurrentState));

        // 如果连接断开，自动移除通道
        if (e.CurrentState == ConnectionState.Disconnected)
        {
            ((IServerChannelRegistryLifetime)this).RemoveChannel(channel);
        }
    }

    /// <summary>
    /// 处理通道消息解析事件
    /// </summary>
    private void OnChannelMessageParsed(object? sender, PulseRPC.Server.Transport.MessageParsedEventArgs eventArgs)
    {
        try
        {
            _logger.LogTrace(
                "[消息路由] {ConnectionId} 解析消息: 服务={ServiceName}, 方法={MethodName}, 类型={Type}",
                eventArgs.ConnectionId,
                eventArgs.MessagePacket.Header.ServiceName,
                eventArgs.MessagePacket.Header.MethodName,
                eventArgs.MessagePacket.Header.Type);
        }
        catch
        {
            // Logging must not break payload ownership transfer.
        }

        if (sender is not IServerChannel channel)
        {
            try
            {
                _logger.LogWarning(
                    "[消息路由] {ConnectionId} 消息入队失败，来源不正确",
                    eventArgs.ConnectionId);
            }
            catch
            {
                // Logging must not prevent returning the pooled payload.
            }
            eventArgs.MessagePacket.Dispose();
            return;
        }

        var handlers = ChannelMessageParsed;
        var receiver = Volatile.Read(ref _messageReceiver);
        if (receiver is not null)
        {
            // An observer owns its event holder and can dispose it immediately. Give the engine
            // an independent copy only when both consumers are present.
            MessagePacketHolder? holder = handlers is null ? eventArgs.MessagePacket
                : new MessagePacketHolder(new MessagePacket(eventArgs.MessagePacket.Header,
                    eventArgs.MessagePacket.Payload.Span), eventArgs.ConnectionId);
            try { receiver(channel, ref holder); }
            finally { holder?.Dispose(); }
            if (handlers is null) return;
        }
        if (handlers is null)
        {
            eventArgs.MessagePacket.Dispose();
            return;
        }

        var ownershipTransferred = false;
        foreach (EventHandler<MessageParsedEventArgs> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(sender, eventArgs);
                ownershipTransferred = true;
            }
            catch (Exception ex)
            {
                TryLog(() => _logger.LogError(
                    ex,
                    "ChannelMessageParsed 处理器失败: {ConnectionId}",
                    eventArgs.ConnectionId));
            }
        }

        if (!ownershipTransferred)
        {
            eventArgs.MessagePacket.Dispose();
        }
    }

    /// <summary>
    /// 清理过期的连接
    /// </summary>
    private void CleanupExpiredChannels(object? state)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            var expiredThreshold = DateTime.UtcNow - ChannelTimeout;
            var expiredChannels = _channels.Values
                .Where(c => c.LastActiveTime < expiredThreshold)
                .ToList();

            foreach (var channel in expiredChannels)
            {
                TryLog(() => _logger.LogInformation(
                    "清理过期通道: {ConnectionId}, 最后活动时间: {LastActiveTime}",
                    channel.Id,
                    channel.LastActiveTime));

                ((IServerChannelRegistryLifetime)this).RemoveChannel(channel);
            }

            if (expiredChannels.Count > 0)
            {
                TryLog(() => _logger.LogInformation("已清理 {Count} 个过期通道", expiredChannels.Count));
            }
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogError(ex, "清理过期通道时发生异常"));
        }
    }

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        List<KeyValuePair<string, IServerChannel>> allChannels;
        lock (_channelMutationLock)
        {
            if (_disposed)
                return;

            _disposed = true;
            _acceptingChannels = false;
            _cleanupTimer.Dispose();
            allChannels = TakeAllChannelsLocked();
            foreach (var entry in allChannels)
            {
                ReleaseRemovedChannelResources(entry.Value, entry.Key);
            }
        }

        foreach (var entry in allChannels)
        {
            RaiseChannelDisconnectedSafely(entry.Value, entry.Key);
        }

        var stats = GetChannelManagerStats();
        TryLog(() => _logger.LogInformation(
            "服务器通道管理器已释放，最终统计: 通道创建={ChannelsCreated}, 通道移除={ChannelsRemoved}, 消息引擎创建={EnginesCreated}",
            stats.TotalChannelsCreated,
            stats.TotalChannelsRemoved,
            stats.TotalMessageEnginesCreated));
    }

    private List<KeyValuePair<string, IServerChannel>> TakeAllChannelsLocked()
    {
        var channels = new List<KeyValuePair<string, IServerChannel>>(_channels.Count);
        foreach (var entry in _channels.ToArray())
        {
            if (!_channels.TryRemove(entry))
            {
                continue;
            }

            channels.Add(entry);
            Interlocked.Increment(ref _totalChannelsRemoved);
        }

        return channels;
    }

    private void ThrowIfNotAcceptingChannels()
    {
        if (!_acceptingChannels)
        {
            throw new InvalidOperationException("Server channel registry has stopped accepting channels.");
        }
    }

    private void DisposeChannel(IServerChannel channel, string connectionId)
    {
        try
        {
            channel.Dispose();
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogError(ex, "释放通道 {ConnectionId} 时发生异常", connectionId));
        }
    }

    private void ReleaseRemovedChannelResources(IServerChannel channel, string connectionId)
    {
        UnsubscribeChannelEvents(channel, connectionId);
        DisposeChannel(channel, connectionId);
    }

    private void RaiseChannelDisconnectedSafely(IServerChannel channel, string connectionId)
    {
        try
        {
            RaiseChannelDisconnected(channel);
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogError(
                ex,
                "发布通道断开事件失败: {ConnectionId}",
                connectionId));
        }
    }

    private void CleanupUnpublishedChannel(IServerChannel channel, string connectionId)
    {
        UnsubscribeChannelEvents(channel, connectionId);
        DisposeChannel(channel, connectionId);
    }

    private void UnsubscribeChannelEvents(IServerChannel channel, string connectionId)
    {
        try
        {
            channel.StateChanged -= OnChannelStateChanged;
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogError(
                ex,
                "取消通道状态订阅失败: {ConnectionId}",
                connectionId));
        }

        try
        {
            if (channel is ServerTransportChannel runtimeChannel)
            {
                runtimeChannel.RuntimeMessageParsed -= OnChannelMessageParsed;
                runtimeChannel.OwnedMessageReceiverProvider = null;
            }
            else
                channel.MessageParsed -= OnChannelMessageParsed;
        }
        catch (Exception ex)
        {
            TryLog(() => _logger.LogError(
                ex,
                "取消通道消息订阅失败: {ConnectionId}",
                connectionId));
        }
    }

    private static void TryLog(Action logAction)
    {
        try
        {
            logAction();
        }
        catch
        {
            // Cleanup and ownership transfer must not depend on a custom logger implementation.
        }
    }
}
