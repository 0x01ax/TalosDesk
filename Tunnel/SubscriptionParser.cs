using System.Text;
using System.Text.Json;
using TalosDesk.Hosts;
using TalosDesk.Quic;

namespace TalosDesk.Tunnel;

/// <summary>
/// 订阅里的一条节点。认得出的协议给出 <see cref="Node"/>;认不出的
/// (tuic / anytls / wireguard …)保留原始类型并写明原因,导入时灰显而不是静默丢掉。
/// </summary>
public sealed class SubscriptionEntry
{
    public string Name { get; init; } = "";
    public string RawType { get; init; } = "";
    public string Endpoint { get; init; } = "";
    public string RawLine { get; init; } = "";
    public TunnelNode? Node { get; init; }

    /// <summary>
    /// 非隧道行(socks5:// http:// 代理池)落成的普通代理设置。
    /// 与 <see cref="Node"/> 二者只会有一个不为 null。
    /// </summary>
    public ProxyRecord? Proxy { get; init; }

    /// <summary>不能用时的原因(协议不支持 / 字段缺失 / 本实现未覆盖)。</summary>
    public string? Unsupported { get; init; }

    public bool Usable => Unsupported is null && (Node is not null || Proxy is not null);
}

/// <summary>
/// 订阅解析:一份文本 → 节点列表。支持四种常见形状:
///   1. Clash 配置(YAML,可能被 base64 包一层)
///   2. 每行一条分享链接(ss:// trojan:// vless:// vmess://)
///   3. base64 包裹的分享链接列表(v2ray 订阅常见)
///   4. 明文代理池(host:port:user:pass 或 socks5://…)
///
/// 【为什么手写 YAML】只需要读 proxies 这一个列表 + 两层嵌套(ws-opts/grpc-opts),
/// 引一个 YAML 库要连带着处理锚点、多文档、类型推断,反而更难维护。
/// 解析失败一律降级为「这个格式认不出」,不猜。
/// </summary>
public static class SubscriptionParser
{
    public static List<SubscriptionEntry> Parse(string content)
    {
        if (string.IsNullOrWhiteSpace(content))
            return new List<SubscriptionEntry>();

        // 先按原文试;不成再当 base64 解一次(机场订阅两种都常见)。
        var entries = ParsePlain(content);
        if (entries.Count > 0)
            return entries;

        if (TryBase64(content, out var decoded))
            return ParsePlain(decoded);

        return entries;
    }

    private static List<SubscriptionEntry> ParsePlain(string content)
    {
        var trimmed = content.TrimStart();

        if (trimmed.StartsWith('{') && trimmed.Contains("\"proxies\"", StringComparison.Ordinal))
        {
            var fromJson = ParseJsonProxies(trimmed);
            if (fromJson.Count > 0)
                return fromJson;
        }

        if (LooksLikeClashYaml(content))
        {
            var fromYaml = TryParseClashYaml(content);
            if (fromYaml.Count > 0)
                return fromYaml;
        }

        var byLine = new List<SubscriptionEntry>();
        foreach (var rawLine in content.Replace("\r", "").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#') || line.StartsWith("//", StringComparison.Ordinal))
                continue;

            var entry = ParseUri(line) ?? ParseProxyPoolLine(line);
            if (entry is not null)
                byLine.Add(entry);
        }

        return byLine;
    }

    private static bool LooksLikeClashYaml(string content) =>
        content.Contains("\nproxies:", StringComparison.Ordinal)
        || content.TrimStart().StartsWith("proxies:", StringComparison.Ordinal)
        || content.Contains("\nproxy-groups:", StringComparison.Ordinal);

    // ---- 分享链接 ----

    private static SubscriptionEntry? ParseUri(string line)
    {
        var scheme = line.Split("://", 2)[0].ToLowerInvariant();
        return scheme switch
        {
            "ss" => ParseSsUri(line),
            "trojan" => ParseTrojanUri(line),
            "vless" => ParseVlessUri(line),
            "vmess" => ParseVmessUri(line),
            "hysteria2" or "hy2" => ParseHysteria2Uri(line),
            _ => null,
        };
    }

