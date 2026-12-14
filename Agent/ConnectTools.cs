using System.Text.Json;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的「发起连接」能力:走应用自己的连接管线(与左树双击、shell 里的 ssh/rdp 命令同一条路),
/// 保存过的密码/私钥/代理原样复用,没存过密码就弹应用自己的密码框 —— 凭据不过模型的手。
///
/// 【为什么必须有这个工具】
/// 没有它时模型想连一台新主机只能退回去 run_command 跑系统远程桌面/ssh 这类客户端,
/// 连出来的会话不在应用里,后续 remote_* / read_terminal 全都碰不到它。
/// </summary>
public static class ConnectTools
{
    private const string ConnectSchema = """
        {
          "type": "object",
          "properties": {
            "host": { "type": "string", "description": "主机地址(IP/域名);串口填 COM 口名如 COM3" },
            "protocol": { "type": "string", "description": "rdp / ssh / telnet / vnc / serial;省略时优先用主机清单里存过的协议,再退到 ssh" },
            "port": { "type": "integer", "description": "端口;省略用该协议默认端口(ssh 22 / telnet 23 / rdp 3389 / vnc 5900)" },
            "user": { "type": "string", "description": "用户名;省略用清单里存过的,RDP 没有用户名会弹框问用户" },
            "baud": { "type": "integer", "description": "串口波特率,默认 9600;只对 serial 有意义" }
          },
          "required": ["host"]
        }
        """;

