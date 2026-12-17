using System.IO;
using System.Text.Json;
using TalosDesk.Net;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的自检能力:读应用日志尾部、报应用自身状态。
///
/// 排查「连不上 / 画面不动 / 转发失败」时,日志是唯一现场 ——
/// 没有这个工具模型只能让用户自己去翻文件再贴回来,一轮变三轮。
/// 只读,任何审批档都放行;日志里若有凭据痕迹也是密文/掩码,不回明文。
/// </summary>
public static class DiagTools
{
    private const string LogSchema = """
        {
          "type": "object",
          "properties": {
            "lines": { "type": "integer", "description": "读日志最后多少行,默认 80,最多 500" },
            "keyword": { "type": "string", "description": "只保留含该词的行(如「转发」「上屏」「VNC」),省略不过滤" }
          }
        }
        """;

    private const string InfoSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    private const string ProbeSchema = """
        {
          "type": "object",
          "properties": {
            "host": { "type": "string", "description": "要诊断的主机地址(IP/域名),不要带协议、用户名或路径" },
            "protocol": { "type": "string", "enum": ["dns", "tcp", "udp", "tracepath"], "description": "dns 只解析; tcp 测端口连通性; udp 发送探测报文并等待回复; tracepath 逐跳路径与路径 MTU; 默认 tcp" },
            "port": { "type": "integer", "description": "TCP/UDP 端口,默认 22; protocol 为 dns 或 tracepath 时忽略", "minimum": 1, "maximum": 65535 },
            "timeout_ms": { "type": "integer", "description": "TCP/UDP 总超时或 tracepath 每跳超时,默认 3000,限制在 500-10000", "minimum": 500, "maximum": 10000 },
            "max_hops": { "type": "integer", "description": "tracepath 最大跳数,默认 20,限制在 1-30", "minimum": 1, "maximum": 30 },
            "proxy_id": { "type": "string", "description": "经代理探测:填代理设置的 Id 或名字。省略则直连。UDP 只支持 SOCKS5;dns 与 tracepath 不支持代理" }
          },
          "required": ["host"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "read_app_log",
            "读 TalosDesk 运行日志(desktop.log)尾部若干行,可按关键词过滤。排查连接/画面/转发异常时先看它。",
            LogSchema),
        new ToolSpec(
            "app_info",
            "报应用自身状态:版本、安装路径、主机/会话/转发数量、当前模型与审批档、视觉是否可用。不含任何密钥。",
            InfoSchema),
        new ToolSpec(
            "probe_connection",
            "诊断主机的 DNS 解析、TCP 端口可达性、UDP 响应,或到目标的逐跳路径(tracepath,含路径 MTU)," +
            "返回解析地址、探测结果、耗时与失败原因。UDP 无回复表示不确定,不能证明端口关闭。" +
            "可填 proxy_id 让 TCP/UDP 经代理去拨,用来分清目标不通与本机到目标的路不通。" +
            "不建立协议会话,失败不阻止继续 connect_session。",
            ProbeSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            return call.Function.Name switch
            {
                "read_app_log" => ReadLog(args),
                "app_info" => Info(context),
                "probe_connection" => await ProbeConnection(args, ct).ConfigureAwait(false),
                _ => $"没有这个工具: {call.Function.Name}",
            };
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"自检操作失败: {ex.Message}";
        }
    }

    private static async Task<string> ProbeConnection(JsonElement args, CancellationToken ct)
    {
        var host = args.TryGetProperty("host", out var h) ? h.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(host))
            return "host 不能空:给一个 IP 或域名,比如 192.0.2.10。";

        var protocol = "tcp";
        if (args.TryGetProperty("protocol", out var protocolElement))
        {
            protocol = protocolElement.GetString()?.Trim().ToLowerInvariant() ?? "";
            if (protocol is not ("dns" or "tcp" or "udp" or "tracepath"))
                return "protocol 只能是 dns、tcp、udp 或 tracepath。";
        }

        var port = 22;
        if (protocol is "tcp" or "udp" && args.TryGetProperty("port", out var p))
        {
            if (!p.TryGetInt32(out port))
                return "port 要是 1-65535 之间的整数。";
        }
        if (protocol is "tcp" or "udp" && port is (< 1 or > 65535))
            return "port 要是 1-65535 之间的整数。";

        var timeoutMs = NetworkProbe.DefaultTimeoutMs;
        if (args.TryGetProperty("timeout_ms", out var t))
        {
            if (!t.TryGetInt32(out timeoutMs))
                return "timeout_ms 要是毫秒数。";
        }

        var maxHops = TracepathProbe.DefaultMaxHops;
        if (args.TryGetProperty("max_hops", out var mh))
        {
            if (!mh.TryGetInt32(out maxHops))
                return "max_hops 要是整数。";
        }

        var proxy = ResolveProxy(args, out var proxyError);
        if (proxyError is not null)
            return proxyError;

        if (proxy is not null)
        {
            // 协议本身定死的边界:ICMP 穿不过 TCP 隧道,HTTP CONNECT 与跳板机也只转 TCP。
            if (protocol is "dns" or "tracepath")
            {
                return $"{protocol} 不走代理:它{protocol switch
                {
                    "dns" => "用的是本机 DNS 解析",
                    _ => "靠 ICMP,穿不过 TCP 隧道",
                }}。要去掉 proxy_id 再试,或改用 tcp(UDP 仅 SOCKS5)。";
            }

            if (protocol == "udp" && proxy.Kind != Hosts.ProxyKind.Socks5)
                return "UDP 只能经 SOCKS5 代理:HTTP CONNECT 与跳板机只转 TCP。";
        }

        if (protocol == "dns")
        {
            var dns = await NetworkProbe.ResolveAsync(host, timeoutMs, ct).ConfigureAwait(false);
            return dns.Describe();
        }

        if (protocol == "tracepath")
        {
            var trace = await TracepathProbe
                .RunAsync(host, maxHops, timeoutMs, probePathMtu: true, ct: ct)
                .ConfigureAwait(false);
            return trace.Describe();
        }

        if (protocol == "udp")
        {
            var udp = proxy is null
                ? await UdpProbe.RunAsync(host, port, timeoutMs, ct: ct).ConfigureAwait(false)
                : await ProxyProbe.RunUdpAsync(host, port, timeoutMs, null, proxy, ct).ConfigureAwait(false);
            return udp.Describe();
        }

        var result = proxy is null
            ? await NetworkProbe.RunAsync(host, port, timeoutMs, ct).ConfigureAwait(false)
            : await ProxyProbe.RunTcpAsync(host, port, timeoutMs, proxy, ct).ConfigureAwait(false);
        return result.Describe();
    }

    /// <summary>按 Id 或名字找到代理设置;没填就是直连。找不到时把现有清单报出来,省一轮来回。</summary>
    private static Hosts.ProxyRecord? ResolveProxy(JsonElement args, out string? error)
    {
        error = null;
        if (!args.TryGetProperty("proxy_id", out var element))
            return null;

        var key = element.GetString()?.Trim();
        if (string.IsNullOrEmpty(key))
            return null;

        var proxies = Hosts.ProxyStore.Instance.Proxies;
        var proxy = proxies.FirstOrDefault(x => x.Id == key)
                    ?? proxies.FirstOrDefault(x =>
                        string.Equals(x.Name, key, StringComparison.CurrentCultureIgnoreCase));
        if (proxy is not null)
            return proxy;

        error = proxies.Count == 0
            ? $"找不到代理设置 {key}:代理清单是空的,先让用户在代理页建一条。"
            : $"找不到代理设置 {key}。现有:{string.Join("、", proxies.Select(x => $"{x.DisplayName}({x.Id})"))}。";
        return null;
    }

    private static string ReadLog(JsonElement args)
    {
        var lines = 80;
        if (args.TryGetProperty("lines", out var l) && l.TryGetInt32(out var count))
            lines = Math.Clamp(count, 10, 500);
        var keyword = args.TryGetProperty("keyword", out var k) ? k.GetString()?.Trim() : null;

        var path = AppLog.FilePath;
        if (!File.Exists(path))
            return "(还没有日志文件)";

        // 日志正被后台线程追加写:走 AppLog 的读写共享读,从尾部取,别独占也别全量读大文件。
        var tail = new List<string>();
        foreach (var line in AppLog.ReadLines())
        {
            if (string.IsNullOrEmpty(keyword)
                || line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                tail.Add(line);
            if (tail.Count > lines)
                tail.RemoveAt(0);
        }

        return tail.Count == 0 ? "(没有匹配的日志行)" : string.Join("\r\n", tail);
    }

    private static string Info(ToolContext context)
    {
        var version = System.Diagnostics.FileVersionInfo
            .GetVersionInfo(Environment.ProcessPath ?? "").ProductVersion ?? "(未知)";
        var sessions = context.Sessions();
        var running = Hosts.ForwardStore.Instance.Rules
            .Count(r => Hosts.ForwardRunner.Instance.Status(r.Id).State == Hosts.ForwardState.Running);
        var ep = context.Settings.ActiveEndpoint();

        return string.Join("\r\n", new[]
        {
            $"版本: {version}",
            $"日志: {AppLog.FilePath}",
            $"主机清单: {Hosts.DeviceStore.Instance.Devices.Count} 台",
            $"开着会话: {sessions.Count} 个(连着 {sessions.Count(s => s.Alive)} 个)",
            $"转发规则: {Hosts.ForwardStore.Instance.Rules.Count} 条(运行中 {running} 条)",
            $"当前模型: {ep.Model}",
            $"审批档: {context.Settings.ApprovalMode}",
            $"视觉可用: {(context.Settings.IsVisionAvailable ? "是" : "否(画面工具未注册)")}",
        });
    }
}