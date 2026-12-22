using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

// RDP-UDP 传输(MS-RDPEMT):Multitransport 协商、隧道线程、Soft-Sync 出站切换。
// 状态机与字节布局对照 FreeRDP multitransport.c / server_tunnel.c。
// 协议默认关闭,只有 RdpClient.Connect(..., udpTransport: true) 才会声明并接受。
public sealed partial class RdpClient : IRemoteSession
{
    /// <summary>从 UDP 握手到收到 Create Response 的时限;超时后回 E_ABORT 继续走 TCP。</summary>
    private const int TunnelOpenTimeoutMs = 20000;

    /// <summary>本次连接是否显式启用了 RDP-UDP 传输。</summary>
    private bool _udpTransportEnabled;

    /// <summary>服务端在 SC_MULTITRANSPORT 里回的能力位(0 表示没回)。</summary>
    private uint _serverMultitransport;

    /// <summary>SC_MCS_MSGCHANNEL 回的消息通道号(0 表示服务端没开消息通道)。
    /// Server Initiate Multitransport Request 与客户端回执都走这条通道。</summary>
    private ushort _messageChannel;

    private readonly ConcurrentQueue<byte[]> _tunnelInbox = new();
    private readonly object _tunnelLock = new();
    private volatile RdpTunnelConnection? _tunnel;
    private Thread? _tunnelThread;
    private CancellationTokenSource? _tunnelAbort;

    /// <summary>隧道已通过 Create Response(对应 FreeRDP 的 TUNNEL_READY)。</summary>
    private volatile bool _tunnelReady;

    /// <summary>drdynvc 出站是否已按 Soft-Sync 切到隧道;只在收到响应后置一次。</summary>
    private volatile bool _drdynvcOnTunnel;

    /// <summary>
    /// 处理 Server Initiate Multitransport Request(走 MCS 消息通道,带 4 字节安全头)。
    /// 在 Pump 线程调用。不满足条件的场合一律回 E_ABORT,主连接继续走 TCP。
    /// </summary>
    private void HandleMultitransportRequest(MultitransportInitiateRequest request)
    {
        var protocol = request.RequestedProtocol switch
        {
            RdpMultitransport.ProtocolUdpFecR => "可靠 UDP(UDPFECR)",
            RdpMultitransport.ProtocolUdpFecL => "尽力而为 UDP(UDPFECL)",
            _ => $"未知协议 {request.RequestedProtocol}",
        };
        _log($"收到 Server Initiate Multitransport Request(requestId={request.RequestId},协议={protocol})");

        string? decline = null;
        if (!_udpTransportEnabled)
            decline = "本次连接未启用 RDP-UDP 传输";
        else if (request.RequestedProtocol != RdpMultitransport.ProtocolUdpFecR)
            decline = "只实现了可靠 UDP(UDPFECR)";
        else if ((_serverMultitransport & RdpMultitransport.TransportUdpFecR) == 0)
            decline = $"服务端能力位未声明可靠 UDP(0x{_serverMultitransport:X})";
        else if (_conn.UsesProxy)
            decline = "主连接经过代理或跳板机,UDP 到不了服务端";
        else if (string.IsNullOrEmpty(_conn.CertificateSha256))
            decline = "主连接没有 TLS 证书指纹,无法校验隧道证书";
        else
        {
            lock (_tunnelLock)
            {
                if (_tunnelAbort is not null || _tunnel is not null || _tunnelThread is { IsAlive: true })
                    decline = "已经有一条隧道在运行";
            }
        }

        if (decline is not null)
        {
            _log($"拒绝 multitransport 请求: {decline},回 E_ABORT 继续走 TCP");
            SendMultitransportResponse(request.RequestId, RdpMultitransport.EAbort);
            return;
        }

        var abort = new CancellationTokenSource();
        lock (_tunnelLock)
        {
            if (_disposed)
            {
                abort.Dispose();
                return;
            }

            _tunnelAbort = abort;
            var thread = new Thread(() => TunnelLoop(request, abort))
            {
                IsBackground = true,
                Name = "rdp-tunnel",
            };
            _tunnelThread = thread;
            thread.Start();
        }
    }