    /// <summary>
    /// hysteria2://认证@主机:端口/?insecure=1&amp;sni=…&amp;obfs=salamander&amp;obfs-password=…#名字
    ///
    /// 与 v2ray 系链接不同,它的认证就是一段不透明字符串(可能写成 user:pass)。
    /// 端口在一些机场是区间或列表(端口跳跃),这里只取第一个 —— 通不通用由测试说话,
    /// 总比把整条节点当成「解析不了」扔掉强。
    /// </summary>
    private static SubscriptionEntry ParseHysteria2Uri(string line)
    {
        var schemeEnd = line.IndexOf("://", StringComparison.Ordinal);
        var body = line[(schemeEnd + 3)..];

        var name = "";
        var hash = body.IndexOf('#');
        if (hash >= 0)
        {
            name = Uri.UnescapeDataString(body[(hash + 1)..]);
            body = body[..hash];
        }

        var query = "";
        var q = body.IndexOf('?');
        if (q >= 0)
        {
            query = body[(q + 1)..];
            body = body[..q];
        }

        body = body.TrimEnd('/');

        var auth = "";
        var at = body.LastIndexOf('@');
        if (at >= 0)
        {
            auth = Uri.UnescapeDataString(body[..at]);
            body = body[(at + 1)..];
        }

        var (host, port) = SplitHostPort(body);
        if (host.Length == 0 || port is < 1 or > 65535)
            return Unsupported(line, "hysteria2", "地址或端口不完整");

        var values = ParseQuery(query);
        var node = new TunnelNode
        {
            Protocol = TunnelProtocol.Hysteria2,
            Name = name,
            Server = host,
            Port = port,
            RawType = "hysteria2",
            UseTls = true,
            // Hysteria2 的服务端只认 h3;显式写错就等于连不上。
            Alpn = "h3",
        };

        var password = auth.Length > 0 ? auth : QueryOf(values, "auth");
        if (password.Length == 0)
            return Unsupported(line, "hysteria2", "链接里没有认证口令");
        node.WritePassword(password);

        node.Sni = QueryOf(values, "sni");
        if (node.Sni.Length == 0)
            node.Sni = QueryOf(values, "peer");
        node.AllowInsecure = QueryOf(values, "insecure") is "1" or "true";
        node.PinSha256 = CertificatePin.Normalize(QueryOf(values, "pinSHA256"));
        if (node.PinSha256.Length == 0)
            node.PinSha256 = CertificatePin.Normalize(QueryOf(values, "pin-sha256"));

        node.Obfs = QueryOf(values, "obfs");
        var obfsPassword = QueryOf(values, "obfs-password");
        if (obfsPassword.Length > 0)
            node.WriteObfsPassword(obfsPassword);

        return WithNode(node, line, "hysteria2");
    }

    private static SubscriptionEntry ParseSsUri(string line)
    {
        var body = line[5..];
        var fragment = "";
        var hash = body.IndexOf('#');
        if (hash >= 0)
        {
            fragment = Uri.UnescapeDataString(body[(hash + 1)..]);
            body = body[..hash];
        }

        var query = "";
        var q = body.IndexOf('?');
        if (q >= 0)
        {
            query = body[(q + 1)..];
            body = body[..q];
        }

        string userInfo;
        string hostPort;

        if (TryBase64(body, out var decoded) && decoded.Contains('@'))
        {
            // 旧格式:ss://base64(method:password@host:port)
            var at = decoded.LastIndexOf('@');
            userInfo = decoded[..at];
            hostPort = decoded[(at + 1)..];
        }
        else
        {
            var at = body.LastIndexOf('@');
            if (at < 0)
                return Unsupported(line, "ss", "缺少 @ 分隔的认证信息");

            userInfo = TryBase64(body[..at], out var credentials) ? credentials : Uri.UnescapeDataString(body[..at]);
            hostPort = body[(at + 1)..];
        }

        var colon = userInfo.IndexOf(':');
        if (colon < 0)
            return Unsupported(line, "ss", "认证信息不是 method:password");

        var (host, port) = SplitHostPort(hostPort);
        var plugin = QueryOf(query, "plugin");
        var node = NewNode("ss", fragment, host, port);
        node.Method = userInfo[..colon];
        node.WritePassword(userInfo[(colon + 1)..]);

        // 必须先拿到 method 才能判断是不是 2022 系列 —— 两者口令派生完全不同,判错就永远连不上。
        if (node.Method.StartsWith("2022-", StringComparison.Ordinal))
            node.Protocol = TunnelProtocol.Shadowsocks2022;

        if (!string.IsNullOrEmpty(plugin))
        {
            // obfs/v2ray-plugin 需要额外的传输实现,先明确说清。
            return new SubscriptionEntry
            {
                Name = fragment,
                RawType = "ss",
                Endpoint = $"{host}:{port}",
                RawLine = Mask(line),
                Node = node,
                Unsupported = $"SS 插件 {plugin.Split(';')[0]} 暂不支持",
            };
        }

        return WithNode(node, line, "ss");
    }

