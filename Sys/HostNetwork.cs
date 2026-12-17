using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Numerics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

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

/// <summary>
/// 本机网络配置:路由表、网卡启停与地址、系统代理。
///
/// 【为什么走 netsh / route 而不是 P/Invoke】
/// 这三件事的 Win32 面(SetIpInterfaceEntry / SetupDi 启停网卡 / WinINET 配置)
/// 都要先把一堆结构体按系统版本对齐,还要自己处理「改完怎么让系统生效」。
/// netsh 与 route 是系统自带、和「网络连接」面板同一套实现,回显也是现成的
/// 人话错误 —— 失败时直接把那一句贴给用户,比翻译 NTSTATUS 强。
///
/// 【写操作需要管理员】路由增删、网卡启停、改地址/ DNS 都要提权。
/// 未提权时按钮照常可点,点下去由 ElevatedNet 起一次管理员助手执行这一批命令:
/// 用户在 UAC 框上确认即可,主进程与会话都不重启。
///
/// 【系统代理是例外】它就在 HKCU 里,普通权限即可写;改完调 InternetSetOption
/// 通知 WinINET 重新读取,浏览器与大多数程序立刻生效。
///
/// 【与 SystemProxyProbe 的界限】那个模块只读不写,是「借道出去」用的;
/// 这里的写入全部来自用户在本页的显式操作,不会被任何自动流程调用。
/// </summary>
public static class HostNetwork
{
    private const string InetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    // 命令回显是系统 OEM 代码页(中文系统 936)。不指定的话 .NET 按 UTF-8 解,
    // 中文全成问号,失败原因也就没法看了。
    private static readonly Encoding ConsoleEncoding = RegisterAndResolveConsoleEncoding();

    private static readonly Regex ActiveRoutePattern = new(
        @"^\s*(\d{1,3}(?:\.\d{1,3}){3})\s+(\d{1,3}(?:\.\d{1,3}){3})\s+(\S+)\s+(\S+)\s+(\d+)\s*$",
        RegexOptions.Compiled);

    private static readonly Regex PersistentRoutePattern = new(
        @"^\s*(\d{1,3}(?:\.\d{1,3}){3})\s+(\d{1,3}(?:\.\d{1,3}){3})\s+(\d{1,3}(?:\.\d{1,3}){3})\s+(\d+)\s*$",
        RegexOptions.Compiled);

    // route print 的接口列表行:「接口索引...MAC......名字」,无 MAC 的回环只有一串点。
    private static readonly Regex InterfaceListPattern = new(@"^\s*(\d+)\.{3,}(.*)$", RegexOptions.Compiled);

