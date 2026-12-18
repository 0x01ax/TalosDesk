namespace TalosDesk.Sys;

/// <summary>一条路由(IPv4,或 Ipv6=true 的 IPv6)。直连路由的网关列是「在链路上」。</summary>
public sealed record RouteRow(
    string Destination,
    string Mask,
    string Gateway,
    string InterfaceIp,
    int Metric,
    bool Persistent,
    bool Ipv6 = false)
{
    /// <summary>系统按网卡地址自动生成的直连路由:删了会马上加回来,页面上不给删。</summary>
    public bool OnLink => Gateway is "在链路上" or "On-link";
}

/// <summary>一块可按 netsh 管理的网卡(含已禁用、未连接的)。</summary>
public sealed record AdapterRow(
    string Name,
    string Description,
    bool AdminEnabled,
    bool Connected,
    string Mac,
    string Ipv4,
    int Prefix,
    string Gateway,
    string Dns,
    bool Dhcp,
    long Speed,
    string Ipv6 = "",
    string Ipv6Gateway = "",
    string Ipv6Dns = "")
{
    public bool Up => AdminEnabled && Connected;

    public string StateText => !AdminEnabled ? "已禁用" : Connected ? "已连接" : "未连接";

    public string Cidr => Ipv4.Length > 0 ? $"{Ipv4}/{Prefix}" : "";
}

/// <summary>系统代理(WinINET)当下的配置。PAC 只读展示,本页不改。</summary>
public sealed record SystemProxyState(bool Enabled, string Server, string Bypass, string PacUrl);

/// <summary>一条外部命令的执行结果。失败时 Output 里是原样回显,便于把 netsh 的话直接贴给用户。</summary>
public readonly record struct CommandResult(bool Ok, string Output)
{
    /// <summary>用户在那张系统授权框上点了「否」。它不是失败,页面应当中性回显。</summary>
    public bool Canceled { get; init; }

    public static CommandResult Fail(string message) => new(false, message);

    public static CommandResult Denied() => new(false, "已取消管理员授权") { Canceled = true };

    /// <summary>取回显里第一行非空内容,弹提示时不至于糊一屏。</summary>
    public string Summary()
    {
        foreach (var line in Output.Split('\n'))
        {
            var text = line.Trim();
            if (text.Length > 0)
                return text;
        }

        return Ok ? "完成" : "失败";
    }
}
