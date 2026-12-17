using System.Text.Json;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的主机清单能力:左树里能看到的那批设备,模型也能看到、能维护。
///
/// 【为什么必须有 list_hosts】
/// 没有它时模型不知道用户存过哪些主机,只能拿用户口述的地址瞎猜协议和账号,
/// 存过的密码/私钥/代理全都复用不上 —— 清单才是连接的入口,不是地址本身。
///
/// 凭据口径:密码只报「存没存」,绝不把明文或密文回给模型;
/// save_host 收密码时走 DPAPI 落盘,与设备编辑框同一条路。
/// </summary>
public static class HostTools
{
    private const string ListSchema = """
        {
          "type": "object",
          "properties": {
            "keyword": { "type": "string", "description": "按名字/地址/备注过滤,省略列全部" },
            "group": { "type": "string", "description": "只看某个分组,省略不限" }
          }
        }
        """;

    private const string GetSchema = """
        {
          "type": "object",
          "properties": {
            "host": { "type": "string", "description": "主机的 id、名字或地址(list_hosts 可查)" }
          },
          "required": ["host"]
        }
        """;

    private const string SaveSchema = """
        {
          "type": "object",
          "properties": {
            "host": { "type": "string", "description": "更新时填已有主机的 id/名字/地址;新建时填主机地址(IP/域名,串口填 COM 口名)" },
            "name": { "type": "string", "description": "显示名/备注名" },
            "protocol": { "type": "string", "description": "rdp / ssh / telnet / vnc / serial;新建省略默认 ssh" },
            "port": { "type": "integer", "description": "端口;省略用协议默认口" },
            "user": { "type": "string", "description": "登录用户名" },
            "group": { "type": "string", "description": "分组名;空串归默认分组" },
            "note": { "type": "string", "description": "备注" },
            "baud": { "type": "integer", "description": "串口波特率,默认 9600" },
            "key_path": { "type": "string", "description": "SSH 私钥文件路径;空串表示不用私钥" },
            "password": { "type": "string", "description": "可选;给了就 DPAPI 加密存进清单,之后连接自动复用。不会回显" }
          },
          "required": ["host"]
        }
        """;

    private const string DeleteSchema = """
        {
          "type": "object",
          "properties": {
            "host": { "type": "string", "description": "要删除的主机 id、名字或地址" }
          },
          "required": ["host"]
        }
        """;

