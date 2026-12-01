using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Ssh;

namespace TalosDesk.Tunnel;

/// <summary>自研 HTTP 通道的拨号策略。集中在一处,是因为「走哪条路」的组合比构造重载更好读。</summary>
internal sealed class BuiltInHttpOptions
{
    /// <summary>「代理设置」里那条连路的 Id(我们自己的隧道 / 跳板)。</summary>
    public string ProxyId { get; init; } = "";

    /// <summary>直接给一条连路,不必先落进「代理设置」仓库(探针用)。</summary>
    public ProxyRecord? FixedProxy { get; init; }

    /// <summary>不校验证书:订阅常挂在自签或换过证书的 CDN 后面,这一条是给订阅留的。</summary>
    public bool AllowInsecure { get; init; }

    /// <summary>没配我们自己的代理时,要不要顺着系统的 HTTP 代理出去。</summary>
    public bool UseSystemProxy { get; init; }

    /// <summary>测试注入:替掉系统代理探测。</summary>
    public Func<Uri, (string Host, int Port)?>? SystemProxy { get; init; }

    /// <summary>测试注入:完全接管拨号,其余选项不生效。</summary>
    public Func<string, int, bool, CancellationToken, Task<Stream>>? Dial { get; init; }
}

/// <summary>
/// 自己实现的 HTTP/1.1 出网通道:TCP(或代理连路)→ 内置 TLS → HTTP/1.1。
///
/// 【为什么不用 SocketsHttpHandler】它的 TLS 只能走系统栈。Windows 10 的 Schannel
/// 没有可用的 TLS 1.3 客户端,于是「隧道里再到目标网站」这一跳只能降到 1.2 ——
/// 只支持 1.3 的站点直接连不上。要让这一跳也走内置实现,只能连 HTTP 一起自己铺。
///
/// 【代价】没有连接复用(每条请求一次 TCP + TLS 握手)。模型请求是秒级的长事务,
/// 多一次握手不显眼;换来的是「不管装在什么系统上,行为都一样」。
/// </summary>
internal sealed class BuiltInHttpHandler : HttpMessageHandler
{
    /// <summary>最多跟几跳。机场把订阅挂 CDN、中转站把请求甩到区域节点,通常一两跳就到底。</summary>
    private const int MaxRedirects = 5;

    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(40);

    private static readonly HashSet<int> RedirectCodes = new() { 301, 302, 303, 307, 308 };

    private readonly BuiltInHttpOptions _options;
    private readonly Func<string, int, bool, CancellationToken, Task<Stream>> _dial;

    public BuiltInHttpHandler(string proxyId) : this(new BuiltInHttpOptions { ProxyId = proxyId })
    {
    }

    public BuiltInHttpHandler(string proxyId, bool allowInsecure, bool useSystemProxy)
        : this(new BuiltInHttpOptions
        {
            ProxyId = proxyId,
            AllowInsecure = allowInsecure,
            UseSystemProxy = useSystemProxy,
        })
    {
    }

    internal BuiltInHttpHandler(ProxyRecord proxy) : this(new BuiltInHttpOptions { FixedProxy = proxy })
    {
    }

    internal BuiltInHttpHandler(Func<string, int, bool, CancellationToken, Task<Stream>> dial)
        : this(new BuiltInHttpOptions { Dial = dial })
    {
    }

    internal BuiltInHttpHandler(BuiltInHttpOptions options)
    {
        _options = options;
        _dial = options.Dial ?? DialAsync;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var uri = request.RequestUri ?? throw new HttpRequestException("请求没有 URL");
        var method = request.Method;

        // 请求体与头只取一次:重定向只是换地址,内容不必重新序列化。
        var body = request.Content is null
            ? Array.Empty<byte>()
            : await request.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);

        var headers = Snapshot(request);

        for (var hop = 0; ; hop++)
        {
            var secure = uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);
            var port = uri.IsDefaultPort ? (secure ? 443 : 80) : uri.Port;

            Stream? stream = null;