    private static SubscriptionEntry ParseTrojanUri(string line)
    {
        var uri = new Uri(line.Replace("#", "#", StringComparison.Ordinal));
        var password = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
        var query = ParseQuery(uri.Query);
        var name = uri.Fragment.TrimStart('#');
        name = Uri.UnescapeDataString(name);

        var node = NewNode("trojan", name, uri.Host, uri.Port);
        node.Protocol = TunnelProtocol.Trojan;
        node.WritePassword(password);
        node.UseTls = true;
        ApplyTransport(node, query);

        var security = QueryOf(query, "security");
        if (security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            var problem = ApplyReality(node, QueryOf(query, "pbk"), QueryOf(query, "sid"), QueryOf(query, "fp"));
            if (problem is not null)
                return Unsupported(line, "trojan", problem);
        }

        return WithNode(node, line, "trojan");
    }

    private static SubscriptionEntry ParseVlessUri(string line)
    {
        var uri = new Uri(line);
        var uuid = Uri.UnescapeDataString(uri.UserInfo.Split(':')[0]);
        var query = ParseQuery(uri.Query);
        var name = Uri.UnescapeDataString(uri.Fragment.TrimStart('#'));

        var node = NewNode("vless", name, uri.Host, uri.Port);
        node.Protocol = TunnelProtocol.Vless;
        node.Uuid = uuid;
        node.Method = QueryOf(query, "flow");

        var security = QueryOf(query, "security");
        node.UseTls = !security.Equals("none", StringComparison.OrdinalIgnoreCase) && security.Length > 0;
        ApplyTransport(node, query);

        if (security.Equals("reality", StringComparison.OrdinalIgnoreCase))
        {
            var problem = ApplyReality(node, QueryOf(query, "pbk"), QueryOf(query, "sid"), QueryOf(query, "fp"));
            if (problem is not null)
                return Unsupported(line, "vless", problem);
        }

        return WithNode(node, line, "vless");
    }

    private static SubscriptionEntry ParseVmessUri(string line)
    {
        if (!TryBase64(line[8..], out var json))
            return Unsupported(line, "vmess", "vmess 链接不是有效的 base64");

        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string Get(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? ""
                    : "";

            var portText = root.TryGetProperty("port", out var portElement)
                ? portElement.ValueKind == JsonValueKind.Number ? portElement.GetInt32().ToString() : portElement.GetString() ?? ""
                : "";

            var name = Get("ps");
            var node = NewNode("vmess", name, Get("add"), int.TryParse(portText, out var p) ? p : 0);
            node.Protocol = TunnelProtocol.Vmess;
            node.Uuid = Get("id");
            node.AlterId = int.TryParse(Get("aid"), out var aid) ? aid : 0;
            node.Method = "auto";
            node.UseTls = Get("tls").Equals("tls", StringComparison.OrdinalIgnoreCase);
            node.Sni = Get("sni");
            node.Alpn = Get("alpn");
            node.AllowInsecure = Get("allowInsecure") is "1" or "true";

            var network = Get("net").ToLowerInvariant();
            node.Transport = network switch
            {
                "ws" => TunnelTransport.WebSocket,
                "grpc" => TunnelTransport.Grpc,
                _ => TunnelTransport.Tcp,
            };

            var path = Get("path");
            if (node.Transport == TunnelTransport.WebSocket)
                node.Path = path;
            else if (node.Transport == TunnelTransport.Grpc)
                node.ServiceName = TrimLeadingSlash(path);

            node.HostHeader = Get("host");
            return WithNode(node, line, "vmess");
        }
        catch (JsonException)
        {
            return Unsupported(line, "vmess", "vmess 链接里的 JSON 解析失败");
        }
    }

    // ---- Clash YAML ----

