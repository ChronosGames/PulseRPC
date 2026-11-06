using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace PulseRPC.Shared.Kcp;

/// <summary>
/// KCP协议核心实现
/// </summary>
public sealed class KcpCore : IDisposable
{
    private const int MinimumReceiveWindow = 128;
    private const uint ProbeInterval = 7000;
    private const uint MaximumProbeInterval = 120000;
    private readonly uint _conv;
    private readonly Action<byte[], int> _output;
    private readonly ILogger _logger;
    private readonly object _syncRoot = new();
    private bool _updateInProgress;
    private bool _sendFlushPending;

    // 协议状态
    private uint _mtu = 1400;
    private uint _mss;
#pragma warning disable CS0169 // 保留用于后续 KCP 状态追踪兼容。
    private uint _state;
#pragma warning restore CS0169

    // 发送控制
    private uint _sndUna;    // 第一个未确认的包
    private uint _sndNxt;    // 下一个发送的包
    private uint _sndWnd = 32; // 发送窗口
    private uint _rcvWnd = 128; // 接收窗口
    private uint _rmtWnd = 128; // 远端窗口
    private uint _cwnd;      // 拥塞窗口
    private uint _ssthresh = 2; // 慢启动阈值

    // 接收控制
    private uint _rcvNxt;    // 下一个接收的包

    // 定时器
    private uint _current;
    private uint _interval = 100;
    private uint _tsFlush;
    private uint _xmit;

    // 拥塞控制
    private uint _nodelay;
    private uint _updated;
    private uint _tsProbe;
    private uint _probeWait;
    private bool _windowUpdatePending;
    private uint _incr;
    private int _sendQueueCapacity = 1024;

    // RTT计算
    private int _rxSrtt;
    private int _rxRttval;
    private int _rxRto = 200;
    private int _rxMinrto = 100;

    // 队列
    private readonly List<KcpSegment> _sndQueue = new();
    private readonly List<KcpSegment> _rcvQueue = new();
    private readonly List<KcpSegment> _sndBuf = new();
    private readonly List<KcpSegment> _rcvBuf = new();

    // ACK列表
    private readonly List<uint> _ackList = new();

    private bool _disposed;

    /// <summary>
    /// 构造函数
    /// </summary>
    public KcpCore(uint conv, Action<byte[], int> output, ILogger? logger = null)
    {
        _conv = conv;
        _output = output ?? throw new ArgumentNullException(nameof(output));
        _logger = logger ?? NullLogger.Instance;

        _mss = _mtu - KcpSegmentHeader.HeaderSize;
        _rcvWnd = 128;
        _sndWnd = 32;
        _rmtWnd = 128;
        _cwnd = 1;
        _incr = _mss;
        _rxRto = 200;
        _rxMinrto = 100;
        _interval = 100;
        _tsFlush = 100;
    }