    private const string DisconnectSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "要关闭的会话 id 或标题(list_sessions 可查)" }
          },
          "required": ["session"]
        }
        """;

    private const string FocusSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "要切到前台的会话 id 或标题(list_sessions 可查)" }
          },
          "required": ["session"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "connect_session",
            "用 TalosDesk 内置客户端发起一个新连接(RDP/SSH/Telnet/VNC/串口)。" +
            "用户要求连接某台主机时必须用它,不要在终端里跑系统远程桌面/ssh 等客户端。" +
            "成功后返回会话 id,可作其它工具的 session 参数。",
            ConnectSchema),
        new ToolSpec(
            "disconnect_session",
            "关闭/断开一个开着的会话(RDP/SSH/Telnet/VNC/串口标签)。" +
            "关闭不可撤销;先用 list_sessions 核对要关的是哪个会话,再直接调用,应用会弹审批卡让用户确认。",
            DisconnectSchema),
        new ToolSpec(
            "focus_session",
            "把一个开着的会话切到前台(激活它所属的标签),让用户和后续屏幕操作都落在这一格。",
            FocusSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            if (call.Function.Name == "focus_session")
                return FocusSession(args, context);

            var host = args.TryGetProperty("host", out var h) ? h.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(host))
                return "host 不能空:给一个主机地址,比如 192.0.2.10。";

            var protocol = args.TryGetProperty("protocol", out var p) ? p.GetString() : null;
            var port = args.TryGetProperty("port", out var pv) && pv.TryGetInt32(out var portValue) ? (int?)portValue : null;
            var user = args.TryGetProperty("user", out var u) ? u.GetString() : null;
            var baud = args.TryGetProperty("baud", out var bv) && bv.TryGetInt32(out var baudValue)
                ? (int?)baudValue
                : null;

            var record = BuildRecord(host, protocol, port, user, DeviceStore.Instance.Devices, out var error);
            if (record is null)
                return error!;

            // 串口波特率:清单里存过的优先,参数给了就覆盖。
            if (baud is > 0)
                record.BaudRate = baud.Value;

            var title = string.IsNullOrWhiteSpace(record.Name) ? record.Host : record.Name;

            // 已经连着就直接给 id,不开重复标签。
            var alive = FindAlive(context.Sessions(), title, ProtocolName(record.Protocol));
            if (alive is not null)
                return $"到 {title} 的 {alive.Protocol} 会话已经连着:{alive.Id}。直接用它即可。";

            if (context.Connect is null)
                return "当前窗口没接连接能力,连不了新主机。";

            if (!context.Connect(record))
                return $"连接 {title} 未发起:密码框被取消或参数不足。";

            // 握手在窗格后台跑;等它活过来,把 id 交给模型,后续工具才指得中。
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(500, ct);
                var session = FindAlive(context.Sessions(), title, ProtocolName(record.Protocol));
                if (session is not null)
                    return $"已连上 {title}({session.Protocol}),会话 id={session.Id}。" +
                        "后续 run_command / read_terminal / remote_screenshot 等工具的 session 参数填它。";
            }

            return $"会话标签已开但 20 秒内没连上 {title}:可能在等密码或握手失败。" +
                "用 list_sessions 看状态,终端类用 read_terminal、画面类用 remote_screenshot 看屏幕上的报错。";
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"发起连接失败: {ex.Message}";
        }
    }

    /// <summary>
    /// disconnect_session:关掉一个开着的会话。同步就够 —— 关标签是纯界面操作,
    /// 不像连接那样要等握手。
    /// </summary>
    public static string DisconnectSession(ToolCall call, ToolContext context)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var selector = doc.RootElement.TryGetProperty("session", out var s) ? s.GetString() : null;
            if (string.IsNullOrWhiteSpace(selector))
                return "告诉我要关哪个会话:session 参数填 list_sessions 里的 id 或标题。";

            var session = HostSessions.Resolve(context.Sessions(), selector);
            if (session is null)
                return $"没有叫 {selector} 的会话。先 list_sessions 看当前开着什么。";

            if (context.Disconnect is null)
                return "当前窗口没接断开能力,关不了会话。";

            return context.Disconnect(session)
                ? $"已关闭 {session.Title}({session.Protocol})。该会话 id 不再有效,其余会话用 list_sessions 查看。"
                : $"没关掉 {session.Title}:找不到它所属的标签(可能已关闭或分离到独立窗口)。";
        }
        catch (Exception ex)
        {
            return $"关闭会话失败: {ex.Message}";
        }
    }

    /// <summary>
    /// focus_session:把会话所属标签切到前台。纯界面操作,同步就够。
    /// </summary>
    public static string FocusSession(JsonElement args, ToolContext context)
    {
        var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
        var session = HostSessions.Resolve(context.Sessions(), selector);
        if (session is null)
            return $"没有叫 {selector ?? "(未指定)"} 的会话。先 list_sessions 看当前开着什么。";

        if (context.Focus is null)
            return "当前窗口没接切换能力,切不了前台。";

        return context.Focus(session)
            ? $"已把 {session.Title}({session.Protocol})切到前台。"
            : $"没切到 {session.Title}:找不到它所属的标签(可能已关闭或分离到独立窗口)。";
    }

    /// <summary>
    /// 组装要连的设备:主机清单里存过的优先(clone 一份,带上存好的密码/私钥/代理),
    /// 没存过就按参数现组一台临时设备(不落盘)。协议名认不出回错误让模型自己改。
    /// 纯函数,钉测试。
    /// </summary>
    internal static DeviceRecord? BuildRecord(
        string host, string? protocol, int? port, string? user,
        IReadOnlyList<DeviceRecord> saved, out string? error)
    {
        error = null;
        HostProtocol? proto = ParseProtocol(protocol);
        if (protocol is not null && proto is null)
        {
            error = $"不认识的协议: {protocol}。可用 rdp / ssh / telnet / vnc / serial。";
            return null;
        }

        var record = saved.FirstOrDefault(d =>
            d.Host.Equals(host, StringComparison.OrdinalIgnoreCase)
            && (proto is null || d.Protocol == proto))?.Clone();

        if (record is null)
        {
            record = new DeviceRecord
            {
                Host = host,
                Protocol = proto ?? HostProtocol.Ssh,
                Name = "",
            };
            // 构造器把 Port 预置成 22(ssh 默认),临时设备没存过端口,
            // 直接按实际协议取默认口。
            record.Port = record.DefaultPort;
        }

        if (!string.IsNullOrWhiteSpace(user))
            record.User = user.Trim();
        if (port is > 0)
            record.Port = port.Value;
        if (record.Port <= 0)
            record.Port = record.DefaultPort;

        return record;
    }

    internal static HostProtocol? ParseProtocol(string? name) => name?.Trim().ToLowerInvariant() switch
    {
        "rdp" => HostProtocol.Rdp,
        "ssh" => HostProtocol.Ssh,
        "telnet" => HostProtocol.Telnet,
        "vnc" => HostProtocol.Vnc,
        "serial" => HostProtocol.Serial,
        null or "" => null,
        _ => null,
    };

    /// <summary>会话清单里的协议口径:终端类 local/ssh/telnet/serial,画面类 rdp/vnc。</summary>
    private static string ProtocolName(HostProtocol protocol) => protocol switch
    {
        HostProtocol.Rdp => "rdp",
        HostProtocol.Vnc => "vnc",
        HostProtocol.Telnet => "telnet",
        HostProtocol.Serial => "serial",
        _ => "ssh",
    };

    private static HostSession? FindAlive(IReadOnlyList<HostSession> sessions, string title, string protocol) =>
        sessions.FirstOrDefault(s =>
            s.Alive
            && s.Title.Equals(title, StringComparison.OrdinalIgnoreCase)
            && s.Protocol.Equals(protocol, StringComparison.OrdinalIgnoreCase));
}