    /// <summary>
    /// 只认 proxies 列表。块状、flow map,以及「短横线单独占一行」三种写法都读,
    /// 嵌套的 ws-opts / grpc-opts 走一层递归。
    ///
    /// 【为什么要认裸 `-`】机场生成器经常输出:
    ///     proxies:
    ///       -
    ///         name: 香港A1
    /// 短横线自己是序列项,整张 map 放在下一层缩进。只认 `- name: x` 的话,这种配置
    /// 会被当成「proxies 里什么都没有」—— 而它恰恰是最常见的一种写法。
    /// </summary>
    internal static List<SubscriptionEntry> TryParseClashYaml(string content)
    {
        var entries = new List<SubscriptionEntry>();
        var lines = content.Replace("\r", "").Split('\n');

        for (var i = 0; i < lines.Length; i++)
        {
            var line = StripComment(lines[i]);
            if (!line.TrimEnd().Equals("proxies:", StringComparison.Ordinal)
                && !line.TrimEnd().StartsWith("proxies:", StringComparison.Ordinal))
                continue;

            var proxiesIndent = IndentOf(line);
            var listIndent = -1;

            for (i++; i < lines.Length; i++)
            {
                var raw = StripComment(lines[i]);
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var indent = IndentOf(raw);
                var text = raw.Trim();
                if (indent <= proxiesIndent && !IsSequenceItem(text))
                    break; // 下一个顶层键

                var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                // RawLine 取这一项的起始行(而不是最后一个字段行),导入预览里才对得上人眼看到的那条。
                var itemLine = text;

                if (IsSequenceItem(text))
                {
                    listIndent = indent;
                    var head = text.Length > 2 ? text[2..].Trim() : "";

                    if (head.Length == 0)
                    {
                        // 「-」自己一行:map 全在下面更深的缩进里,由下面的续行循环读进来。
                    }
                    else if (head.StartsWith('{'))
                    {
                        ParseFlowMap(head, map);
                    }
                    else
                    {
                        ParseKeyValue(head, map);
                    }
                }
                else if (listIndent >= 0 && indent > listIndent)
                {
                    // 续行:属于上一个节点
                    var last = entries.Count > 0 ? entries[^1] : null;
                    if (last is null)
                        break;

                    ParseNested(lines, ref i, indent, map, text);
                    entries[^1] = BuildFromMap(map, last.RawLine);
                    continue;
                }
                else
                {
                    continue;
                }

                // 读完这个节点的续行(直到下一个 "- " 或更浅的缩进)
                var j = i + 1;
                for (; j < lines.Length; j++)
                {
                    var peek = StripComment(lines[j]);
                    if (string.IsNullOrWhiteSpace(peek))
                        continue;
                    var peekIndent = IndentOf(peek);
                    var peekText = peek.Trim();
                    if (peekIndent <= listIndent || IsSequenceItem(peekText))
                        break;

                    i = j;
                    ParseNested(lines, ref i, peekIndent, map, peekText);
                }

                entries.Add(BuildFromMap(map, itemLine));
            }

            break;
        }

        return entries;
    }

    /// <summary>
    /// 这一行是不是 proxies 里的一项。两种写法:`- name: x`(项与首个字段同行),
    /// 或一个孤零零的 `-`(项与字段分行)。
    /// </summary>
    private static bool IsSequenceItem(string text) =>
        text == "-" || text.StartsWith("- ", StringComparison.Ordinal);

    /// <summary>
    /// 读一个块里的 key/value。值为空时它下面缩进更深的行就是子 map,递归展开,
    /// 键名用点拼成路径(ws-opts.path / ws-opts.headers.Host / grpc-opts.grpc-service-name)。
    ///
    /// 【为什么要递归】只摊平一层的话,ws-opts.headers.Host 会被读成
    /// “ws-opts.headers” + 一个空的 Host —— 而 CDN 回源全靠这个 Host 头。
    /// </summary>
    private static void ParseNested(string[] lines, ref int index, int indent,
        Dictionary<string, object?> map, string text, string prefix = "")
    {
        var colon = text.IndexOf(':');
        if (colon <= 0)
            return;

        var key = text[..colon].Trim();
        var value = text[(colon + 1)..].Trim();

        if (value.Length > 0)
        {
            map[prefix + key] = Unquote(value);
            return;
        }

        while (index + 1 < lines.Length)
        {
            var next = StripComment(lines[index + 1]);
            if (string.IsNullOrWhiteSpace(next))
            {
                index++;
                continue;
            }

            var nextIndent = IndentOf(next);
            if (nextIndent <= indent)
                break;

            index++;
            ParseNested(lines, ref index, nextIndent, map, next.Trim(), prefix + key + ".");
        }
    }

