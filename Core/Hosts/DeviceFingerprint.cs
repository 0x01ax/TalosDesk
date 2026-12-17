using System.Text.RegularExpressions;

namespace TalosDesk.Hosts;

/// <summary>
/// 设备类型。连上之后自己认出来的,不是用户填的。
///
/// 【为什么只分三类】
/// 靠 banner / exec 能站得住脚的只有这一层:「服务器 / Windows 主机 / 网络设备」。
/// 再往下问「是 S5720 还是 S5735」得靠型号串,而很多设备横幅只印厂商不印型号 ——
/// 猜错比不猜更糟(把路由器归成交换机,用户还得反过来纠正机器)。
/// 所以更细的线索只写进 <see cref="DeviceRecord.KindHint"/> 给人看,不当分类依据。
/// </summary>
public enum DeviceKind
{
    Unknown,
    Server,
    Windows,
    Network,
}

/// <summary>一次识别的结论。Hint 是可展示的线索(型号/发行版),可以不精确。</summary>
public readonly record struct DeviceGuess(DeviceKind Kind, string Hint)
{
    public static readonly DeviceGuess None = new(DeviceKind.Unknown, "");

    public bool IsEmpty => Kind == DeviceKind.Unknown && Hint.Length == 0;
}

/// <summary>
/// 设备识别:从 SSH 版本串、登录横幅、一条 exec 的输出里认出这台机器是什么。
///
/// 【为什么不主动往会话里敲命令】
/// 连上一台交换机先自己敲 `display version`,会话历史里就多出一段不是用户敲的输出,
/// 用户会以为是自己敲的。所以只认**已经出现在屏幕上**的字;
/// 只有 SSH 有 exec 通道(另开一条,不占终端、不留回显),才额外问一条。
///
/// 【认不出来怎么办】
/// 什么都不做。宁可这台一直挂在「默认分组」,也不能瞎归 ——
/// 一旦归错,用户要先去纠正机器,再才轮到自己干活。
/// </summary>
public static class DeviceFingerprint
{
    /// <summary>
    /// 一条 exec 问完:发行版 + 内核。
    /// 网络设备不接受 exec,那条路会抛 <c>SshException</c>,调用方静默丢弃。
    /// </summary>
    public const string ProbeCommand =
        "echo @OS; cat /etc/os-release 2>/dev/null; echo @KERNEL; uname -sr 2>/dev/null; echo @END";

    /// <summary>识别结论该归到哪个分组。认不出来的返回空串 —— 空串表示「不动它」。</summary>
    public static string GroupName(DeviceKind kind) => kind switch
    {
        DeviceKind.Server => "服务器",
        DeviceKind.Windows => "Windows 主机",
        DeviceKind.Network => "网络设备",
        _ => "",
    };

    /// <summary>界面上显示的类型名。</summary>
    public static string KindLabel(DeviceKind kind) => kind switch
    {
        DeviceKind.Server => Loc.T("服务器"),
        DeviceKind.Windows => Loc.T("Windows 主机"),
        DeviceKind.Network => Loc.T("网络设备"),
        _ => "",
    };

    // ---- 规则表 ----
    //
    // 顺序就是优先级:先网络设备,再 Windows,最后 Linux/Unix。
    // 网络设备的横幅里常带 "Linux" 字样(IOS-XE 底下是 Linux 内核),
    // 判晚了会被后面的规则抢走。
    private sealed record Rule(string Marker, DeviceKind Kind, string Name, string? Detail = null);