            try
            {
                stream = await _dial(uri.Host, port, secure, ct).ConfigureAwait(false);

                // 显式 Host 只对用户最初写下的那个地址有意义;跟着跳转过去之后就该用新地址。
                var host = hop == 0 && !string.IsNullOrWhiteSpace(request.Headers.Host)
                    ? request.Headers.Host!
                    : uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}";
                var target = string.IsNullOrEmpty(uri.PathAndQuery) ? "/" : uri.PathAndQuery;

                await Http11Protocol
                    .WriteRequestAsync(stream, method.Method, target, host, headers, body, ct)
                    .ConfigureAwait(false);

                var (head, leftover) = await Http11Protocol.ReadHeadAsync(stream, ct).ConfigureAwait(false);

                if (hop < MaxRedirects
                    && RedirectCodes.Contains(head.StatusCode)
                    && TryResolve(uri, head.Find("Location"), out var next))
                {
                    // 重定向的响应体不读:我们发的是 Connection: close,
                    // 丢掉这条连接比读完一张网页便宜得多。
                    stream.Dispose();
                    stream = null;

                    if (!SameOrigin(uri, next))
                        headers = DropSecrets(headers);

                    if (MethodBecomesGet(head.StatusCode, method))
                    {
                        method = HttpMethod.Get;
                        body = Array.Empty<byte>();
                        headers = DropContentHeaders(headers);
                    }

                    uri = next;
                    continue;
                }

                var response = new HttpResponseMessage((HttpStatusCode)head.StatusCode)
                {
                    ReasonPhrase = head.Reason,
                    RequestMessage = request,
                    Version = HttpVersion.Version11,
                };

                // 响应体的所有权交给 HttpContent:它被关掉时流会带着整条连接一起拆。
                response.Content = new StreamContent(Http11Protocol.CreateBody(stream, head, leftover));
                stream = null;