    private static void ParseKeyValue(string text, Dictionary<string, object?> map)
    {
        var colon = text.IndexOf(':');
        if (colon <= 0)
            return;
        map[text[..colon].Trim()] = Unquote(text[(colon + 1)..].Trim());
    }

    /// <summary>
    /// 读一行 flow map:`{ name: a, port: 443, ws-opts: { path: /x, headers: { Host: h } } }`。
    /// 值又是一个 flow map 时递归展开,键名用点拼成路径 —— 与块状写法共用
    /// 同一套键名(ws-opts.path / ws-opts.headers.Host),下游 BuildFromMap 不用分辨来源。
    /// </summary>
    private static void ParseFlowMap(string text, Dictionary<string, object?> map, string prefix = "")
    {
        var body = text.Trim();
        if (body.StartsWith('{'))
            body = body[1..];
        if (body.EndsWith('}'))
            body = body[..^1];

        foreach (var part in SplitFlowed(body))
        {
            var colon = part.IndexOf(':');
            if (colon <= 0)
                continue;

            var key = part[..colon].Trim().Trim('"', '\'');
            var value = part[(colon + 1)..].Trim();

            // 嵌套 map 再走一层;列表 [a, b] 没有下游消费者,当普通值留着。
            if (value.StartsWith('{'))
            {
                ParseFlowMap(value, map, prefix + key + ".");
                continue;
            }

            map[prefix + key] = Unquote(value);
        }
    }

    /// <summary>
    /// 按逗号切 flow map 的成员。必须跟踪 {} 与 [] 的深度:
    /// 机场的 Clash 配置常写成 `ws-opts: { path: /djjc/us1, headers: { Host: x } }`,
    /// 只按逗号切会把 ws-opts 切成半截、把 headers 提到顶层,path 与 Host 全丢,
    /// 结果 WS 请求打到默认路径上被 403。
    /// </summary>
    private static IEnumerable<string> SplitFlowed(string body)
    {
        var current = new StringBuilder();
        var quote = '\0';
        var depth = 0;

        foreach (var ch in body)
        {
            if (quote != '\0')
            {
                current.Append(ch);
                if (ch == quote)
                    quote = '\0';
                continue;
            }

            switch (ch)
            {
                case '"' or '\'':
                    quote = ch;
                    current.Append(ch);
                    break;
                case '{' or '[':
                    depth++;
                    current.Append(ch);
                    break;
                case '}' or ']':
                    depth--;
                    current.Append(ch);
                    break;
                case ',' when depth == 0:
                    yield return current.ToString();
                    current.Clear();
                    break;
                default:
                    current.Append(ch);
                    break;
            }
        }

        if (current.Length > 0)
            yield return current.ToString();
    }

