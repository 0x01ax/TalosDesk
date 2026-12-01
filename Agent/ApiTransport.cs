using System.Net.Http;
using TalosDesk.Tunnel;

namespace TalosDesk.Agent;

/// <summary>
/// 模型请求的出网通道:按「代理设置」里的一条连路把 HTTP 连接铺出去。
///
/// 【为什么不用 SocketsHttpHandler 了】ConnectCallback 只接管「连接从哪来」,
/// 它之上的 TLS 仍由系统栈做 —— Win10 的 Schannel 没有可用的 TLS 1.3 客户端,
/// 隧道里再到目标网站那一跳就只能降到 1.2。现在整套交给 <see cref="BuiltInHttpHandler"/>:
/// TCP(或代理连路)、TLS、HTTP/1.1 全是我们自己的实现,系统栈不再参与。
///
/// 【为什么每次请求才找代理】用户随时可能去「代理设置」改地址或删掉一条。
/// handler 本身不缓存连路,代理记录在拨号那一刻现查。
/// </summary>
public static class ApiTransport
{
    private static readonly Dictionary<string, HttpClient> Clients = new(StringComparer.Ordinal);

    private static readonly object Gate = new();

    /// <summary>requestTimeout 为 <see cref="TimeSpan.Zero"/> 表示不限时(流式响应交给自己那套截止时间)。</summary>
    public static HttpClient For(string proxyId, TimeSpan requestTimeout)
    {
        var key = $"{proxyId}|{requestTimeout.TotalMilliseconds}";

        lock (Gate)
        {
            if (Clients.TryGetValue(key, out var cached))
                return cached;
        }

        var client = Create(proxyId, requestTimeout);

        lock (Gate)
        {
            Clients[key] = client;
        }

        return client;
    }

    /// <summary>直连(没有代理)时也走同一套内置实现,只是拨号那一步不经过代理。</summary>
    public static HttpClient Direct(TimeSpan requestTimeout) => For("", requestTimeout);

    private static HttpClient Create(string proxyId, TimeSpan requestTimeout) =>
        new(new BuiltInHttpHandler(proxyId))
        {
            Timeout = requestTimeout <= TimeSpan.Zero ? Timeout.InfiniteTimeSpan : requestTimeout,
        };
}