                CopyHeaders(response, head);
                return response;
            }
            catch (OperationCanceledException)
            {
                stream?.Dispose();
                throw;
            }
            catch (HttpRequestException)
            {
                stream?.Dispose();
                throw;
            }
            catch (Exception ex)
            {
                stream?.Dispose();
                throw new HttpRequestException($"请求 {uri.Host} 失败:{ex.Message}", ex);
            }
        }
    }

    private static List<(string Name, string Value)> Snapshot(HttpRequestMessage request)
    {
        var headers = new List<(string Name, string Value)>();

        foreach (var header in request.Headers)
            headers.Add((header.Key, string.Join(", ", header.Value)));

        if (request.Content is not null)
        {
            foreach (var header in request.Content.Headers)
                headers.Add((header.Key, string.Join(", ", header.Value)));
        }

        // 我们不做压缩解码以外的内容协商:让对端别压,省一层也省一份不确定。
        if (!request.Headers.Contains("Accept-Encoding"))
            headers.Add(("Accept-Encoding", "identity"));

        return headers;
    }

    private static void CopyHeaders(HttpResponseMessage response, Http11Head head)
    {
        foreach (var (name, value) in head.Headers)
        {
            // 这四个已经「在流上体现」了:留着会让 HttpContent 再次按它加工,
            // 比如以为还要 chunk 解码、或以为 body 还是压缩的。
            if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)
                || name.Equals("Content-Encoding", StringComparison.OrdinalIgnoreCase))
                continue;

            if (!response.Headers.TryAddWithoutValidation(name, value))
                response.Content.Headers.TryAddWithoutValidation(name, value);
        }
    }

    /// <summary>相对地址按当前地址补全;只接受 http/https,免得被甩到 file:// 之类的地方。</summary>
    private static bool TryResolve(Uri current, string? location, out Uri next)
    {
        next = current;

        if (string.IsNullOrWhiteSpace(location))
            return false;

        if (!Uri.TryCreate(current, location.Trim(), out var resolved))
            return false;

        if (!resolved.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !resolved.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            return false;

        next = resolved;
        return true;
    }

    private static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;

    /// <summary>跳到别人的域名上,凭据就不能跟着走了 —— 这是浏览器与 HttpClient 的共同规则。</summary>
    private static List<(string Name, string Value)> DropSecrets(List<(string Name, string Value)> headers) =>
        headers.Where(h =>
                !h.Name.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                && !h.Name.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                && !h.Name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase))
            .ToList();

    private static List<(string Name, string Value)> DropContentHeaders(List<(string Name, string Value)> headers) =>
        headers.Where(h => !h.Name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>301/302/303 会把 POST 降成 GET(浏览器行为);307/308 明确要求原样重发。</summary>
    private static bool MethodBecomesGet(int status, HttpMethod method) =>
        method != HttpMethod.Get
        && method != HttpMethod.Head
        && status is 301 or 302 or 303;

    private async Task<Stream> DialAsync(string host, int port, bool secure, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ConnectTimeout);

        ProxyRecord? proxy = _options.FixedProxy;
        if (proxy is null && !string.IsNullOrWhiteSpace(_options.ProxyId))
        {
            proxy = ProxyStore.Instance.Find(_options.ProxyId)
                ?? throw new HttpRequestException("这条模型配置指定的代理设置已经不存在,请到「代理设置」里重选或改成直连");
        }

        Stream stream;

        if (proxy is not null)
        {
            // ProxyConnector 是同步的(SSH / 隧道握手都在这条线上),丢到线程池,别卡住调用方。
            var link = await Task.Run(
                () => ProxyConnector.Connect(host, port, TimeSpan.Zero, proxy, null, budget.Token),
                budget.Token).ConfigureAwait(false);

            AppLog.Write($"HTTP 请求 {link.Route} → {host}:{port}");
            stream = new OwnedStream(link.Stream, link);
        }
        else if (TrySystemProxy(host, port, secure, out var endpoint))
        {
            var link = await Task.Run(
                () => HttpProxyConnector.Connect(endpoint.Host, endpoint.Port, host, port, ConnectTimeout),
                budget.Token).ConfigureAwait(false);

            AppLog.Write($"HTTP 请求 {link.Route} → {host}:{port}");
            stream = new OwnedStream(link.Stream, link);
        }
        else
        {
            var client = new TcpClient { NoDelay = true };
            try
            {
                await client.ConnectAsync(host, port, budget.Token).ConfigureAwait(false);
                stream = new OwnedStream(client.GetStream(), client);
            }
            catch
            {
                client.Dispose();
                throw;
            }
        }

        if (!secure)
            return stream;

        // 目标网站的 TLS 同样用内置实现:系统栈在 Win10 上只到 1.2,而且「隧道一层、
        // 目标一层」用两套实现,最容易长出「这台机器能连、那台不能」的问题。
        var node = new TunnelNode
        {
            Name = host,
            Server = host,
            Port = port,
            UseTls = true,
            Sni = host,
            Alpn = "http/1.1",
            AllowInsecure = _options.AllowInsecure,
            Transport = TunnelTransport.Tcp,
        };

        if (_options.AllowInsecure)
            AppLog.Write($"{host} 的证书不做校验(调用方要求)");

        try
        {
            return await Task
                .Run(
                    () => BouncyCastleTlsStream.Wrap(
                        stream,
                        node,
                        version => AppLog.Write($"目标站 {version} ← {host}")),
                    budget.Token)
                .ConfigureAwait(false);
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private bool TrySystemProxy(string host, int port, bool secure, out (string Host, int Port) endpoint)
    {
        endpoint = default;

        if (!_options.UseSystemProxy)
            return false;

        // 探测看的是「发往这个地址要不要经代理」,协议与端口都得对上,否则 PAC 的规则会判错。
        var scheme = secure ? Uri.UriSchemeHttps : Uri.UriSchemeHttp;
        var target = new Uri($"{scheme}://{host}:{port}/");

        var found = _options.SystemProxy is not null
            ? _options.SystemProxy(target)
            : SystemProxyProbe.Resolve(target);

        if (found is null)
            return false;

        endpoint = found.Value;
        return true;
    }
}