    private static SubscriptionEntry BuildFromMap(Dictionary<string, object?> map, string rawLine)
    {
        string Get(params string[] keys)
        {
            foreach (var key in keys)
                if (map.TryGetValue(key, out var value) && value is not null)
                    return value.ToString() ?? "";
            return "";
        }

        var rawType = Get("type");
        var name = Get("name");
        var server = Get("server");
        // Hysteria2 的 port 可能是 "443" / "443-500" / "443,5000-6000"(端口跳跃),
        // 直接 int.TryParse 会得到 0、整条节点被判成地址不完整。
        var port = FirstPort(Get("port"));

        var protocol = TunnelRules.ParseProtocol(rawType);
        if (protocol is null)
        {
            return new SubscriptionEntry
            {
                Name = name,
                RawType = rawType,
                Endpoint = $"{server}:{port}",
                RawLine = rawLine,
                Unsupported = $"暂不支持 {rawType} 协议",
            };
        }

        var node = new TunnelNode
        {
            Protocol = protocol.Value,
            Name = name,
            Server = server,
            Port = port,
            RawType = rawType,
            RawLine = Mask(rawLine),
        };

        switch (protocol.Value)
        {
            case TunnelProtocol.Shadowsocks:
            case TunnelProtocol.Shadowsocks2022:
                node.Method = Get("cipher", "method");
                node.WritePassword(Get("password"));

                // Clash 里 SS2022 也写成 type: ss,靠 cipher 的 2022- 前缀区分。
                // 不升成 SS2022 的话,下面会把它当“不支持的 SS 加密方式”拒掉。
                if (node.Method.StartsWith("2022-", StringComparison.Ordinal))
                    node.Protocol = TunnelProtocol.Shadowsocks2022;
                break;

            case TunnelProtocol.Trojan:
                node.WritePassword(Get("password"));
                node.UseTls = true;
                break;

            case TunnelProtocol.Vless:
                node.Uuid = Get("uuid");
                node.Method = Get("flow");
                node.UseTls = Get("tls").Equals("true", StringComparison.OrdinalIgnoreCase)
                    || !Get("security").Equals("none", StringComparison.OrdinalIgnoreCase) && Get("security").Length > 0;
                break;

            case TunnelProtocol.Vmess:
                node.Uuid = Get("uuid");
                node.AlterId = int.TryParse(Get("alterId", "aid"), out var aid) ? aid : 0;
                node.Method = Get("cipher", "security") is { Length: > 0 } security ? security : "auto";
                node.UseTls = Get("tls").Equals("true", StringComparison.OrdinalIgnoreCase);
                break;

            case TunnelProtocol.Hysteria2:
                node.WritePassword(Get("password", "auth"));
                node.UseTls = true;
                node.Obfs = Get("obfs");
                var obfsPassword = Get("obfs-password");
                if (obfsPassword.Length > 0)
                    node.WriteObfsPassword(obfsPassword);
                node.PinSha256 = CertificatePin.Normalize(Get("pinSHA256", "pin-sha256"));
                if (node.PinSha256.Length == 0)
                {
                    // Clash 的 fingerprint 就是同一个值(叶子证书 DER 的 SHA-256)。
                    // 有些不规范订阅把它当 uTLS 指纹写(chrome/safari…),
                    // 那种值不合法就直接忽略 —— 不能反过来把本来能用的节点判死。
                    var fingerprint = CertificatePin.Normalize(Get("fingerprint"));
                    if (CertificatePin.IsSha256Hex(fingerprint))
                        node.PinSha256 = fingerprint;
                }
                break;
        }

        node.Sni = Get("servername", "sni");
        node.Alpn = Get("alpn");
        // Hysteria2 的服务端只认 h3;订阅里没写时补上,写了就按它来。
        if (node.Alpn.Length == 0 && node.Protocol == TunnelProtocol.Hysteria2)
            node.Alpn = "h3";
        node.AllowInsecure = Get("skip-cert-verify").Equals("true", StringComparison.OrdinalIgnoreCase);

        var network = Get("network").ToLowerInvariant();
        node.Transport = network switch
        {
            "ws" => TunnelTransport.WebSocket,
            "grpc" => TunnelTransport.Grpc,
            _ => TunnelTransport.Tcp,
        };

        node.Path = Get("ws-opts.path", "ws-path");
        node.HostHeader = Get("ws-opts.headers.Host", "ws-opts.headers.host", "ws-headers.Host", "ws-headers.host");
        node.ServiceName = TrimLeadingSlash(Get("grpc-opts.grpc-service-name", "grpc-service-name"));

        // REALITY 三件套:公钥、shortId、指纹。三处订阅写法不同,统一收口。
        if (Get("reality-opts.public-key").Length > 0)
        {
            var problem = ApplyReality(
                node,
                Get("reality-opts.public-key"),
                Get("reality-opts.short-id"),
                Get("client-fingerprint"));

            if (problem is not null)
                return Unsupported(rawLine, rawType, problem);
        }

        return WithNode(node, rawLine, rawType);
    }

    /// <summary>
    /// 把 REALITY 的认证材料填进节点。解析失败返回原因文字(调用方把它当「不可用」展示),
    /// 成功返回 null。
    ///
    /// 【为何在这里就把公钥解开】base64 写错的 pbk 在拨号时只能表现成「对面给了一张
    /// 真证书」—— 与「shortId 填错」根本无法区分。导入时就把解码错误说清楚,
    /// 排查少走一大圈。
    /// </summary>
    private static string? ApplyReality(TunnelNode node, string publicKey, string shortId, string fingerprint)
    {
        try
        {
            node.RealityPublicKey = RealityClientHello.ParsePublicKey(publicKey);
        }
        catch (TunnelException ex)
        {
            return ex.Message;
        }

        node.RealityShortId = shortId.Trim();
        node.ClientFingerprint = fingerprint.Trim();
        node.UseTls = true;             // REALITY 本身就是 TLS
        return null;
    }