    // 管理状态 / 状态 / 类型 / 接口名。netsh 的列宽是空格填充的,
    // 接口名本身可含空格,所以前三列各取一个 token,剩下全是名字。
    private static readonly Regex InterfaceStatePattern = new(
        @"^(已启用|已禁用|Enabled|Disabled)\s+(已连接|已断开连接|已断开|Connected|Disconnected)\s+(\S+)\s+(.+?)\s*$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    // ---- 路由 ----

    /// <summary>读 IPv4 与 IPv6 路由表。读不到(命令被策略挡掉等)回空表,页面显示「读不到」而不是崩。</summary>
    public static IReadOnlyList<RouteRow> ReadRoutes()
    {
        var list = new List<RouteRow>();
        var v4 = Run("route", "print", "-4");
        if (v4.Ok)
            list.AddRange(ParseRoutes(v4.Output));

        var v6 = Run("route", "print", "-6");
        if (v6.Ok)
            list.AddRange(ParseIpv6Routes(v6.Output));

        return list;
    }

    /// <summary>
    /// 解析 <c>route print -4</c> 的表格。拆出来是为了能在单测里喂样例文本。
    ///
    /// 活动路由 5 列(目标/掩码/网关/接口/跃点),永久路由 4 列(无接口列) ——
    /// 按列数区分即可,不必依赖「活动路由:」「永久路由:」这些会随系统语言变的标题。
    /// </summary>
    public static IReadOnlyList<RouteRow> ParseRoutes(string text)
    {
        var list = new List<RouteRow>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            if (line.Length == 0)
                continue;

            var active = ActiveRoutePattern.Match(line);
            if (active.Success)
            {
                list.Add(new RouteRow(
                    active.Groups[1].Value,
                    active.Groups[2].Value,
                    active.Groups[3].Value,
                    active.Groups[4].Value,
                    ParseMetric(active.Groups[5].Value),
                    Persistent: false));
                continue;
            }

            var persistent = PersistentRoutePattern.Match(line);
            if (persistent.Success)
            {
                list.Add(new RouteRow(
                    persistent.Groups[1].Value,
                    persistent.Groups[2].Value,
                    persistent.Groups[3].Value,
                    "",
                    ParseMetric(persistent.Groups[4].Value),
                    Persistent: true));
            }
        }

        // 默认路由(0.0.0.0)永远在最前,然后按网段、掩码从窄到宽。
        return list
            .OrderBy(r => AddressValue(r.Destination))
            .ThenBy(r => AddressValue(r.Mask))
            .ThenBy(r => r.Persistent ? 1 : 0)
            .ThenBy(r => r.Gateway, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>
    /// 解析 <c>route print -6</c> 的活动路由段。目标自带 /前缀(如 ::/0),
    /// 目的地址长时网关会折到下一行,接口列是索引号,按接口列表换成名字。
    /// </summary>
    public static IReadOnlyList<RouteRow> ParseIpv6Routes(string text)
    {
        var names = ParseInterfaceNames(text);
        var list = new List<RouteRow>();
        (string Destination, int InterfaceIndex, int Metric)? pending = null;

        foreach (var raw in text.Split('\n'))
        {
            var trimmed = raw.Trim();
            if (trimmed.Length == 0)
                continue;

            // 活动路由段结束后是永久路由段(格式不同,不在这里解析)。
            if (trimmed.StartsWith("===", StringComparison.Ordinal) && (list.Count > 0 || pending is not null))
                break;

            var tokens = trimmed.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (pending is not null)
            {
                if (tokens.Length == 1)
                {
                    list.Add(BuildIpv6Route(pending.Value.Destination, pending.Value.InterfaceIndex,
                        pending.Value.Metric, tokens[0], names));
                    pending = null;
                    continue;
                }

                pending = null;
            }

            if (tokens.Length < 3
                || !int.TryParse(tokens[0], NumberStyles.None, CultureInfo.InvariantCulture, out var iface)
                || !int.TryParse(tokens[1], NumberStyles.None, CultureInfo.InvariantCulture, out var metric)
                || !tokens[2].Contains('/'))
            {
                continue;
            }

            if (tokens.Length == 3)
            {
                pending = (tokens[2], iface, metric);
                continue;
            }

            list.Add(BuildIpv6Route(tokens[2], iface, metric, tokens[3], names));
        }

        // 默认路由(::)最前,然后按地址、前缀长度。
        return list
            .OrderBy(route => AddressValue6(route.Destination))
            .ThenBy(route => route.Mask, StringComparer.Ordinal)
            .ThenBy(route => route.Gateway, StringComparer.Ordinal)
            .ToList();
    }

    private static RouteRow BuildIpv6Route(string destination, int interfaceIndex, int metric, string gateway,
        IReadOnlyDictionary<int, string> interfaceNames)
    {
        var slash = destination.LastIndexOf('/');
        var address = slash >= 0 ? destination[..slash] : destination;
        var prefix = slash >= 0 ? destination[(slash + 1)..] : "";
        var interfaceName = interfaceNames.TryGetValue(interfaceIndex, out var name)
            ? name
            : interfaceIndex.ToString(CultureInfo.InvariantCulture);
        return new RouteRow(address, prefix, gateway, interfaceName, metric, Persistent: false, Ipv6: true);
    }

    private static Dictionary<int, string> ParseInterfaceNames(string text)
    {
        var names = new Dictionary<int, string>();
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            var match = InterfaceListPattern.Match(line);
            if (!match.Success)
                continue;

            var rest = match.Groups[2].Value;
            var separator = rest.LastIndexOf("...", StringComparison.Ordinal);
            var name = (separator >= 0 ? rest[(separator + 3)..] : rest).Trim();
            if (name.Length > 0 && int.TryParse(match.Groups[1].Value, NumberStyles.None,
                    CultureInfo.InvariantCulture, out var index))
                names[index] = name;
        }

        return names;
    }

    private static BigInteger AddressValue6(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetworkV6
            ? new BigInteger(address.GetAddressBytes(), isUnsigned: true, isBigEndian: true)
            : BigInteger.Zero;

    /// <summary>加一条路由。mask 传点分或前缀长度都认。未提权时会请求一次管理员授权。</summary>
    public static Task<CommandResult> AddRouteAsync(string destination, string mask, string gateway, int metric,
        bool persistent)
    {
        if (!IsIPv4(destination))
            return Task.FromResult(CommandResult.Fail("目的地址不是合法的 IPv4"));
        if (!TryNormalizeMask(mask, out var normalizedMask))
            return Task.FromResult(CommandResult.Fail("掩码要写 255.255.255.0 这样的点分,或 0~32 的前缀长度"));
        if (!IsIPv4(gateway))
            return Task.FromResult(CommandResult.Fail("网关不是合法的 IPv4"));
        if (metric is < 1 or > 9999)
            return Task.FromResult(CommandResult.Fail("跃点数应在 1~9999 之间"));

        var args = new List<string>();
        if (persistent)
            args.Add("-p");
        args.AddRange(new[]
        {
            "add", destination.Trim(), "mask", normalizedMask, gateway.Trim(),
            "metric", metric.ToString(CultureInfo.InvariantCulture),
        });
        return ElevatedNet.RunAsync(new[] { new ElevCommand("route", args.ToArray()) });
    }

    /// <summary>删一条路由。直连路由由系统维护,这里直接拒绝并说明原因。</summary>
    public static Task<CommandResult> DeleteRouteAsync(RouteRow route)
    {
        if (route.OnLink)
            return Task.FromResult(CommandResult.Fail("直连路由由系统按网卡地址维护,删掉也会自动加回来"));
        if (route.Ipv6)
            return Task.FromResult(CommandResult.Fail("IPv6 路由只读展示,不支持在这里删除"));

        var args = new List<string> { "delete", route.Destination, "mask", route.Mask };
        if (route.Gateway.Length > 0)
            args.Add(route.Gateway);
        return ElevatedNet.RunAsync(new[] { new ElevCommand("route", args.ToArray()) });
    }

    // ---- 网卡 ----

    /// <summary>列网卡:过滤规则与本机页一致(排掉 WAN Miniport、NDIS 筛选器等假接口)。</summary>
    public static IReadOnlyList<AdapterRow> ReadAdapters()
    {
        var states = ReadInterfaceStates();
        var list = new List<AdapterRow>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!LocalProbe.IsRealAdapter(nic))
                    continue;

                var properties = nic.GetIPProperties();
                var v4 = properties.UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == AddressFamily.InterNetwork);

                var gateway = properties.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "";

                var dns = string.Join(", ", properties.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                    .Select(d => d.ToString()));

                // 链路本地(fe80::)与多播不摆出来;其余地址连同前缀长度,多个用逗号隔开。
                var ipv6 = string.Join(", ", properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetworkV6
                        && !a.Address.IsIPv6LinkLocal && !a.Address.IsIPv6Multicast)
                    .Select(a => $"{a.Address}/{a.PrefixLength}"));