    private static readonly Rule[] Rules =
    {
        // ---- 网络设备 ----
        new("Cisco IOS XE", DeviceKind.Network, "Cisco IOS-XE", @"Version\s+([\w.]+)"),
        new("Cisco IOS Software", DeviceKind.Network, "Cisco IOS", @"Cisco IOS.*?,\s*([A-Za-z0-9\-]+)\s+Software"),
        new("Cisco Nexus Operating System", DeviceKind.Network, "Cisco NX-OS", @"system:\s*version\s*(\S+)"),
        new("NX-OS", DeviceKind.Network, "Cisco NX-OS", @"NXOS:\s*version\s*(\S+)"),
        // SSH 版本串:SSH-2.0-Cisco-1.25
        new("Cisco-1.", DeviceKind.Network, "Cisco IOS"),
        new("ROSSSH", DeviceKind.Network, "Cisco IOS"),
        new("Versatile Routing Platform", DeviceKind.Network, "Huawei VRP", @"\(([A-Z]+\d[A-Za-z0-9\-]*)\s+V\d{3}"),
        new("VRP (R) software", DeviceKind.Network, "Huawei VRP", @"\(([A-Z]+\d[A-Za-z0-9\-]*)\s+V\d{3}"),
        new("Comware", DeviceKind.Network, "H3C Comware", @"H3C\s+([A-Z]+\d[A-Za-z0-9\-]*)"),
        new("Ruijie", DeviceKind.Network, "Ruijie RGOS"),
        new("RGOS", DeviceKind.Network, "Ruijie RGOS"),
        new("JUNOS", DeviceKind.Network, "Junos", @"JUNOS\s+([\d.]+[A-Za-z0-9.]*)"),
        new("Junos", DeviceKind.Network, "Junos", @"Junos:\s*([\d.]+[A-Za-z0-9.]*)"),
        new("RouterOS", DeviceKind.Network, "RouterOS", @"RouterOS\s+([\d.]+)"),
        new("MikroTik", DeviceKind.Network, "RouterOS"),
        new("FortiGate", DeviceKind.Network, "FortiGate", @"FortiGate-(\w+)"),
        new("FortiOS", DeviceKind.Network, "FortiGate"),
        new("ArubaOS", DeviceKind.Network, "ArubaOS"),
        new("OpenWrt", DeviceKind.Network, "OpenWrt", @"OpenWrt\s+([\d.]+)"),
        new("VyOS", DeviceKind.Network, "VyOS"),
        new("ZXR10", DeviceKind.Network, "中兴 ZXR10"),

        // ---- Windows ----
        new("Windows Server", DeviceKind.Windows, "Windows Server", @"Windows Server\s+(\d{4}(?:\s+R2)?)"),
        new("Windows PowerShell", DeviceKind.Windows, "Windows"),
        new("Microsoft Windows", DeviceKind.Windows, "Windows", @"\[?Version\s+([\d.]+)"),
        new("OpenSSH_for_Windows", DeviceKind.Windows, "Windows"),
        // sshd 的默认壳是 cmd 时,登录后第一行就是 "Microsoft Windows [...]";
        // 换成 PowerShell 的机器没有那一行,只剩提示符。
        new(@"PS C:\", DeviceKind.Windows, "Windows"),

        // ---- Linux / Unix ----
        new("Ubuntu", DeviceKind.Server, "Ubuntu", @"Ubuntu\s+(\d+\.\d+(?:\.\d+)?(?:\s*LTS)?)"),
        new("Debian GNU/Linux", DeviceKind.Server, "Debian", @"Debian GNU/Linux\s+(\d+)"),
        new("Debian", DeviceKind.Server, "Debian"),
        new("CentOS Stream", DeviceKind.Server, "CentOS Stream", @"release\s+(\d+)"),
        new("CentOS", DeviceKind.Server, "CentOS", @"release\s+([\d.]+)"),
        new("Red Hat Enterprise Linux", DeviceKind.Server, "RHEL", @"release\s+([\d.]+)"),
        new("Rocky Linux", DeviceKind.Server, "Rocky", @"release\s+([\d.]+)"),
        new("AlmaLinux", DeviceKind.Server, "AlmaLinux", @"release\s+([\d.]+)"),
        new("Oracle Linux", DeviceKind.Server, "Oracle Linux", @"release\s+([\d.]+)"),
        new("Amazon Linux", DeviceKind.Server, "Amazon Linux", @"Amazon Linux\s+(\S+)"),
        new("openSUSE", DeviceKind.Server, "openSUSE", @"(?:Leap|Tumbleweed)\s*([\d.]*)"),
        new("Fedora", DeviceKind.Server, "Fedora", @"release\s+(\d+)"),
        new("Alpine Linux", DeviceKind.Server, "Alpine"),
        new("Arch Linux", DeviceKind.Server, "Arch"),
        new("FreeBSD", DeviceKind.Server, "FreeBSD", @"FreeBSD\s+([\d.]+)"),
        new("openEuler", DeviceKind.Server, "openEuler"),
        new("Anolis", DeviceKind.Server, "Anolis"),
        new("Kylin", DeviceKind.Server, "麒麟"),
        new("Deepin", DeviceKind.Server, "Deepin"),
    };

    /// <summary>
    /// 从任意一段会话文本里认:登录横幅、命令回显、exec 输出都走这一条。
    /// 认不出返回 <see cref="DeviceGuess.None"/>。
    /// </summary>
    public static DeviceGuess FromText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return DeviceGuess.None;

        foreach (var rule in Rules)
        {
            if (!text.Contains(rule.Marker, StringComparison.OrdinalIgnoreCase))
                continue;

            var hint = rule.Name;
            var detail = MatchDetail(text, rule.Detail);
            if (detail.Length > 0)
                hint += " " + detail;

            return new DeviceGuess(rule.Kind, Clip(hint));
        }

        return DeviceGuess.None;
    }