    // ---- 代理池 ----

    /// <summary>
    /// 代理池行(socks5:// 或 http://)。这类行不是隧道节点,但落成
    /// <see cref="ProxyRecord"/> 后一样能当连路用,所以不丢。
    ///
    /// 只认带 scheme 的写法:裸的 host:port:user:pass 与 IPv6、与
    /// 隧道链接的残片都长得像,猜错会把用户导到一台错误的机器上。
    /// </summary>
    private static SubscriptionEntry? ParseProxyPoolLine(string line)
    {
        ProxyKind kind;
        string rest;

        if (line.StartsWith("socks5://", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProxyKind.Socks5;
            rest = line[9..];
        }
        else if (line.StartsWith("socks5h://", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProxyKind.Socks5;
            rest = line[10..];
        }
        else if (line.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            kind = ProxyKind.Http;
            rest = line[7..];
        }
        else
        {
            return null;
        }

        var name = "";
        var hash = rest.IndexOf('#');
        if (hash >= 0)
        {
            name = Uri.UnescapeDataString(rest[(hash + 1)..]);
            rest = rest[..hash];
        }

        var q = rest.IndexOf('?');
        if (q >= 0)
            rest = rest[..q];

        rest = rest.TrimEnd('/');
        if (rest.Length == 0)
            return null;

        var user = "";
        var password = "";
        var at = rest.LastIndexOf('@');
        if (at >= 0)
        {
            var userInfo = Uri.UnescapeDataString(rest[..at]);
            rest = rest[(at + 1)..];
            var colon = userInfo.IndexOf(':');
            if (colon < 0)
            {
                user = userInfo;
            }
            else
            {
                user = userInfo[..colon];
                password = userInfo[(colon + 1)..];
            }
        }

        var (host, port) = SplitHostPort(rest);
        if (host.Length == 0 || port <= 0 || port > 65535)
            return null;

        var record = new ProxyRecord
        {
            Name = name.Length > 0 ? name : $"{host}:{port}",
            Kind = kind,
            Host = host,
            Port = port,
            User = user,
        };
        if (password.Length > 0)
            record.WritePassword(password);

        return new SubscriptionEntry
        {
            Name = record.Name,
            RawType = kind == ProxyKind.Socks5 ? "socks5" : "http",
            Endpoint = $"{host}:{port}",
            RawLine = Mask(line),
            Proxy = record,
        };
    }

    // ---- 工具 ----

    private static TunnelNode NewNode(string rawType, string name, string host, int port) => new()
    {
        Protocol = TunnelRules.ParseProtocol(rawType) ?? TunnelProtocol.Vmess,
        Name = name,
        Server = host,
        Port = port,
        RawType = rawType,
    };

    private static void ApplyTransport(TunnelNode node, Dictionary<string, string> query)
    {
        var type = QueryOf(query, "type").ToLowerInvariant();
        node.Transport = type switch
        {
            "ws" => TunnelTransport.WebSocket,
            "grpc" => TunnelTransport.Grpc,
            _ => TunnelTransport.Tcp,
        };

        node.Sni = QueryOf(query, "sni");
        if (node.Sni.Length == 0)
            node.Sni = QueryOf(query, "peer");
        node.Alpn = QueryOf(query, "alpn");
        node.AllowInsecure = QueryOf(query, "allowInsecure") is "1" or "true";
        node.Path = Uri.UnescapeDataString(QueryOf(query, "path"));
        node.HostHeader = QueryOf(query, "host");
        node.ServiceName = TrimLeadingSlash(Uri.UnescapeDataString(QueryOf(query, "serviceName")));
    }

    private static SubscriptionEntry WithNode(TunnelNode node, string rawLine, string rawType)
    {
        if (string.IsNullOrWhiteSpace(node.Name))
            node.Name = $"{node.ProtocolName} {node.Endpoint}";

        node.RawLine = Mask(rawLine);

        return new SubscriptionEntry
        {
            Name = node.Name,
            RawType = rawType,
            Endpoint = node.Endpoint,
            RawLine = node.RawLine,
            Node = node,
            Unsupported = TunnelRules.Unusable(node),
        };
    }

    private static SubscriptionEntry Unsupported(string line, string rawType, string reason) => new()
    {
        Name = "",
        RawType = rawType,
        Endpoint = "",
        RawLine = Mask(line),
        Unsupported = reason,
    };

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            if (eq <= 0)
                continue;
            result[Uri.UnescapeDataString(pair[..eq])] = Uri.UnescapeDataString(pair[(eq + 1)..]);
        }
        return result;
    }