    private const string ListProxiesSchema = """
        {
          "type": "object",
          "properties": {
            "keyword": { "type": "string", "description": "按名称/类型/端点过滤,省略列全部" }
          }
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "list_hosts",
            "列出主机清单里保存的所有设备:id、分组、名字、协议、地址端口、账号、认证方式、是否存了密码、最近连接时间。" +
            "连接主机前先查它,存过的凭据/代理会被 connect_session 自动复用。",
            ListSchema),
        new ToolSpec("get_host", "看一台主机的完整配置(不含密码明文):私钥路径、代理、指纹校验开关、备注等。", GetSchema),
        new ToolSpec(
            "save_host",
            "新建或更新主机清单里的一台设备(与左树「编辑主机」同效)。更新时只改给出的字段。" +
            "删除/改地址这类影响后续连接的操作,先跟用户说明。",
            SaveSchema),
        new ToolSpec("delete_host", "从主机清单删除一台设备(不影响已开着的会话)。不可撤销;直接调用,应用会弹审批卡让用户确认。", DeleteSchema),
        new ToolSpec(
            "list_proxies",
            "列出代理设置里保存的代理与隧道节点:id、类型、名称、端点。从不回显密码。",
            ListProxiesSchema),
    };

    public static Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;
            var devices = DeviceStore.Instance.Devices;

            return Task.FromResult(call.Function.Name switch
            {
                "list_hosts" => List(args, devices),
                "get_host" => Get(args, devices),
                "save_host" => Save(args, devices),
                "delete_host" => Delete(args, devices),
                "list_proxies" => ListProxies(
                    ProxyStore.Instance.Proxies,
                    args.TryGetProperty("keyword", out var pk) ? pk.GetString() : null),
                _ => $"没有这个工具: {call.Function.Name}",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult($"主机清单操作失败: {ex.Message}");
        }
    }

    private static string List(JsonElement args, IReadOnlyList<DeviceRecord> devices)
    {
        var keyword = args.TryGetProperty("keyword", out var k) ? k.GetString()?.Trim() : null;
        var group = args.TryGetProperty("group", out var g) ? g.GetString()?.Trim() : null;

        var picked = devices.Where(d =>
            (string.IsNullOrEmpty(group) || d.Group.Equals(group, StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(keyword)
                || d.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || d.Host.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                || d.Note.Contains(keyword, StringComparison.OrdinalIgnoreCase))).ToList();

        if (picked.Count == 0)
            return devices.Count == 0 ? "(主机清单是空的)" : "(没有匹配的主机)";

        return string.Join("\r\n", picked.Select(Describe));
    }

    private static string Get(JsonElement args, IReadOnlyList<DeviceRecord> devices)
    {
        var selector = args.TryGetProperty("host", out var h) ? h.GetString() : null;
        var record = Resolve(devices, selector, out var error);
        if (record is null)
            return error!;

        var proxy = ProxyStore.Instance.Find(record.ProxyId);
        var lines = new List<string>
        {
            Describe(record),
            $"id: {record.Id}",
            $"私钥: {(string.IsNullOrWhiteSpace(record.KeyPath) ? "(无)" : record.KeyPath)}",
            $"代理: {(proxy is null ? "(直连)" : proxy.Name)}",
            $"指纹校验: {(record.VerifyHostKey ? "开" : "关")}",
            $"记住密码: {(record.RememberPassword ? "是" : "否")}",
        };
        if (record.Protocol == HostProtocol.Serial)
            lines.Add($"波特率: {record.BaudRate}");
        if (!string.IsNullOrWhiteSpace(record.Note))
            lines.Add($"备注: {record.Note}");
        return string.Join("\r\n", lines);
    }

    /// <summary>代理清单摘要:只报 id/类型/名字/端点,密码密文不进结果。纯函数,钉测试。</summary>
    internal static string ListProxies(IReadOnlyList<ProxyRecord> proxies, string? keyword)
    {
        var trimmed = keyword?.Trim();
        var picked = proxies.Where(p =>
            string.IsNullOrEmpty(trimmed)
            || p.DisplayName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || p.KindName.Contains(trimmed, StringComparison.OrdinalIgnoreCase)
            || p.Endpoint.Contains(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();

        if (picked.Count == 0)
            return proxies.Count == 0 ? "(代理清单是空的)" : "(没有匹配的代理)";

        return string.Join("\r\n", picked.Select(p =>
            $"{p.Id} | {p.KindName} | {p.DisplayName} | {p.Endpoint}"));
    }

    private static string Save(JsonElement args, IReadOnlyList<DeviceRecord> devices)
    {
        var selector = args.TryGetProperty("host", out var h) ? h.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(selector))
            return "host 不能空:新建填主机地址,更新填已有主机的 id/名字/地址。";

        // 先按「已有主机」找:找到就是更新,找不到就把 selector 当新地址。
        var existing = Resolve(devices, selector, out _);
        var record = existing?.Clone() ?? new DeviceRecord { Host = selector };
        var oldDefaultPort = record.DefaultPort;

        if (args.TryGetProperty("protocol", out var p))
        {
            var proto = ConnectTools.ParseProtocol(p.GetString());
            if (proto is null)
                return $"不认识的协议: {p.GetString()}。可用 rdp / ssh / telnet / vnc / serial。";
            record.Protocol = proto.Value;
        }

        if (args.TryGetProperty("name", out var n))
            record.Name = n.GetString() ?? "";
        if (args.TryGetProperty("user", out var u))
            record.User = u.GetString()?.Trim() ?? "";
        if (args.TryGetProperty("group", out var g))
        {
            record.Group = g.GetString()?.Trim() ?? "";
            // 助手明确指定的分组算人工决定,识别器以后不许再挪它。
            record.GroupAuto = false;
        }
        if (args.TryGetProperty("note", out var note))
            record.Note = note.GetString() ?? "";
        if (args.TryGetProperty("key_path", out var kp))
            record.KeyPath = kp.GetString()?.Trim() ?? "";
        var explicitPort =
            args.TryGetProperty("port", out var pv) && pv.TryGetInt32(out var port) && port > 0 ? port : (int?)null;
        record.Port = PickPort(record.Port, record.DefaultPort, oldDefaultPort, explicitPort);
        if (args.TryGetProperty("baud", out var bv) && bv.TryGetInt32(out var baud) && baud > 0)
            record.BaudRate = baud;

        // 新建时 host 字段就是地址;更新时允许顺带改地址(协议/端口跟着默认口走的逻辑在下面)。
        if (existing is null)
            record.Host = selector;

        if (args.TryGetProperty("password", out var pw))
        {
            var password = pw.GetString();
            if (!string.IsNullOrEmpty(password))
                DeviceStore.WritePassword(record, password);
        }

        DeviceStore.Instance.Upsert(record);
        return existing is null
            ? $"已新建主机 {record.NameOrHost()}({record.ProtocolName} {record.Host}:{record.Port}),id={record.Id}。"
            : $"已更新主机 {record.NameOrHost()}。" + "连接中的会话不受影响,下次连接用新配置。";
    }

    /// <summary>
    /// 存主机时端口怎么定。构造器预置的 22 对 RDP/VNC 是错的,所以没显式给端口时
    /// 必须重算:新建的主机、以及还停在旧协议默认口上的主机,都跟着新协议走;
    /// 用户自定义过的端口(如 ssh 2222)不能因为改个备注就被抹掉。
    /// </summary>
    internal static int PickPort(int currentPort, int newDefaultPort, int oldDefaultPort, int? explicitPort)
    {
        if (explicitPort is > 0)
            return explicitPort.Value;
        return currentPort <= 0 || currentPort == oldDefaultPort ? newDefaultPort : currentPort;
    }

    private static string Delete(JsonElement args, IReadOnlyList<DeviceRecord> devices)
    {
        var selector = args.TryGetProperty("host", out var h) ? h.GetString() : null;
        var record = Resolve(devices, selector, out var error);
        if (record is null)
            return error!;

        DeviceStore.Instance.Remove(record);
        return $"已从清单删除 {record.NameOrHost()}({record.Host})。已开着的会话不受影响。";
    }

    /// <summary>一行摘要:清单与详情共用,模型扫一眼就够挑目标。</summary>
    internal static string Describe(DeviceRecord d)
    {
        var saved = string.IsNullOrEmpty(d.PasswordCipher) ? "未存密码" : "已存密码";
        var last = d.LastConnectedAt is { } t ? t.ToString("yyyy-MM-dd HH:mm") : "从未";
        var group = string.IsNullOrWhiteSpace(d.Group) ? "默认分组" : d.Group;
        return $"{d.Id} | {group} | {d.NameOrHost()} | {d.ProtocolName} | {d.Target}:{d.Port} | {d.AuthLabel} | {saved} | 最近 {last}";
    }

    /// <summary>
    /// 按 id / 名字 / 地址找一台。地址撞多台(同 IP 不同协议)时不猜,
    /// 回错误让模型用 id 或名字再指一次。纯函数,钉测试。
    /// </summary>
    internal static DeviceRecord? Resolve(IReadOnlyList<DeviceRecord> devices, string? selector, out string? error)
    {
        error = null;
        if (string.IsNullOrWhiteSpace(selector))
        {
            error = "host 不能空:填 list_hosts 里的 id、名字或地址。";
            return null;
        }

        var trimmed = selector.Trim();
        var byId = devices.FirstOrDefault(d => d.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
        if (byId is not null)
            return byId;

        var byName = devices.Where(d => d.Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byName.Count == 1)
            return byName[0];
        if (byName.Count > 1)
        {
            error = $"名字「{trimmed}」撞了 {byName.Count} 台,请用 id 指定: {string.Join(", ", byName.Select(d => d.Id))}";
            return null;
        }

        var byHost = devices.Where(d => d.Host.Equals(trimmed, StringComparison.OrdinalIgnoreCase)).ToList();
        if (byHost.Count == 1)
            return byHost[0];
        if (byHost.Count > 1)
        {
            error = $"地址 {trimmed} 存了 {byHost.Count} 台(不同协议/账号),请用 id 或名字指定: "
                + string.Join(", ", byHost.Select(d => $"{d.Id}({d.ProtocolName})"));
            return null;
        }

        error = $"清单里没有叫 {trimmed} 的主机。先 list_hosts 看存过什么。";
        return null;
    }

    private static string NameOrHost(this DeviceRecord d) =>
        string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name;
}