    /// <summary>
    /// SSH 服务端版本串。比会话横幅更早拿到,而且交换机/路由器的版本串
    /// 常常直接写着厂商(SSH-2.0-Cisco-1.25)。
    /// </summary>
    public static DeviceGuess FromServerVersion(string? version) => FromText(version);

    /// <summary>
    /// 解析 <see cref="ProbeCommand"/> 的输出:/etc/os-release 优先,内核兜底。
    /// 两者都没有(网络设备、Windows 的 cmd)返回 None。
    /// </summary>
    public static DeviceGuess FromProbe(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
            return DeviceGuess.None;

        var pretty = "";
        var kernel = "";
        var section = "";

        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line.StartsWith('@'))
            {
                section = line;
                continue;
            }

            switch (section)
            {
                case "@OS" when pretty.Length == 0:
                    var value = OsReleaseValue(line, "PRETTY_NAME");
                    if (value.Length > 0)
                        pretty = value;
                    break;

                case "@KERNEL" when kernel.Length == 0:
                    kernel = line;
                    break;
            }
        }

        if (pretty.Length > 0)
        {
            var guess = FromText(pretty);
            // 规则表没收录的发行版(小众发行版、魔改镜像)照样是 Linux 服务器,
            // 把原文当线索留着,别让「没收录」变成「不知道」。
            return guess.IsEmpty
                ? new DeviceGuess(DeviceKind.Server, Clip(pretty))
                : guess;
        }

        if (kernel.Length > 0)
        {
            var guess = FromText(kernel);
            if (!guess.IsEmpty)
                return guess;

            if (kernel.StartsWith("Linux", StringComparison.OrdinalIgnoreCase))
                return new DeviceGuess(DeviceKind.Server, Clip(kernel));
        }

        return DeviceGuess.None;
    }

    /// <summary>
    /// 把结论写进这条设备记录。返回是否真的改动了东西 —— 没变就不必存盘、不必重画树。
    ///
    /// 【分组的归属权】
    /// 用户手动拖过的组(<see cref="DeviceRecord.GroupAuto"/> 为 false 且已有分组)
    /// 一概不碰。机器只整理「还没人认领」的那部分:空分组、或上一轮自己归的组。
    /// 这条规则是「对用户无感」的底线 —— 智能整理不能把用户的文件夹搞乱。
    /// </summary>
    public static bool Apply(DeviceRecord device, DeviceGuess guess)
    {
        if (guess.IsEmpty)
            return false;

        // 已经有更完整的线索(比如上一轮 exec 认出了 "Ubuntu 24.04.1 LTS",
        // 这一轮横幅只有 "Ubuntu"),不要拿短的换长的。
        if (device.Kind == guess.Kind && device.KindHint.Length >= guess.Hint.Length)
            return false;

        var changed = false;

        if (device.Kind != guess.Kind)
        {
            device.Kind = guess.Kind;
            changed = true;
        }

        if (!string.Equals(device.KindHint, guess.Hint, StringComparison.Ordinal))
        {
            device.KindHint = guess.Hint;
            changed = true;
        }

        if (changed)
            device.KindDetectedAt = DateTime.Now;

        var group = GroupName(guess.Kind);
        if (group.Length > 0
            && !string.Equals(device.Group, group, StringComparison.CurrentCultureIgnoreCase)
            && (device.GroupAuto || string.IsNullOrWhiteSpace(device.Group)))
        {
            device.Group = group;
            device.GroupAuto = true;
            changed = true;
        }

        return changed;
    }

    /// <summary>
    /// 清掉识别结论。换地址/换协议时调用 —— 那条结论属于旧机器,
    /// 留着会把新机器错归到旧机器的分组里。分组本身不动(那是用户的界面上看得见的东西)。
    /// </summary>
    public static void Reset(DeviceRecord device)
    {
        device.Kind = DeviceKind.Unknown;
        device.KindHint = "";
        device.KindDetectedAt = null;
    }

    /// <summary>os-release 里取一个 KEY="value"。</summary>
    private static string OsReleaseValue(string line, string key)
    {
        var prefix = key + "=";
        if (!line.StartsWith(prefix, StringComparison.Ordinal))
            return "";

        return line[prefix.Length..].Trim().Trim('"').Trim();
    }

    private static string MatchDetail(string text, string? pattern)
    {
        if (string.IsNullOrEmpty(pattern))
            return "";

        var match = Regex.Match(text, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success || match.Groups.Count < 2)
            return "";

        return match.Groups[1].Value.Trim();
    }

    /// <summary>线索留一行、几十字就好:浮层里那栏放不下长句子。</summary>
    private static string Clip(string text)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        single = Regex.Replace(single, @"\s{2,}", " ");
        return single.Length <= 40 ? single : single[..40] + "…";
    }
}
