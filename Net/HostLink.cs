using System.IO;

namespace TalosDesk.Net;

/// <summary>
/// 一条到目标的「连路」:可能是一根直接的 TCP,也可能是从跳板机里伸出来的隧道。
///
/// 上层只认 Stream,不关心脚底下是什么,所以这里统一成 Stream + 一个给人看的 Route,
/// 出问题时日志里能说清"是直连失败还是跳板失败"。
///
/// 它放在 Net 而不是 Ssh 目录下:SSH、RDP、VNC、Telnet 用的是同一条连路,
/// 这不是某一个协议的私产。协议层只负责在拿到的流上跑自己的握手。
/// </summary>
public sealed class HostLink : IDisposable
{
    private readonly IDisposable[] _owners;

    /// <summary>谁把这条流交出来的,就由谁负责关掉。owners 会按反序释放。</summary>
    public HostLink(Stream stream, string route, params IDisposable[] owners)
    {
        Stream = stream;
        Route = route;
        _owners = owners;
    }

    public Stream Stream { get; }

    /// <summary>"直连" / "经 SOCKS5 1.2.3.4:1080" / "经跳板机 堡垒-1"。</summary>
    public string Route { get; }

    public void Dispose()
    {
        // 反序:先拆隧道再关它下面那条连接,否则下面的连接一断,拆隧道的报文就发不出去了。
        for (var i = _owners.Length - 1; i >= 0; i--)
        {
            try { _owners[i].Dispose(); }
            catch (Exception) { /* 已经在拆了 */ }
        }
    }
}