    /// <summary>
    /// 隧道线程:建 UDP+TLS+CreateRequest → 等 Create Response → 按需回 S_OK → 持续读 Tunnel Data 入队。
    /// 建隧道阶段失败回 E_ABORT 继续 TCP;进入 READY 后再失败则结束主连接(通道无法退回 TCP)。
    /// </summary>
    private void TunnelLoop(MultitransportInitiateRequest request, CancellationTokenSource abort)
    {
        RdpTunnelConnection? tunnel = null;
        try
        {
            using (var openCts = CancellationTokenSource.CreateLinkedTokenSource(abort.Token))
            {
                openCts.CancelAfter(TunnelOpenTimeoutMs);
                tunnel = RdpTunnelConnection.Open(
                    _conn.Host, _conn.Port, request.RequestId, request.SecurityCookie,
                    _conn.CertificateSha256, _log, openCts.Token);
            }

            lock (_tunnelLock)
            {
                if (_disposed || abort.IsCancellationRequested)
                {
                    tunnel.Dispose();
                    return;
                }

                _tunnel = tunnel;
            }

            _tunnelReady = true;
            if ((_serverMultitransport & RdpMultitransport.SoftSyncTcpToUdp) != 0)
            {
                // 只有服务端也协商了 Soft-Sync(0x200)才回 S_OK;否则不报告成功。
                if (!SendMultitransportResponse(request.RequestId, 0))
                    throw new RdpException("回复 multitransport S_OK 失败");
                _log("RDP-UDP 隧道就绪,已回 S_OK,等 Soft-Sync Request");
            }
            else
            {
                _log("RDP-UDP 隧道就绪,服务端未协商 Soft-Sync,不发 S_OK");
            }

            // 握手期间(_alive 尚未置 true)Bootstrap 就会触发 multitransport,这里不能看 _alive,
            // 否则隧道刚就绪就误判成会话已结束而收尾。会话关闭统一走 Dispose(置 _disposed 并取消 abort)。
            while (!_disposed && !abort.IsCancellationRequested)
            {
                if (!tunnel.TryReadPdu(out var action, out var payload))
                    throw new RdpException("RDP-UDP 隧道被对端关闭");

                // 隧道载荷就是裸的 drdynvc 报文,交回 Pump 线程处理,避免多线程碰 drdynvc/GFX 状态。
                if (action == RdpTunnelWire.ActionData && payload.Length > 0)
                    _tunnelInbox.Enqueue(payload);
                // 其它 Action(Create Response 重发等)忽略
            }
        }
        catch (OperationCanceledException) when (abort.IsCancellationRequested || _disposed)
        {
            // 会话关闭或主动取消:静默收尾
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                if (_tunnelReady)
                {
                    // 已进入 READY 后断开:通道没法退回 TCP,按主传输断掉处理,让上层走重连。
                    _log($"RDP-UDP 隧道中断,结束会话: {ex.Message}");
                    try
                    {
                        _conn.Dispose();
                    }
                    catch
                    {
                        // 关主连接只是为了让读循环尽快醒来
                    }
                }
                else
                {
                    _log($"RDP-UDP 隧道建立失败,回 E_ABORT 继续走 TCP: {ex.Message}");
                    SendMultitransportResponse(request.RequestId, RdpMultitransport.EAbort);
                }
            }
        }
        finally
        {
            _tunnelReady = false;
            _drdynvcOnTunnel = false;
            lock (_tunnelLock)
            {
                if (ReferenceEquals(_tunnel, tunnel))
                    _tunnel = null;
                if (ReferenceEquals(_tunnelAbort, abort))
                {
                    _tunnelAbort = null;
                    _tunnelThread = null;
                }
            }

            while (_tunnelInbox.TryDequeue(out _))
            {
                // 丢弃隧道残留数据
            }

            try
            {
                tunnel?.Dispose();
            }
            catch
            {
                // 关闭失败不影响收尾
            }

            abort.Dispose();
        }
    }

    /// <summary>回 Client Initiate Multitransport Response(12 字节,自带 4 字节安全头)。</summary>
    private bool SendMultitransportResponse(uint requestId, int hr)
    {
        try
        {
            var pdu = RdpMultitransport.BuildInitiateResponse(requestId, hr);
            lock (_sendLock)
            {
                if (_disposed)
                    return false;
                // 规范(与 FreeRDP 一致):回执走 MCS 消息通道,不是 I/O 通道。
                var channel = _messageChannel != 0 ? _messageChannel : _ioChannel;
                _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, channel, pdu));
            }

            _log($"已回 Client Initiate Multitransport Response(requestId={requestId},hr=0x{(uint)hr:X8})");
            return true;
        }
        catch (Exception ex)
        {
            _log($"回 multitransport 响应失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>把隧道线程攒下的 drdynvc 报文在 Pump 线程上处理掉。</summary>
    private void DrainTunnelInbox()
    {
        while (_tunnelInbox.TryDequeue(out var payload))
            HandleDrdynvcPayload(payload);
    }

    /// <summary>
    /// 处理 Soft-Sync Request(主连接 drdynvc 静态通道上的裸报文):回 Soft-Sync Response,
    /// 隧道就绪时把 drdynvc 出站切到隧道。响应必须走 TCP,且在切入隧道之前发出。
    /// </summary>
    private void HandleSoftSyncRequest(SoftSyncRequest request)
    {
        var move = _tunnelReady && _tunnel is not null;

        var listed = "";
        if (request.Tunnels.Length > 0)
        {
            var parts = new List<string>(request.Tunnels.Length);
            foreach (var item in request.Tunnels)
                parts.Add($"类型 {item.TunnelType}({item.ChannelIds.Length} 个通道)");
            listed = string.Join(",", parts);
        }

        _log($"收到 Soft-Sync Request(flags=0x{request.Flags:X},隧道 [{listed}])");

        // 持 _sendLock 把「发响应」和「置 _drdynvcOnTunnel」连成一步:别的线程要么在响应之前走 TCP,
        // 要么在置位之后走隧道,不会在 Response 已发后还往 TCP 写 drdynvc 数据。
        lock (_sendLock)
        {
            if (_drdynvcChannel is { } drdynvc)
            {
                var response = move
                    ? RdpMultitransport.BuildSoftSyncResponse([RdpMultitransport.TunnelTypeUdpFecR])
                    : RdpMultitransport.BuildSoftSyncResponse([]);
                SendChannelData(drdynvc, response);
            }

            if (move)
                _drdynvcOnTunnel = true;
        }

        if (move)
            _log("Soft-Sync 完成,drdynvc 出站切到 RDP-UDP 隧道");
        else
            _log("Soft-Sync 完成,隧道未就绪,drdynvc 继续走 TCP");
    }
}
