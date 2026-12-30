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
            "lines": { "type": "integer", "description": "最多返回多少行(含上下文行),默认 80,最多 500" },
            "keyword": { "type": "string", "description": "只保留含该词的行(如「转发」「上屏」「VNC」),省略不过滤" },
            "keywords": { "type": "array", "items": { "type": "string" }, "description": "多个关键词,配合 match 控制同时命中或任一命中" },
            "match": { "type": "string", "enum": ["all", "any"], "description": "keywords 的匹配方式:all 全含(默认) / any 含其一" },
            "exclude": { "type": "string", "description": "排除含该词的行(如 expected 之类噪音),被排除的行也不进入上下文" },
            "context_lines": { "type": "integer", "minimum": 0, "maximum": 5, "description": "命中行前后各带几行上下文(如堆栈行),默认 0,最多 5" },
            "since_minutes": { "type": "integer", "minimum": 0, "description": "只看最近多少分钟的日志,默认 0 不限;无时间戳行继承上一条日志时间" },
            "include_archive": { "type": "boolean", "description": "是否连同滚动归档 desktop.log.1 一起查,默认 false" }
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
            "读 TalosDesk 运行日志(desktop.log)尾部若干行,支持多关键词、排除词、前后文行、时间窗口与滚动归档过滤。排查连接/画面/转发异常时先看它。",
            LogSchema),
        new ToolSpec(
            "self_diagnose",
            "输出 TalosDesk 自诊断快照 JSON:UI 心跳延迟与卡顿、断开的会话、端口转发实时状态、各工具调用次数/失败率/耗时、最近异常与日志位置,并给出下一步修复建议。不含任何密码。",
            InfoSchema),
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
                "self_diagnose" => SelfDiagnose(context),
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

    public sealed record LogQuery(
        int Lines,
        string? Keyword,
        IReadOnlyList<string> Keywords,
        bool MatchAll,
        string? Exclude,
        int SinceMinutes,
        int ContextLines);

    private static string ReadLog(JsonElement args)
    {
        var lines = 80;
        if (args.TryGetProperty("lines", out var l) && l.TryGetInt32(out var count))
            lines = Math.Clamp(count, 10, 500);
        var keyword = args.TryGetProperty("keyword", out var k) ? k.GetString()?.Trim() : null;
        var keywords = new List<string>();
        if (args.TryGetProperty("keywords", out var ks) && ks.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in ks.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.GetString()))
                    keywords.Add(item.GetString()!);
            }
        }

        var matchAll = !args.TryGetProperty("match", out var m)
            || !string.Equals(m.GetString(), "any", StringComparison.OrdinalIgnoreCase);
        var exclude = args.TryGetProperty("exclude", out var ex) ? ex.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(exclude))
            exclude = null;

        var contextLines = 0;
        if (args.TryGetProperty("context_lines", out var cl) && cl.TryGetInt32(out var ctx))
            contextLines = Math.Clamp(ctx, 0, 5);
        var sinceMinutes = 0;
        if (args.TryGetProperty("since_minutes", out var sm) && sm.TryGetInt32(out var mins))
            sinceMinutes = Math.Clamp(mins, 0, 10_080);
        var includeArchive = args.TryGetProperty("include_archive", out var ia) && ia.ValueKind == JsonValueKind.True;

        var path = AppLog.FilePath;
        var archive = path + ".1";
        var hasMain = File.Exists(path);
        var hasArchive = includeArchive && File.Exists(archive);
        if (!hasMain && !hasArchive)
            return "(还没有日志文件)";

        IEnumerable<string> source;
        if (hasArchive && hasMain)
            source = AppLog.ReadLines(archive).Concat(AppLog.ReadLines(path));
        else if (hasArchive)
            source = AppLog.ReadLines(archive);
        else
            source = AppLog.ReadLines();

        // 日志正被后台线程追加写:走 AppLog 的读写共享读,不独占文件。
        var query = new LogQuery(lines, keyword, keywords, matchAll, exclude, sinceMinutes, contextLines);
        return FilterLogLines(source, query, DateTime.Now);
    }

    internal static string FilterLogLines(IEnumerable<string> source, LogQuery query, DateTime nowLocal)
    {
        var all = source as IList<string> ?? source.ToList();
        if (all.Count == 0)
            return "(没有匹配的日志行)";

        var keywords = new List<string>();
        if (!string.IsNullOrWhiteSpace(query.Keyword))
            keywords.Add(query.Keyword.Trim());
        if (query.Keywords is not null)
        {
            foreach (var k in query.Keywords)
                if (!string.IsNullOrWhiteSpace(k))
                    keywords.Add(k.Trim());
        }

        DateTime? cutoff = query.SinceMinutes > 0 ? nowLocal.AddMinutes(-query.SinceMinutes) : null;
        var eligible = new bool[all.Count];
        var matched = new bool[all.Count];
        DateTime? lastStamp = null;
        for (var i = 0; i < all.Count; i++)
        {
            var line = all[i];
            if (TryReadTimestamp(line, out var stamp))
                lastStamp = stamp;
            var inWindow = cutoff is null || (lastStamp is { } t && t >= cutoff.Value);
            var notExcluded = string.IsNullOrEmpty(query.Exclude)
                || !line.Contains(query.Exclude, StringComparison.OrdinalIgnoreCase);
            eligible[i] = inWindow && notExcluded;
            if (!eligible[i])
                continue;

            if (keywords.Count == 0)
            {
                matched[i] = true;
            }
            else if (query.MatchAll)
            {
                matched[i] = keywords.All(k => line.Contains(k, StringComparison.OrdinalIgnoreCase));
            }
            else
            {
                matched[i] = keywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase));
            }
        }

        var selected = new bool[all.Count];
        for (var i = 0; i < all.Count; i++)
        {
            if (!matched[i])
                continue;
            var from = Math.Max(0, i - query.ContextLines);
            var to = Math.Min(all.Count - 1, i + query.ContextLines);
            for (var j = from; j <= to; j++)
                if (eligible[j])
                    selected[j] = true;
        }

        var indices = new List<int>();
        for (var i = 0; i < all.Count; i++)
            if (selected[i])
                indices.Add(i);

        var maxLines = Math.Max(1, query.Lines);
        var skip = Math.Max(0, indices.Count - maxLines);
        var picked = indices.Skip(skip).Select(idx => all[idx]).ToList();
        return picked.Count == 0 ? "(没有匹配的日志行)" : string.Join("\r\n", picked);
    }

    private static bool TryReadTimestamp(string line, out DateTime timestamp)
    {
        timestamp = default;
        if (line.Length < 23 || !char.IsDigit(line[0]) || line[4] != '-' || line[10] != ' ')
            return false;
        return DateTime.TryParseExact(
            line.AsSpan(0, 23),
            "yyyy-MM-dd HH:mm:ss.fff",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out timestamp);
    }

    private static string SelfDiagnose(ToolContext context)
    {
        var sessions = context.Sessions();
        var dead = sessions.Where(s => !s.Alive)
            .Select(s => new { id = s.Id, title = s.Title, protocol = s.Protocol })
            .ToList();

        string ui;
        try
        {
            ui = context.UiHealthProvider?.Invoke() ?? "(当前壳未接入 UI 看门狗)";
        }
        catch (Exception ex)
        {
            ui = "读取 UI 状态异常: " + ex.Message;
        }

        var monitor = AgentHealthMonitor.Shared;
        var toolStats = monitor.TopTools(10);
        var exceptions = monitor.RecentExceptions(10);
        var stalls = monitor.UiStalls;

        var logInfo = new
        {
            path = AppLog.FilePath,
            exists = File.Exists(AppLog.FilePath),
            size_bytes = File.Exists(AppLog.FilePath) ? new FileInfo(AppLog.FilePath).Length : 0L,
        };

        var forwards = Hosts.ForwardStore.Instance.Rules.Select(r =>
        {
            var st = Hosts.ForwardRunner.Instance.Status(r.Id);
            return new { id = r.Id, name = r.Name, state = st.State.ToString(), detail = st.Detail, error = st.Error };
        }).ToList();

        var nextSteps = new List<string>();
        if (dead.Count > 0)
            nextSteps.Add($"有 {dead.Count} 个会话已断开(见 dead_sessions):确认远端可达后可用 connect_session 重连,或先 probe_connection 排查网络。");
        if (forwards.Any(f => f.state == "Failed"))
            nextSteps.Add("有端口转发处于 Failed:查看 forwards.error 根因,排除端口占用/凭据问题后用 start_forward 重启隧道。");
        if (toolStats.Any(t => t.Failures > 0))
            nextSteps.Add("部分工具出现失败记录(见 tool_stats.lastError):若是会话或超时问题先修链路,再换 exec_command / run_command 交叉验证。");
        if (stalls.Count > 0)
            nextSteps.Add($"本次运行观察到 {stalls.Count} 次 UI 卡顿(最长 {stalls.MaxMs}ms,lastActivity={stalls.LastActivity}),可用 read_app_log 按「UI 线程卡顿」检索现场。");
        if (nextSteps.Count == 0)
            nextSteps.Add("当前未见明显异常;若远端表现与工具返回不一致,用 exec_command 独立执行脚本交叉验证。");

        var payload = new
        {
            ok = true,
            ui,
            sessions_total = sessions.Count,
            sessions_alive = sessions.Count(s => s.Alive),
            dead_sessions = dead,
            forwards,
            tool_stats = toolStats,
            ui_stalls = stalls,
            recent_exceptions = exceptions,
            log = logInfo,
            next_steps = nextSteps,
        };

        var json = JsonSerializer.Serialize(payload, AgentToolJson.Options);
        // 兜底脱敏:即便异常消息或日志摘要里夹带了会话密码,也不回给模型与聊天存档。
        foreach (var secret in sessions.Select(s => s.Ssh?.Password).Where(p => !string.IsNullOrEmpty(p) && p!.Length >= 3))
            json = json.Replace(secret!, "***", StringComparison.Ordinal);
        return json;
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