    /// <summary>
    /// 发送数据
    /// </summary>
    /// <returns>0 表示已入队；-1 表示已释放或空消息；-2 表示超过 128 个分片；-3 表示待发和未确认分片已达容量上限。</returns>
    public int Send(ReadOnlySpan<byte> buffer)
    {
        lock (_syncRoot)
        {
            if (_disposed || buffer.Length == 0)
                return -1;

            var count = buffer.Length <= _mss ? 1 : (int)((buffer.Length + _mss - 1) / _mss);
            // 所有接收端至少提供 128 个槽位。单条消息不能超过该保证，
            // 否则接收端等整条消息、发送端等窗口释放会互相等待。
            if (count > MinimumReceiveWindow)
                return -2;

            if (count > _sendQueueCapacity - _sndQueue.Count - _sndBuf.Count)
                return -3;

            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                var size = Math.Min((int)_mss, buffer.Length - offset);
                var seg = KcpSegment.Rent();

                seg.Header.Conv = _conv;
                seg.Header.Cmd = (byte)KcpCommand.Push;
                seg.Header.Frg = (byte)(count - i - 1);
                seg.Header.Wnd = (ushort)WndUnused();
                seg.Header.Ts = _current;
                seg.Header.Una = _rcvNxt;

                seg.SetData(buffer.Slice(offset, size));
                _sndQueue.Add(seg);

                offset += size;
            }

            return 0;
        }
    }

    /// <summary>
    /// 接收数据
    /// </summary>
    public int Recv(Span<byte> buffer)
    {
        lock (_syncRoot)
        {
            if (_disposed || _rcvQueue.Count == 0)
                return -1;

            var peekSize = PeekSizeCore();
            if (peekSize < 0)
                return -2;

            if (peekSize > buffer.Length)
                return -3;

            var fastRecover = _rcvQueue.Count >= _rcvWnd;
            var len = 0;

            // KCP 的一条消息按 Frg 从大到小排列，最后一段 Frg=0。
            // 从队首依次复制并消费，直到完整消息的最后一段。
            while (_rcvQueue.Count > 0)
            {
                var seg = _rcvQueue[0];
                var segmentLength = (int)seg.Header.Len;
                seg.Data.Span.CopyTo(buffer.Slice(len, segmentLength));
                len += segmentLength;

                var fragment = seg.Header.Frg;
                _rcvQueue.RemoveAt(0);
                KcpSegment.Return(seg);

                if (fragment == 0)
                    break;
            }

            MoveReceiveBuffer();

            if (_rcvQueue.Count < _rcvWnd && fastRecover)
            {
                _windowUpdatePending = true;
            }

            return len;
        }
    }

    /// <summary>
    /// 输入数据包
    /// </summary>
    public int Input(ReadOnlySpan<byte> data)
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return -1;

            return InputCore(data);
        }
    }

    private int InputCore(ReadOnlySpan<byte> data)
    {
        var oldUna = _sndUna;
        uint maxAck = 0;
        uint latestTs = 0;
        var flag = false;

        if (data.Length < KcpSegmentHeader.HeaderSize)
        {
            _logger.LogError("[KCP.Input] 数据包太短，无法包含完整头部: Length={Length}, RequiredSize={RequiredSize}",
                data.Length, KcpSegmentHeader.HeaderSize);
            return -1;
        }

        var offset = 0;
        var segmentCount = 0;
        while (offset + KcpSegmentHeader.HeaderSize <= data.Length)
        {
            segmentCount++;

            var segment = KcpSegment.Decode(data.Slice(offset));
            if (segment == null)
            {
                _logger.LogError("[KCP.Input] 第{SegmentIndex}个数据段解码失败", segmentCount);
                break;
            }

            if (segment.Header.Conv != _conv)
            {
                _logger.LogError("[KCP.Input] 会话ID不匹配: Expected={ExpectedConv}, Actual={ActualConv}",
                    _conv, segment.Header.Conv);
                KcpSegment.Return(segment);
                return -1;
            }

            offset += KcpSegmentHeader.HeaderSize + (int)segment.Header.Len;

            if (segment.Header.Cmd != (byte)KcpCommand.Push &&
                segment.Header.Cmd != (byte)KcpCommand.Ack &&
                segment.Header.Cmd != (byte)KcpCommand.WindowsProbe &&
                segment.Header.Cmd != (byte)KcpCommand.WindowsResponse)
            {
                _logger.LogError("[KCP.Input] 不支持的命令类型: Cmd={Cmd}", segment.Header.Cmd);
                KcpSegment.Return(segment);
                return -2;
            }

            _rmtWnd = segment.Header.Wnd;
            ParseUna(segment.Header.Una);
            ShrinkBuf();

            if (segment.Header.Cmd == (byte)KcpCommand.Ack)
            {
                if (TimeDiff(_current, segment.Header.Ts) >= 0)
                {
                    UpdateRtt(TimeDiff(_current, segment.Header.Ts));
                }
                ParseAck(segment.Header.Sn);
                ShrinkBuf();
                if (!flag)
                {
                    flag = true;
                    maxAck = segment.Header.Sn;
                    latestTs = segment.Header.Ts;
                }
                else if (TimeDiff(segment.Header.Sn, maxAck) > 0)
                {
                    maxAck = segment.Header.Sn;
                    latestTs = segment.Header.Ts;
                }
            }
            else if (segment.Header.Cmd == (byte)KcpCommand.Push)
            {
                if (TimeDiff(segment.Header.Sn, _rcvNxt + _rcvWnd) < 0)
                {
                    AckPush(segment.Header.Sn, segment.Header.Ts);

                    if (TimeDiff(segment.Header.Sn, _rcvNxt) >= 0)
                    {
                        ParseData(segment);
                        segment = null; // 已被ParseData处理
                    }
                }
                else
                {
                    _logger.LogWarning("[KCP.Input] 序列号超出接收窗口，丢弃段: Sn={Sn}, Window={Window}",
                        segment.Header.Sn, _rcvNxt + _rcvWnd);
                }
            }
            else if (segment.Header.Cmd == (byte)KcpCommand.WindowsProbe)
            {
                _windowUpdatePending = true;
            }
            else if (segment.Header.Cmd == (byte)KcpCommand.WindowsResponse)
            {
                // 窗口响应包
                // 不需要特别处理
            }

            segment?.Dispose();
        }

        if (flag)
        {
            ParseFastAck(maxAck, latestTs);
        }

        if (TimeDiff(_sndUna, oldUna) > 0)
        {
            if (_cwnd < _rmtWnd)
            {
                var mss = _mss;
                if (_cwnd < _ssthresh)
                {
                    _cwnd++;
                    _incr += mss;
                }
                else
                {
                    if (_incr < mss)
                        _incr = mss;
                    _incr += (mss * mss) / _incr + (mss / 16);
                    if ((_cwnd + 1) * mss <= _incr)
                        _cwnd++;
                }
                if (_cwnd > _rmtWnd)
                {
                    _cwnd = _rmtWnd;
                    _incr = _rmtWnd * mss;
                }
            }
        }

        return 0;
    }

    /// <summary>
    /// 更新KCP状态
    /// </summary>
    public void Update(uint current)
        => Update(current, flushPendingSend: false);

    internal void FlushPendingSend(uint current)
        => Update(current, flushPendingSend: true);

    private void Update(uint current, bool flushPendingSend)
    {
        List<byte[]>? outputs = null;

        lock (_syncRoot)
        {
            if (_disposed)
                return;

            _sendFlushPending |= flushPendingSend;
            if (_updateInProgress)
                return;

            _updateInProgress = true;

            try
            {
                _current = current;

                if (_updated == 0)
                {
                    _updated = 1;
                    _tsFlush = _current;
                }

                var slap = TimeDiff(_current, _tsFlush);

                if (slap >= 10000 || slap < -10000)
                {
                    _tsFlush = _current;
                    slap = 0;
                }

                if (slap >= 0)
                {
                    _tsFlush += _interval;
                    if (TimeDiff(_current, _tsFlush) >= 0)
                        _tsFlush = _current + _interval;
                }

                // Explicit sends may flush between ticks without moving the periodic deadline.
                if (slap >= 0 || _sendFlushPending)
                {
                    _sendFlushPending = false;
                    outputs = new List<byte[]>();
                    Flush(outputs);
                }
            }
            catch
            {
                _updateInProgress = false;
                throw;
            }
        }

        try
        {
            if (outputs == null)
                return;

            foreach (var output in outputs)
            {
                lock (_syncRoot)
                {
                    if (_disposed)
                        break;
                }

                // 用户回调不得在核心状态锁内执行：它可能阻塞、重入或触发 Dispose。
                _output(output, output.Length);
            }
        }
        finally
        {
            lock (_syncRoot)
            {
                _updateInProgress = false;
            }
        }
    }

    /// <summary>
    /// 检查下次更新时间
    /// </summary>
    public uint Check(uint current)
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return current;

            var tsFlush = _tsFlush;
            var tmFlush = int.MaxValue;
            var tmPacket = int.MaxValue;

            if (_updated == 0 || _sendFlushPending)
                return current;

            if (TimeDiff(current, tsFlush) >= 10000 || TimeDiff(current, tsFlush) < -10000)
                tsFlush = current;

            if (TimeDiff(current, tsFlush) >= 0)
                return current;

            tmFlush = TimeDiff(tsFlush, current);

            foreach (var seg in _sndBuf)
            {
                var diff = TimeDiff(seg.ResendTs, current);
                if (diff <= 0)
                    return current;
                if (diff < tmPacket)
                    tmPacket = diff;
            }

            var minimal = Math.Min(tmPacket, tmFlush);
            if (minimal >= _interval)
                minimal = (int)_interval;

            return current + (uint)minimal;
        }
    }

    /// <summary>
    /// 获取下一个数据包大小
    /// </summary>
    public int PeekSize()
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return -1;

            return PeekSizeCore();
        }
    }

    private int PeekSizeCore()
    {
        if (_rcvQueue.Count == 0)
            return -1;

        var first = _rcvQueue[0];
        if (first.Header.Frg == 0)
            return (int)first.Header.Len;

        // Frg 表示当前段之后还剩多少段；数量不足说明消息尚未收完整。
        if (_rcvQueue.Count < first.Header.Frg + 1)
            return -1;

        var length = 0;
        foreach (var seg in _rcvQueue)
        {
            length += (int)seg.Header.Len;
            if (seg.Header.Frg == 0)
                return length;
        }

        return -1;
    }

    /// <summary>
    /// 设置最大传输单元
    /// </summary>
    public int SetMtu(int mtu)
    {
        lock (_syncRoot)
        {
            if (_disposed || mtu < 50 || mtu < KcpSegmentHeader.HeaderSize)
                return -1;

            _mtu = (uint)mtu;
            _mss = _mtu - KcpSegmentHeader.HeaderSize;
            return 0;
        }
    }

    /// <summary>
    /// 设置窗口大小。接收窗口至少为 128 个分片，且不超过 wire 字段的 ushort 上限。
    /// </summary>
    public int SetWindowSize(int sndwnd, int rcvwnd)
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return -1;

            if (sndwnd > 0)
                _sndWnd = (uint)sndwnd;
            if (rcvwnd > 0)
                _rcvWnd = (uint)Math.Max(MinimumReceiveWindow, Math.Min(rcvwnd, ushort.MaxValue));
            return 0;
        }
    }

    /// <summary>
    /// 设置待发与未确认分片的总容量。缩小容量不会丢弃已接受的数据；达到上限后 Send 返回 -3。
    /// </summary>
    /// <param name="capacity">正整数分片数，默认 1024。</param>
    /// <returns>成功返回 0，已释放或容量非正数返回 -1。</returns>
    public int SetSendQueueCapacity(int capacity)
    {
        lock (_syncRoot)
        {
            if (_disposed || capacity <= 0)
                return -1;

            _sendQueueCapacity = capacity;
            return 0;
        }
    }

    /// <summary>
    /// 设置无延迟模式
    /// </summary>
    public int NoDelay(int nodelay, int interval, int resend, bool nc)
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return -1;

            if (nodelay >= 0)
            {
                _nodelay = (uint)nodelay;
                if (nodelay != 0)
                    _rxMinrto = 30;
                else
                    _rxMinrto = 100;
            }

            if (interval >= 0)
            {
                if (interval > 5000)
                    interval = 5000;
                else if (interval < 10)
                    interval = 10;
                _interval = (uint)interval;
            }

            if (resend >= 0)
            {
                // 暂不实现resend参数
            }

            // nc参数控制是否关闭拥塞控制
            if (nc)
            {
                _cwnd = _sndWnd;
                _incr = _sndWnd * _mss;
            }

            return 0;
        }
    }

    #region Private Methods

    private void Flush(List<byte[]> outputs)
    {
        var current = _current;
        var change = false;
        var lost = false;

        if (_updated == 0)
            return;

        var seg = KcpSegment.Rent();
        seg.Header.Conv = _conv;
        seg.Header.Cmd = (byte)KcpCommand.Ack;
        seg.Header.Wnd = (ushort)WndUnused();
        seg.Header.Una = _rcvNxt;

        // 发送ACK
        var count = _ackList.Count;
        for (var i = 0; i < count; i += 2)
        {
            if (i + 1 < count)
            {
                seg.Header.Sn = _ackList[i];
                seg.Header.Ts = _ackList[i + 1];
                OutputSeg(seg, outputs);
            }
        }
        _ackList.Clear();

        // 零窗口必须周期性探测，窗口恢复通知本身可能丢失。
        if (_rmtWnd == 0)
        {
            if (_probeWait == 0)
            {
                _probeWait = ProbeInterval;
                _tsProbe = current + _probeWait;
            }
            else if (TimeDiff(current, _tsProbe) >= 0)
            {
                _probeWait = Math.Min(_probeWait + _probeWait / 2, MaximumProbeInterval);
                _tsProbe = current + _probeWait;
                seg.Header.Cmd = (byte)KcpCommand.WindowsProbe;
                seg.Header.Sn = 0;
                seg.Header.Ts = 0;
                OutputSeg(seg, outputs);
            }
        }
        else
        {
            _probeWait = 0;
            _tsProbe = 0;
        }

        if (_windowUpdatePending)
        {
            seg.Header.Cmd = (byte)KcpCommand.WindowsResponse;
            seg.Header.Sn = 0;
            seg.Header.Ts = 0;
            OutputSeg(seg, outputs);
            _windowUpdatePending = false;
        }

        KcpSegment.Return(seg);

        // 计算窗口大小
        var cwnd = Math.Min(_sndWnd, _rmtWnd);
        if (_nodelay == 0)
            cwnd = Math.Min(cwnd, _cwnd);

        // 移动数据从发送队列到发送缓冲区
        while (TimeDiff(_sndNxt, _sndUna + cwnd) < 0)
        {
            if (_sndQueue.Count == 0)
                break;

            var newseg = _sndQueue[0];
            _sndQueue.RemoveAt(0);
            _sndBuf.Add(newseg);

            newseg.Header.Conv = _conv;
            newseg.Header.Cmd = (byte)KcpCommand.Push;
            newseg.Header.Wnd = (ushort)WndUnused();
            newseg.Header.Ts = current;
            newseg.Header.Sn = _sndNxt++;
            newseg.Header.Una = _rcvNxt;
            newseg.ResendTs = current;
            newseg.FastAck = 0;
            newseg.Xmit = 0;
        }

        // 计算重传超时
        var resent = (_nodelay == 0) ? 8u : 2u;
        var rtomin = (_nodelay == 0) ? (uint)_rxRto >> 3 : (uint)_rxMinrto;

        // 发送所有等待发送的段
        foreach (var segment in _sndBuf)
        {
            var needsend = false;
            var debug = TimeDiff(current, segment.ResendTs);

            if (segment.Xmit == 0)
            {
                needsend = true;
                segment.Xmit++;
                segment.ResendTs = current + (uint)_rxRto;
            }
            else if (TimeDiff(current, segment.ResendTs) >= 0)
            {
                needsend = true;
                segment.Xmit++;
                _xmit++;
                if (_nodelay == 0)
                    segment.ResendTs = current + (uint)_rxRto;
                else
                    segment.ResendTs = current + Math.Max((uint)_rxRto, rtomin);
                lost = true;
            }
            else if (segment.FastAck >= resent)
            {
                if (segment.Xmit <= 5)
                {
                    needsend = true;
                    segment.Xmit++;
                    segment.FastAck = 0;
                    segment.ResendTs = current + (uint)_rxRto;
                    change = true;
                }
            }

            if (needsend)
            {
                segment.Header.Ts = current;
                segment.Header.Wnd = (ushort)WndUnused();
                segment.Header.Una = _rcvNxt;

                OutputSeg(segment, outputs);

                if (segment.Xmit >= 3)
                {
                    _ssthresh = Math.Max(_cwnd / 2, 2);
                    _cwnd = _ssthresh + resent;
                    _incr = _cwnd * _mss;
                }
            }
        }

        // 更新拥塞窗口
        if (change)
        {
            var inflight = _sndNxt - _sndUna;
            _ssthresh = Math.Max(inflight / 2, 2);
            _cwnd = _ssthresh + resent;
            _incr = _cwnd * _mss;
        }

        if (lost)
        {
            _ssthresh = Math.Max(cwnd / 2, 2);
            _cwnd = 1;
            _incr = _mss;
        }

        if (_cwnd < 1)
        {
            _cwnd = 1;
            _incr = _mss;
        }
    }

    private static void OutputSeg(KcpSegment seg, List<byte[]> outputs)
    {
        var buffer = new byte[KcpSegmentHeader.HeaderSize + seg.Header.Len];
        var encoded = seg.Encode(buffer);
        if (encoded > 0)
        {
            outputs.Add(buffer);
        }
    }

    private uint WndUnused()
    {
        if (_rcvQueue.Count < _rcvWnd)
            return _rcvWnd - (uint)_rcvQueue.Count;
        return 0;
    }

    private void AckPush(uint sn, uint ts)
    {
        // ACK 可通过后续 UNA 或重传恢复；不能让重复包在两次 Flush 之间无限积压。
        if (_ackList.Count >= _rcvWnd * 2)
            return;

        _ackList.Add(sn);
        _ackList.Add(ts);
    }

    private void ParseData(KcpSegment newseg)
    {
        var sn = newseg.Header.Sn;

        if (TimeDiff(sn, _rcvNxt + _rcvWnd) >= 0 ||
            TimeDiff(sn, _rcvNxt) < 0)
        {
            _logger.LogWarning("[KCP.ParseData] 数据段序列号超出范围，丢弃: Sn={Sn}, RcvNxt={RcvNxt}, RcvWnd={RcvWnd}",
                sn, _rcvNxt, _rcvWnd);
            KcpSegment.Return(newseg);
            return;
        }

        var after = -1;
        var repeat = false;

        for (var i = _rcvBuf.Count - 1; i >= 0; i--)
        {
            var seg = _rcvBuf[i];
            if (seg.Header.Sn == sn)
            {
                repeat = true;
                break;
            }

            if (TimeDiff(sn, seg.Header.Sn) > 0)
            {
                after = i;
                break;
            }
        }

        if (!repeat)
        {
            if (after == -1)
            {
                _rcvBuf.Insert(0, newseg);
            }
            else
            {
                _rcvBuf.Insert(after + 1, newseg);
            }
        }
        else
        {
            KcpSegment.Return(newseg);
        }

        MoveReceiveBuffer();
    }

    private void MoveReceiveBuffer()
    {
        while (_rcvBuf.Count > 0)
        {
            var seg = _rcvBuf[0];

            if (seg.Header.Sn == _rcvNxt && _rcvQueue.Count < _rcvWnd)
            {
                _rcvBuf.RemoveAt(0);
                _rcvQueue.Add(seg);
                _rcvNxt++;
            }
            else
            {
                if (seg.Header.Sn != _rcvNxt)
                {
                    _logger.LogDebug("[KCP.ParseData] 段序列号不连续，停止移动: ExpectedSn={ExpectedSn}, ActualSn={ActualSn}",
                        _rcvNxt, seg.Header.Sn);
                }
                if (_rcvQueue.Count >= _rcvWnd)
                {
                    _logger.LogDebug("[KCP.ParseData] 接收队列已满，停止移动: QueueCount={QueueCount}, RcvWnd={RcvWnd}",
                        _rcvQueue.Count, _rcvWnd);
                }
                break;
            }
        }
    }

    private void ParseUna(uint una)
    {
        for (var i = 0; i < _sndBuf.Count; i++)
        {
            if (TimeDiff(una, _sndBuf[i].Header.Sn) > 0)
            {
                KcpSegment.Return(_sndBuf[i]);
                _sndBuf.RemoveAt(i);
                i--;
            }
            else
            {
                break;
            }
        }
    }

    private void ParseAck(uint sn)
    {
        if (TimeDiff(sn, _sndUna) < 0 || TimeDiff(sn, _sndNxt) >= 0)
            return;

        for (var i = 0; i < _sndBuf.Count; i++)
        {
            var seg = _sndBuf[i];
            if (sn == seg.Header.Sn)
            {
                KcpSegment.Return(seg);
                _sndBuf.RemoveAt(i);
                break;
            }

            if (TimeDiff(sn, seg.Header.Sn) < 0)
                break;
        }
    }

    private void ParseFastAck(uint sn, uint ts)
    {
        if (TimeDiff(sn, _sndUna) < 0 || TimeDiff(sn, _sndNxt) >= 0)
            return;

        foreach (var seg in _sndBuf)
        {
            if (TimeDiff(sn, seg.Header.Sn) < 0)
                break;
            else if (sn != seg.Header.Sn)
                seg.FastAck++;
        }
    }

    private void ShrinkBuf()
    {
        if (_sndBuf.Count > 0)
            _sndUna = _sndBuf[0].Header.Sn;
        else
            _sndUna = _sndNxt;
    }

    private void UpdateRtt(int rtt)
    {
        if (_rxSrtt == 0)
        {
            _rxSrtt = rtt;
            _rxRttval = rtt / 2;
        }
        else
        {
            var delta = rtt - _rxSrtt;
            if (delta < 0)
                delta = -delta;
            _rxRttval = (3 * _rxRttval + delta) / 4;
            _rxSrtt = (7 * _rxSrtt + rtt) / 8;
            if (_rxSrtt < 1)
                _rxSrtt = 1;
        }

        var rto = _rxSrtt + Math.Max((int)_interval, 4 * _rxRttval);
        _rxRto = Math.Max(_rxMinrto, Math.Min(rto, 60000));
    }

    private static int TimeDiff(uint later, uint earlier)
    {
        return (int)(later - earlier);
    }

    #endregion

    /// <summary>
    /// 释放资源
    /// </summary>
    public void Dispose()
    {
        lock (_syncRoot)
        {
            if (_disposed)
                return;

            _disposed = true;

            // Flush 已把待输出段编码为独立 byte[] 后才释放锁，因此这里可安全清理协议状态；
            // 正在执行的用户 output 回调不持有 KcpSegment，也不需要等待本锁。
            foreach (var seg in _sndQueue)
                KcpSegment.Return(seg);
            _sndQueue.Clear();

            foreach (var seg in _rcvQueue)
                KcpSegment.Return(seg);
            _rcvQueue.Clear();

            foreach (var seg in _sndBuf)
                KcpSegment.Return(seg);
            _sndBuf.Clear();

            foreach (var seg in _rcvBuf)
                KcpSegment.Return(seg);
            _rcvBuf.Clear();

            _ackList.Clear();
        }
    }
}
