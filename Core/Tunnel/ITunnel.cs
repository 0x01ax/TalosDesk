using System.IO;

namespace TalosDesk.Tunnel;

/// <summary>
/// 一种订阅协议的隧道。输入是「目标 host:port」,输出是一条已经可以和目标
/// 直接收发字节的流 —— 证书、握手、加密全部在这一层做完。
///
/// 五种实现(SS / SS2022 / Trojan / VLESS / VMess)都满足这个形状,
/// 上层(ProxyConnector / Agent 的 HttpClient)只认它,不认协议。
///
/// Hysteria2 同样落在这个接口上,只是它底下不是一条 TCP 流,而是自己建的 QUIC 连接。
/// 对上层来说没区别:拿到的仍是一条能和目标收发字节的 Stream。
/// </summary>
public interface ITunnel
{
    /// <summary>给人看的一句话:协议 + 传输 + 地址,日志与错误里用。</summary>
    string Describe { get; }

    Task<Stream> OpenAsync(string host, int port, CancellationToken ct);
}

/// <summary>
/// 节点 → 实现的分派。新增协议只在这里加一行,别处不用动。
/// </summary>
public static class TunnelRegistry
{
    public static ITunnel For(TunnelNode node) => node.Protocol switch
    {
        TunnelProtocol.Shadowsocks => new SsTunnel(node),
        TunnelProtocol.Shadowsocks2022 => new SsTunnel(node),
        TunnelProtocol.Trojan => new TrojanTunnel(node),
        TunnelProtocol.Vless => new VlessTunnel(node),
        TunnelProtocol.Vmess => new VmessTunnel(node),
        TunnelProtocol.Hysteria2 => new Hysteria2Tunnel(node),
        _ => throw new TunnelException($"没有实现的协议 {node.Protocol}"),
    };

    /// <summary>
    /// 同步打开一条隧道。设备建连、RDP/VNC 握手这些老路径都是同步的,
    /// 而协议实现是异步的 —— 在这里收口,调用方不用各自 GetAwaiter。
    /// </summary>
    public static Stream Open(TunnelNode node, string host, int port, TimeSpan timeout, CancellationToken ct)
    {
        var reason = TunnelRules.Unusable(node);
        if (reason is not null)
            throw new TunnelException($"{node.Name}:{reason}");

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout > TimeSpan.Zero)
            budget.CancelAfter(timeout);

        try
        {
            return For(node).OpenAsync(host, port, budget.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TunnelException($"{node.Name} 建连超时({(timeout > TimeSpan.Zero ? timeout.TotalSeconds : TunnelDialer.DefaultTimeout.TotalSeconds):0} 秒)");
        }
    }
}
