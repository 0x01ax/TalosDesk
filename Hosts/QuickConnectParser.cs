namespace TalosDesk.Hosts;

/// <summary>
/// 一行地址的解析:把「root@host:port」翻成一台临时设备(不落盘)。
/// shell 内置的 ssh/rdp/vnc 命令走这里 —— 它们是唯一还在用「地址串」连未保存主机的入口。
///
/// 支持的写法(调用方给的协议当缺省):
///   · 192.168.1.10            → 缺省协议 + 缺省端口
///   · host:2222               → 带端口
///   · root@host:2222          → 带用户名
///   · ssh://root@host:2222    → 协议前缀覆盖下拉框(telnet:// rdp:// vnc:// 同理)
///   · COM3                    → 串口(不管下拉框选的是什么)
///   · [::1]:22                → IPv6 字面量要带方括号才能标端口
///
/// 纯逻辑,不碰 UI 也不碰存储 —— 单元测试直接喂字符串。
/// </summary>
public static class QuickConnectParser
{
    /// <summary>解析失败返回 null,error 说明原因(给输入框 ToolTip 用)。</summary>
    public static DeviceRecord? Parse(string? input, HostProtocol fallback, out string error)
    {
        error = "";
        var text = input?.Trim() ?? "";
        if (text.Length == 0)
        {
            error = "先敲一个地址,比如 root@192.168.1.10:22";
            return null;
        }

        // 协议前缀优先于调用方给的缺省 —— 用户显式写了 ssh:// 就是想用 SSH。
        var protocol = fallback;
        foreach (var (prefix, proto) in new[]
                 {
                     ("ssh://", HostProtocol.Ssh),
                     ("telnet://", HostProtocol.Telnet),
                     ("rdp://", HostProtocol.Rdp),
                     ("vnc://", HostProtocol.Vnc),
                 })
        {
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                protocol = proto;
                text = text[prefix.Length..].Trim();
                break;
            }
        }

        // COM 口一眼可辨,直接按串口走 —— 串口没有端口和用户名。
        if (protocol == HostProtocol.Serial || IsSerialPort(text))
        {
            if (text.Length == 0)
            {
                error = "串口名不能为空,比如 COM3";
                return null;
            }

            return new DeviceRecord { Protocol = HostProtocol.Serial, Host = text, Port = 0 };
        }

        // 用户名:最后一个 @ 之前。@ 开头(用户名为空)不算合法写法。
        var user = "";
        var at = text.LastIndexOf('@');
        if (at >= 0)
        {
            if (at == 0)
            {
                error = "@ 前面要有用户名,比如 root@主机地址";
                return null;
            }

            user = text[..at];
            text = text[(at + 1)..];
        }

        string host;
        var portText = "";
        if (text.StartsWith('['))
        {
            // IPv6 字面量:[::1] 或 [::1]:22。
            var close = text.IndexOf(']');
            if (close < 0)
            {
                error = "IPv6 地址的方括号没闭合";
                return null;
            }

            host = text[1..close];
            var rest = text[(close + 1)..];
            if (rest.StartsWith(':'))
                portText = rest[1..];
            else if (rest.Length > 0)
            {
                error = "IPv6 方括号后面只能跟 :端口";
                return null;
            }
        }
        else
        {
            var colons = text.Count(c => c == ':');
            if (colons == 1)
            {
                var split = text.Split(':', 2);
                host = split[0];
                portText = split[1];
            }
            else
            {
                // 多个冒号是裸 IPv6,没法再标端口;没有冒号就是裸主机名。
                host = text;
            }
        }

        host = host.Trim();
        if (host.Length == 0)
        {
            error = "主机地址不能为空";
            return null;
        }

        var record = new DeviceRecord
        {
            Protocol = protocol,
            Host = host,
            User = user,
            Port = 0,
        };

        if (portText.Length == 0)
        {
            record.Port = record.DefaultPort;
            return record;
        }

        if (!int.TryParse(portText.Trim(), out var port) || port is <= 0 or > 65535)
        {
            error = "端口需要是 1-65535 之间的数字";
            return null;
        }

        record.Port = port;
        return record;
    }

    /// <summary>便捷重载:不关心失败原因时用。</summary>
    public static DeviceRecord? Parse(string? input, HostProtocol fallback) =>
        Parse(input, fallback, out _);

    /// <summary>
    /// 解析成功之后、发起连接之前的校验:目前只有一条 ——
    /// RDP 没有只给密码就能进的情况,裸 IP 不带用户名连过去必然卡在登录。
    /// 在输入框阶段就拦下来,比让用户对着远端登录界面发呆强。
    /// 通过返回 null,不通过返回原因(给输入框 ToolTip 用)。
    /// </summary>
    public static string? ConnectError(DeviceRecord record) =>
        record.Protocol == HostProtocol.Rdp && record.User.Length == 0
            ? "RDP 需要用户名,比如 administrator@192.168.1.10"
            : null;

    private static bool IsSerialPort(string text) =>
        text.Length >= 4
        && text[..3].Equals("COM", StringComparison.OrdinalIgnoreCase)
        && text[3..].All(char.IsAsciiDigit);
}