    private static string QueryOf(Dictionary<string, string> query, string key) =>
        query.TryGetValue(key, out var value) ? value : "";

    private static string QueryOf(string query, string key) => ParseQuery(query).TryGetValue(key, out var v) ? v : "";

    private static (string Host, int Port) SplitHostPort(string hostPort)
    {
        var colon = hostPort.LastIndexOf(':');
        if (colon < 0)
            return (hostPort, 0);
        return (hostPort[..colon].Trim('[', ']'), FirstPort(hostPort[(colon + 1)..]));
    }

    /// <summary>
    /// 从 "443" / "443-500" / "443,5000-6000" 里取第一个具体端口。
    /// 端口跳跃要一个 UDP 套接字向多个端口发包,那是节点实现的事;订阅解析只需要一个数。
    /// </summary>
    private static int FirstPort(string text)
    {
        foreach (var part in text.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var piece = part.Trim();
            var dash = piece.IndexOf('-');
            if (dash > 0)
                piece = piece[..dash];

            if (int.TryParse(piece, out var port) && port is >= 1 and <= 65535)
                return port;
        }

        return 0;
    }

    private static int IndentOf(string line)
    {
        var count = 0;
        foreach (var ch in line)
        {
            if (ch == ' ')
                count++;
            else if (ch == '\t')
                count += 2;
            else
                break;
        }
        return count;
    }

    private static string StripComment(string line)
    {
        var quote = '\0';
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (quote != '\0')
            {
                if (ch == quote)
                    quote = '\0';
                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                return line[..i];
        }
        return line;
    }

    private static string Unquote(string value)
    {
        if (value.Length >= 2)
        {
            var first = value[0];
            var last = value[^1];
            if ((first == '"' && last == '"') || (first == '\'' && last == '\''))
                return value[1..^1];
        }
        return value;
    }

    private static string TrimLeadingSlash(string value) => value.TrimStart('/');

    /// <summary>base64 解一次;容忍 URL-safe 与缺失的 =。</summary>
    internal static bool TryBase64(string text, out string decoded)
    {
        decoded = "";
        var cleaned = new string(text.Where(ch => !char.IsWhiteSpace(ch)).ToArray())
            .Replace('-', '+')
            .Replace('_', '/');

        var padding = (4 - cleaned.Length % 4) % 4;
        cleaned = cleaned + new string('=', padding);

        try
        {
            var bytes = Convert.FromBase64String(cleaned);
            decoded = Encoding.UTF8.GetString(bytes);
            return decoded.Length > 0 && decoded.All(ch => ch == '\n' || ch == '\r' || ch == '\t' || !char.IsControl(ch));
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>日志/预览里不出现口令:只保留协议与地址,凭据部分打码。</summary>
    internal static string Mask(string line)
    {
        if (line.Length <= 80)
            return MaskCredentials(line);
        return MaskCredentials(line[..80]) + "…";
    }

    private static string MaskCredentials(string line)
    {
        var schemeAt = line.IndexOf("://", StringComparison.Ordinal);
        if (schemeAt < 0)
            return line;

        var rest = line[(schemeAt + 3)..];
        var at = rest.IndexOf('@');
        if (at < 0)
            return line;

        return line[..(schemeAt + 3)] + "***" + rest[at..];
    }

    internal static List<SubscriptionEntry> ParseJsonProxies(string json)
    {
        var result = new List<SubscriptionEntry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("proxies", out var proxies) || proxies.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var item in proxies.EnumerateArray())
            {
                var map = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in item.EnumerateObject())
                {
                    map[property.Name] = property.Value.ValueKind == JsonValueKind.String
                        ? property.Value.GetString()
                        : property.Value.ValueKind == JsonValueKind.Number
                            ? property.Value.GetRawText()
                            : property.Value.ValueKind == JsonValueKind.True ? "true"
                            : property.Value.ValueKind == JsonValueKind.False ? "false"
                            : null;
                }
                result.Add(BuildFromMap(map, ""));
            }
        }
        catch (JsonException)
        {
            // 不是合法 JSON:交给 YAML/逐行解析。
        }
        return result;
    }
}