                var ipv6Gateway = properties.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetworkV6)
                    ?.Address.ToString() ?? "";

                var ipv6Dns = string.Join(", ", properties.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetworkV6)
                    .Select(d => d.ToString()));

                // 能拿到 DHCP 服务器 = 这块卡是自动获取;静态地址的卡这里是空。
                var dhcp = properties.DhcpServerAddresses.Count > 0;

                // netsh 的「已启用/已禁用」是管理状态,NetworkInterface 只给链路状态 ——
                // 禁用的卡在 .NET 里看起来也是 Down,必须靠 netsh 才分得出来。
                var state = states.TryGetValue(nic.Name, out var found)
                    ? found
                    : (Enabled: true, Connected: nic.OperationalStatus == OperationalStatus.Up);

                list.Add(new AdapterRow(
                    nic.Name,
                    nic.Description,
                    state.Enabled,
                    state.Connected,
                    FormatMac(nic.GetPhysicalAddress()),
                    v4?.Address.ToString() ?? "",
                    v4?.IPv4Mask is { } mask ? PrefixLength(mask) : 0,
                    gateway,
                    dns,
                    dhcp,
                    nic.Speed,
                    ipv6,
                    ipv6Gateway,
                    ipv6Dns));
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException
            or PlatformNotSupportedException or InvalidOperationException)
        {
            // 枚举失败就给空表,页面显示「读不到网卡」。
        }

        // 在用的排前面,然后真卡在虚拟卡前,最后按名字。
        return list
            .OrderByDescending(a => a.Up)
            .ThenByDescending(a => a.AdminEnabled)
            .ThenBy(a => a.Description.Contains("Virtual", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
            .ThenBy(a => a.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>解析 <c>netsh interface show interface</c>。拆出来给单测用。</summary>
    public static IReadOnlyDictionary<string, (bool Enabled, bool Connected)> ParseInterfaceStates(string text)
    {
        var states = new Dictionary<string, (bool Enabled, bool Connected)>(StringComparer.CurrentCultureIgnoreCase);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r', ' ', '\t');
            var match = InterfaceStatePattern.Match(line);
            if (!match.Success)
                continue;

            var name = match.Groups[4].Value.Trim();
            if (name.Length == 0)
                continue;

            states[name] = (IsEnabledWord(match.Groups[1].Value), IsConnectedWord(match.Groups[2].Value));
        }

        return states;
    }

    /// <summary>启用 / 禁用一块网卡。禁用会立刻断开这块卡上的连接。</summary>
    public static Task<CommandResult> SetAdapterEnabledAsync(string name, bool enable) =>
        ElevatedNet.RunAsync(new[]
        {
            new ElevCommand("netsh", new[]
            {
                "interface", "set", "interface", $"name={name}", enable ? "admin=enable" : "admin=disable",
            }),
        });

    /// <summary>地址与 DNS 都改回自动获取。两条命令一次授权、按顺序跑,前一条失败就不动 DNS。</summary>
    public static Task<CommandResult> SetDhcpAsync(string name) =>
        ElevatedNet.RunAsync(new[]
        {
            new ElevCommand("netsh", new[] { "interface", "ipv4", "set", "address", $"name={name}", "source=dhcp" }),
            new ElevCommand("netsh", new[]
            {
                "interface", "ipv4", "set", "dnsservers", $"name={name}", "source=dhcp",
            }),
        });

    /// <summary>改静态地址。网关留空表示只配地址不配默认网关。</summary>
    public static Task<CommandResult> SetStaticAddressAsync(string name, string ipv4, string mask, string gateway)
    {
        if (!IsIPv4(ipv4))
            return Task.FromResult(CommandResult.Fail("地址不是合法的 IPv4"));
        if (!TryNormalizeMask(mask, out var normalizedMask))
            return Task.FromResult(CommandResult.Fail("掩码要写 255.255.255.0 这样的点分,或 0~32 的前缀长度"));
        if (gateway.Length > 0 && !IsIPv4(gateway))
            return Task.FromResult(CommandResult.Fail("网关不是合法的 IPv4"));

        var args = new List<string>
        {
            "interface", "ipv4", "set", "address", $"name={name}",
            "source=static", $"address={ipv4.Trim()}", $"mask={normalizedMask}",
        };
        if (gateway.Length > 0)
        {
            args.Add($"gateway={gateway.Trim()}");
            args.Add("gwmetric=1");
        }

        return ElevatedNet.RunAsync(new[] { new ElevCommand("netsh", args.ToArray()) });
    }

    /// <summary>改 DNS。servers 给空数组 = 回到自动获取。多条 DNS 也是一次授权、按序执行。</summary>
    public static async Task<CommandResult> SetDnsAsync(string name, IReadOnlyList<string> servers)
    {
        if (servers.Count == 0)
        {
            return await ElevatedNet.RunAsync(new[]
            {
                new ElevCommand("netsh", new[]
                {
                    "interface", "ipv4", "set", "dnsservers", $"name={name}", "source=dhcp",
                }),
            });
        }

        foreach (var server in servers)
        {
            if (!IsIPv4(server))
                return CommandResult.Fail($"DNS「{server}」不是合法的 IPv4");
        }

        var commands = new List<ElevCommand>
        {
            new("netsh", new[]
            {
                "interface", "ipv4", "set", "dnsservers", $"name={name}",
                "source=static", $"address={servers[0].Trim()}", "register=primary",
            }),
        };
        for (var i = 1; i < servers.Count; i++)
        {
            commands.Add(new ElevCommand("netsh", new[]
            {
                "interface", "ipv4", "add", "dnsservers", $"name={name}",
                $"address={servers[i].Trim()}", $"index={i + 1}",
            }));
        }

        var result = await ElevatedNet.RunAsync(commands);
        return result.Ok ? new CommandResult(true, "DNS 已更新") : result;
    }

    // ---- 系统代理 ----

    public static SystemProxyState ReadSystemProxy()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InetSettingsKey);
            if (key is null)
                return new SystemProxyState(false, "", "", "");

            return new SystemProxyState(
                key.GetValue("ProxyEnable") is int enabled && enabled != 0,
                key.GetValue("ProxyServer") as string ?? "",
                key.GetValue("ProxyOverride") as string ?? "",
                key.GetValue("AutoConfigURL") as string ?? "");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or IOException)
        {
            return new SystemProxyState(false, "", "", "");
        }
    }

    /// <summary>
    /// 写系统代理并通知 WinINET。enabled=false 时保留服务器字符串(方便下次一键开回来),
    /// 只是把开关关掉。
    /// </summary>
    public static CommandResult ApplySystemProxy(bool enabled, string server, string bypass)
    {
        var address = server.Trim();
        if (enabled && address.Length == 0)
            return CommandResult.Fail("启用系统代理需要填写服务器,例如 127.0.0.1:7890");

        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(InetSettingsKey, writable: true);
            if (key is null)
                return CommandResult.Fail("打不开当前用户的 Internet 设置");

            key.SetValue("ProxyEnable", enabled ? 1 : 0, RegistryValueKind.DWord);

            if (address.Length > 0)
                key.SetValue("ProxyServer", address, RegistryValueKind.String);
            else
                key.DeleteValue("ProxyServer", false);

            if (bypass.Trim().Length > 0)
                key.SetValue("ProxyOverride", bypass.Trim(), RegistryValueKind.String);
            else
                key.DeleteValue("ProxyOverride", false);

            NotifyInternetSettingsChanged();
            return new CommandResult(true, enabled ? "系统代理已启用" : "系统代理已关闭");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or IOException)
        {
            return CommandResult.Fail(ex.Message);
        }
    }

    /// <summary>关掉系统代理,并把服务器与绕过列表一起清掉。</summary>
    public static CommandResult ClearSystemProxy() => ApplySystemProxy(false, "", "");

    /// <summary>进程环境里的代理变量。改了要重启应用才生效,页面只读展示。</summary>
    public static IReadOnlyList<(string Name, string Value)> ReadProxyEnvironment()
    {
        string[] names = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"];
        var list = new List<(string, string)>();
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name)
                ?? Environment.GetEnvironmentVariable(name.ToLowerInvariant())
                ?? "";
            list.Add((name, value));
        }

        return list;
    }

    /// <summary>只在本机回环上监听的端口。本机代理、DNS、开发服务都长这样。</summary>
    public static IReadOnlyList<int> ReadLoopbackPorts()
    {
        try
        {
            return IPGlobalProperties.GetIPGlobalProperties()
                .GetActiveTcpListeners()
                .Where(endpoint => endpoint.Address.Equals(IPAddress.Loopback))
                .Select(endpoint => endpoint.Port)
                .Distinct()
                .OrderBy(port => port)
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return Array.Empty<int>();
        }
    }

    // ---- 工具 ----

    /// <summary>把 255.255.255.0 或 24 都归一成点分掩码。纯数字只当前缀长度,不落到 IP 解析。</summary>
    public static bool TryNormalizeMask(string text, out string mask)
    {
        var trimmed = text.Trim();
        if (trimmed.Length == 0)
        {
            mask = "";
            return false;
        }

        // IPAddress.TryParse("33") 会解析成 0.0.0.33,纯数字必须先按前缀长度判掉。
        if (trimmed.All(c => c is >= '0' and <= '9'))
        {
            if (!int.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out var prefix)
                || prefix > 32)
            {
                mask = "";
                return false;
            }

            var bits = prefix == 0 ? 0u : uint.MaxValue << (32 - prefix);
            mask = string.Join(".", new[]
            {
                (bits >> 24) & 0xFF, (bits >> 16) & 0xFF, (bits >> 8) & 0xFF, bits & 0xFF,
            });
            return true;
        }

        if (IsIPv4(trimmed))
        {
            mask = trimmed;
            return true;
        }

        mask = "";
        return false;
    }

    /// <summary>只认点分四段:IPAddress.TryParse 会把 "33" 吃成 0.0.0.33。</summary>
    public static bool IsIPv4(string text)
    {
        var trimmed = text.Trim();
        return trimmed.Count(c => c == '.') == 3
            && IPAddress.TryParse(trimmed, out var address)
            && address.AddressFamily == AddressFamily.InterNetwork;
    }

    public static int PrefixLength(IPAddress mask)
    {
        var length = 0;
        foreach (var b in mask.GetAddressBytes())
        {
            for (var bit = 7; bit >= 0; bit--)
            {
                if ((b & (1 << bit)) == 0)
                    return length;
                length++;
            }
        }

        return length;
    }

    private static long AddressValue(string text) =>
        IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork
            ? address.GetAddressBytes().Aggregate(0u, (value, b) => (value << 8) | b)
            : long.MaxValue;

    private static int ParseMetric(string text) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var metric) ? metric : 0;

    private static bool IsEnabledWord(string word) =>
        word is "已启用" or "启用" || word.Equals("Enabled", StringComparison.OrdinalIgnoreCase);

    private static bool IsConnectedWord(string word) =>
        word is "已连接" or "连接" || word.Equals("Connected", StringComparison.OrdinalIgnoreCase);

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 0 ? "" : string.Join("-", bytes.Select(b => b.ToString("X2")));
    }

    private static Dictionary<string, (bool Enabled, bool Connected)> ReadInterfaceStates()
    {
        var result = Run("netsh", "interface", "show", "interface");
        return result.Ok
            ? new Dictionary<string, (bool Enabled, bool Connected)>(ParseInterfaceStates(result.Output), StringComparer.CurrentCultureIgnoreCase)
            : new Dictionary<string, (bool Enabled, bool Connected)>(StringComparer.CurrentCultureIgnoreCase);
    }

    private static Encoding RegisterAndResolveConsoleEncoding()
    {
        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            return Encoding.UTF8;
        }
    }

    /// <summary>
    /// 跑一条系统命令。stdout / stderr 异步读,避免管道写满后双方互等;
    /// 15 秒还没退出就当它卡住,杀掉并按失败返回。
    /// 管理员助手(ElevatedNet)也走这里,提权前后是同一套超时与代码页解码。
    /// </summary>
    internal static CommandResult Run(string file, params string[] args)
    {
        try
        {
            var start = new ProcessStartInfo
            {
                FileName = file,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = ConsoleEncoding,
                StandardErrorEncoding = ConsoleEncoding,
            };
            foreach (var arg in args)
                start.ArgumentList.Add(arg);

            using var process = Process.Start(start);
            if (process is null)
                return CommandResult.Fail($"无法启动 {file}");

            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();

            if (!process.WaitForExit(15000))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException
                    or System.ComponentModel.Win32Exception)
                {
                    // 进程刚好自己退了,不用处理。
                }

                return CommandResult.Fail($"{file} 超时未返回");
            }

            var text = (stdout.Result + stderr.Result).Trim();
            return new CommandResult(process.ExitCode == 0, text);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception
            or InvalidOperationException or IOException)
        {
            return CommandResult.Fail(ex.Message);
        }
    }

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr internet, int option, IntPtr buffer, int length);

    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;

    /// <summary>告诉 WinINET「设置变了」,否则已打开的浏览器还会按旧代理走。</summary>
    private static void NotifyInternetSettingsChanged()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            // 通知发不出去不影响注册表里已经写好的值,程序下次启动仍然生效。
        }
    }
}
