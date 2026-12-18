using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace TalosDesk.Sys;

/// <summary>
/// Linux 版本机网络配置:路由表、网卡、本机回环监听、系统代理读写。
///
/// 【写操作怎么落地】路由/网卡启停走 ip,静态地址/DHCP/DNS 走 nmcli(NetworkManager),
/// 都经 pkexec 做一次性提权;系统代理写 GNOME(gsettings)或 KDE(kioslaverc)当前用户设置。
/// 工具或服务缺席时如实返回失败原因,不静默失败也不假装成功。
/// </summary>
public static class HostNetwork
{

    // ---- 路由 ----

    /// <summary>读 IPv4 与 IPv6 路由表。ip 命令不可用时 IPv4 退回 /proc/net/route。</summary>
    public static IReadOnlyList<RouteRow> ReadRoutes()
    {
        var v4 = new List<RouteRow>();
        var v6 = new List<RouteRow>();

        var ipv4 = RunTool("ip", "-4", "route", "show");
        if (ipv4.Ok)
            ParseIpRoute(ipv4.Output, ipv6: false, v4);
        else
            v4.AddRange(ParseProcNetRoute());

        var ipv6 = RunTool("ip", "-6", "route", "show");
        if (ipv6.Ok)
            ParseIpRoute(ipv6.Output, ipv6: true, v6);

        // 默认路由永远在最前,然后按网段、掩码从窄到宽;IPv6 排 IPv4 后面。
        return v4
            .OrderBy(r => AddressValue(r.Destination))
            .ThenBy(r => AddressValue(r.Mask))
            .ThenBy(r => r.Gateway, StringComparer.Ordinal)
            .Concat(v6
                .OrderBy(r => r.Destination, StringComparer.Ordinal)
                .ThenBy(r => r.Mask, StringComparer.Ordinal)
                .ThenBy(r => r.Gateway, StringComparer.Ordinal))
            .ToList();
    }

    /// <summary>
    /// 解析 <c>ip route</c> 的输出。默认路由写成 default → 0.0.0.0/::,直连(无 via)
    /// 的网关记成「在链路上」,与 Windows 路由表的展示口径对齐。
    /// </summary>
    private static void ParseIpRoute(string text, bool ipv6, List<RouteRow> list)
    {
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length == 0)
                continue;

            var head = tokens[0];
            // 特殊路由类型(blackhole/unreachable/prohibit/local 等)首词是类型不是网段,不摆进普通路由表。
            if (head is "unreachable" or "blackhole" or "prohibit" or "local" or "broadcast"
                or "multicast" or "anycast" or "throw" or "nat")
                continue;

            string destination;
            string mask;
            if (head == "default")
            {
                destination = ipv6 ? "::" : "0.0.0.0";
                mask = "0";
            }
            else
            {
                var slash = head.IndexOf('/');
                destination = slash >= 0 ? head[..slash] : head;
                mask = slash >= 0 ? head[(slash + 1)..] : (ipv6 ? "128" : "32");
            }

            if (ipv6)
            {
                if (!destination.Contains(':'))
                    continue;
            }
            else
            {
                if (!IsIPv4(destination))
                    continue;
                if (TryNormalizeMask(mask, out var dotted))
                    mask = dotted;
            }

            var gateway = "";
            var iface = "";
            var source = "";
            var metric = 0;

            for (var i = 1; i < tokens.Length; i++)
            {
                switch (tokens[i])
                {
                    case "via" when i + 1 < tokens.Length:
                        gateway = tokens[++i];
                        break;
                    case "dev" when i + 1 < tokens.Length:
                        iface = tokens[++i];
                        break;
                    case "src" when i + 1 < tokens.Length:
                        source = tokens[++i];
                        break;
                    case "metric" when i + 1 < tokens.Length:
                        _ = int.TryParse(tokens[++i], NumberStyles.None, CultureInfo.InvariantCulture, out metric);
                        break;
                }
            }

            // 接口列优先放源地址;没有 src 就放网卡名,总比空着强。
            var interfaceText = source.Length > 0 ? source : iface;

            list.Add(new RouteRow(
                destination,
                mask,
                gateway.Length > 0 ? gateway : "在链路上",
                interfaceText,
                metric,
                Persistent: false,
                Ipv6: ipv6));
        }
    }

    /// <summary>没有 ip 命令时从 /proc/net/route 读 IPv4 路由(十六进制小端)。</summary>
    private static IReadOnlyList<RouteRow> ParseProcNetRoute()
    {
        var list = new List<RouteRow>();
        var lines = ReadTextFile("/proc/net/route").Split('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Split('\t', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 8)
                parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 8)
                continue;

            var destination = HexToIPv4(parts[1]);
            var gatewayAddress = HexToIPv4(parts[2]);
            var mask = HexToIPv4(parts[7]);
            if (destination is null || gatewayAddress is null || mask is null)
                continue;

            if (!int.TryParse(parts[6], NumberStyles.None, CultureInfo.InvariantCulture, out var metric))
                metric = 0;

            // 网关全 0 = 直连路由,沿用界面认的「在链路上」。
            var gateway = gatewayAddress.Equals(IPAddress.Any) ? "在链路上" : gatewayAddress.ToString();

            list.Add(new RouteRow(destination.ToString(), mask.ToString(), gateway, parts[0], metric, Persistent: false));
        }

        return list;
    }

    /// <summary>/proc/net/route 的地址是主机字节序的小端十六进制。</summary>
    private static IPAddress? HexToIPv4(string hex)
    {
        if (hex.Length != 8 || !uint.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
            return null;

        return new IPAddress(new[]
        {
            (byte)(value & 0xFF),
            (byte)((value >> 8) & 0xFF),
            (byte)((value >> 16) & 0xFF),
            (byte)((value >> 24) & 0xFF),
        });
    }

    // ---- 网卡 ----

    /// <summary>列网卡。管理状态与链路状态取自 /sys/class/net,与 ip link 的口径一致。</summary>
    public static IReadOnlyList<AdapterRow> ReadAdapters()
    {
        var list = new List<AdapterRow>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsShownAdapter(nic))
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

                var adminEnabled = ReadInterfaceUp(nic);
                var connected = ReadCarrier(nic.Name) ?? (nic.OperationalStatus == OperationalStatus.Up);

                long speed = 0;
                try
                {
                    speed = nic.Speed;
                }
                catch
                {
                    // 虚拟网卡常问不到速率。
                }

                var description = nic.Description;
                if (string.IsNullOrWhiteSpace(description) || description == nic.Name)
                    description = "Linux 网络接口";

                list.Add(new AdapterRow(
                    nic.Name,
                    description,
                    adminEnabled,
                    connected,
                    FormatMac(nic.GetPhysicalAddress()),
                    v4?.Address.ToString() ?? "",
                    PrefixOf(v4),
                    gateway,
                    dns,
                    HasDhcpLease(nic, properties),
                    speed,
                    ipv6,
                    ipv6Gateway,
                    ipv6Dns));
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
            or InvalidOperationException)
        {
            // 枚举失败就给已采到的部分。
        }

        // 在用的排前面,然后按名字。
        return list
            .OrderByDescending(a => a.Up)
            .ThenByDescending(a => a.AdminEnabled)
            .ThenBy(a => a.Name, StringComparer.Ordinal)
            .ToList();
    }

    private static bool IsShownAdapter(NetworkInterface nic) =>
        nic.NetworkInterfaceType != NetworkInterfaceType.Loopback;

    private static int PrefixOf(UnicastIPAddressInformation? info)
    {
        if (info is null)
            return 0;

        try
        {
            return info.PrefixLength;
        }
        catch
        {
            // 个别平台拿不到前缀长度,退回掩码换算。
        }

        try
        {
            return PrefixLength(info.IPv4Mask);
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>管理状态:/sys/class/net/&lt;名&gt;/flags 的 IFF_UP 位(0x1)。</summary>
    private static bool ReadInterfaceUp(NetworkInterface nic)
    {
        var flags = ReadTextFile($"/sys/class/net/{nic.Name}/flags").Trim();
        if (flags.Length > 0)
        {
            var digits = flags.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? flags[2..] : flags;
            if (ulong.TryParse(digits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value))
                return (value & 0x1) != 0;
        }

        return nic.OperationalStatus != OperationalStatus.Down;
    }

    /// <summary>链路载波:/sys/class/net/&lt;名&gt;/carrier,读不到返回 null(由调用方退回 OperationalStatus)。</summary>
    private static bool? ReadCarrier(string name)
    {
        var text = ReadTextFile($"/sys/class/net/{name}/carrier").Trim();
        return text switch
        {
            "1" => true,
            "0" => false,
            _ => null,
        };
    }

    /// <summary>
    /// 是否自动获取地址。Linux 没有统一「DHCP 服务器」查询口,.NET 的
    /// DhcpServerAddresses 多数发行版为空,所以再看一眼常见 DHCP 客户端的租约文件;
    /// 都找不到就按静态地址展示(宁可说不知道,不编一个「DHCP」)。
    /// </summary>
    private static bool HasDhcpLease(NetworkInterface nic, IPInterfaceProperties properties)
    {
        try
        {
            if (properties.DhcpServerAddresses.Count > 0)
                return true;
        }
        catch
        {
            // 某些运行时版本在 Linux 上直接抛,忽略继续看租约文件。
        }

        try
        {
            var index = -1;
            try
            {
                index = properties.GetIPv4Properties()?.Index ?? -1;
            }
            catch
            {
                // 没配 IPv4 的网卡问不到 ifindex。
            }

            if (index >= 0 && File.Exists($"/run/systemd/netif/leases/{index}"))
                return true;

            var quoted = $"INTERFACE='{nic.Name}'";
            var bare = $"INTERFACE={nic.Name}";
            foreach (var dir in new[] { "/var/lib/NetworkManager", "/var/lib/dhcp" })
            {
                if (!Directory.Exists(dir))
                    continue;

                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    var text = ReadTextFile(file);
                    if (text.Length > 0
                        && (text.Contains(quoted, StringComparison.Ordinal)
                            || text.Contains(bare, StringComparison.Ordinal)))
                        return true;
                }
            }
        }
        catch
        {
            // 只是辅助判断,读不到就当静态地址。
        }

        return false;
    }

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 0 ? "" : string.Join("-", bytes.Select(b => b.ToString("X2")));
    }

    // ---- 写操作:路由 / 网卡 / 地址 / DNS ----

    public static async Task<CommandResult> AddRouteAsync(string destination, string mask, string gateway, int metric,
        bool persistent)
    {
        if (!IsIPv4(destination))
            return CommandResult.Fail("目的地址不是合法的 IPv4");
        if (!TryNormalizeMask(mask, out var normalizedMask))
            return CommandResult.Fail("掩码要写 255.255.255.0 这样的点分,或 0~32 的前缀长度");
        if (!IsIPv4(gateway))
            return CommandResult.Fail("网关不是合法的 IPv4");
        if (metric is < 1 or > 9999)
            return CommandResult.Fail("跃点数应在 1~9999 之间");

        var prefix = PrefixLength(IPAddress.Parse(normalizedMask));
        var result = await LinuxElevatedNet.RunAsync(new[]
        {
            new LinuxElevCommand("ip", new[]
            {
                "route", "add", $"{destination.Trim()}/{prefix}", "via", gateway.Trim(),
                "metric", metric.ToString(CultureInfo.InvariantCulture),
            }),
        });

        // ip route 只写运行时表:重启即失,这里如实说明而不是假装已经持久化。
        return result.Ok && persistent
            ? new CommandResult(true, "路由已添加(仅在本次开机内有效,重启后失效)")
            : result;
    }

    public static Task<CommandResult> DeleteRouteAsync(RouteRow route)
    {
        if (route.OnLink)
            return Task.FromResult(CommandResult.Fail("直连路由由系统按网卡地址维护,删掉也会自动加回来"));
        if (route.Ipv6)
            return Task.FromResult(CommandResult.Fail("IPv6 路由只读展示,不支持在这里删除"));
        if (!IsIPv4(route.Destination) || !TryNormalizeMask(route.Mask, out var normalizedMask))
            return Task.FromResult(CommandResult.Fail("路由地址或掩码不合法"));

        var prefix = PrefixLength(IPAddress.Parse(normalizedMask));
        var args = new List<string> { "route", "del", $"{route.Destination.Trim()}/{prefix}" };
        if (IsIPv4(route.Gateway))
        {
            args.Add("via");
            args.Add(route.Gateway.Trim());
        }

        if (route.Metric > 0)
        {
            args.Add("metric");
            args.Add(route.Metric.ToString(CultureInfo.InvariantCulture));
        }

        return LinuxElevatedNet.RunAsync(new[] { new LinuxElevCommand("ip", args.ToArray()) });
    }

    public static Task<CommandResult> SetAdapterEnabledAsync(string name, bool enable)
    {
        var device = name.Trim();
        if (!IsValidInterfaceName(device))
            return Task.FromResult(CommandResult.Fail("网卡名不合法"));

        var args = new List<string> { "link", "set", "dev", device, enable ? "up" : "down" };
        return LinuxElevatedNet.RunAsync(new[] { new LinuxElevCommand("ip", args.ToArray()) });
    }

    public static async Task<CommandResult> SetDhcpAsync(string name)
    {
        var conn = ResolveNmConnection(name, out var error);
        if (conn is null)
            return CommandResult.Fail(error);

        return await LinuxElevatedNet.RunAsync(new[]
        {
            new LinuxElevCommand("nmcli", new[]
            {
                "connection", "modify", conn,
                "ipv4.method", "auto",
                "ipv4.addresses", "",
                "ipv4.gateway", "",
                "ipv4.dns", "",
                "ipv4.ignore-auto-dns", "no",
            }),
            new LinuxElevCommand("nmcli", new[] { "connection", "up", conn }),
        });
    }

    public static async Task<CommandResult> SetStaticAddressAsync(string name, string ipv4, string mask,
        string gateway)
    {
        if (!IsIPv4(ipv4))
            return CommandResult.Fail("地址不是合法的 IPv4");
        if (!TryNormalizeMask(mask, out var normalizedMask))
            return CommandResult.Fail("掩码要写 255.255.255.0 这样的点分,或 0~32 的前缀长度");
        if (gateway.Length > 0 && !IsIPv4(gateway))
            return CommandResult.Fail("网关不是合法的 IPv4");

        var conn = ResolveNmConnection(name, out var error);
        if (conn is null)
            return CommandResult.Fail(error);

        var prefix = PrefixLength(IPAddress.Parse(normalizedMask));
        return await LinuxElevatedNet.RunAsync(new[]
        {
            new LinuxElevCommand("nmcli", new[]
            {
                "connection", "modify", conn,
                "ipv4.method", "manual",
                "ipv4.addresses", $"{ipv4.Trim()}/{prefix}",
                "ipv4.gateway", gateway.Trim(),
            }),
            new LinuxElevCommand("nmcli", new[] { "connection", "up", conn }),
        });
    }

    public static async Task<CommandResult> SetDnsAsync(string name, IReadOnlyList<string> servers)
    {
        foreach (var server in servers)
        {
            if (!IsIPv4(server))
                return CommandResult.Fail($"DNS「{server}」不是合法的 IPv4");
        }

        var conn = ResolveNmConnection(name, out var error);
        if (conn is null)
            return CommandResult.Fail(error);

        var args = new List<string> { "connection", "modify", conn };
        if (servers.Count == 0)
        {
            args.AddRange(new[] { "ipv4.dns", "", "ipv4.ignore-auto-dns", "no" });
        }
        else
        {
            args.AddRange(new[]
            {
                "ipv4.dns", string.Join(" ", servers.Select(s => s.Trim())),
                "ipv4.ignore-auto-dns", "yes",
            });
        }

        var result = await LinuxElevatedNet.RunAsync(new[]
        {
            new LinuxElevCommand("nmcli", args.ToArray()),
            new LinuxElevCommand("nmcli", new[] { "connection", "up", conn }),
        });
        return result.Ok ? new CommandResult(true, "DNS 已更新") : result;
    }

    private static bool IsValidInterfaceName(string name) =>
        name.Length is > 0 and <= 15
        && !name.StartsWith('-')
        && name.All(c => !char.IsWhiteSpace(c) && c != '/' && c != ':');

    /// <summary>找出网卡对应的 NetworkManager 连接名;找不到返回 null 并给原因。</summary>
    private static string? ResolveNmConnection(string name, out string error)
    {
        error = "";
        var device = name.Trim();
        if (!IsValidInterfaceName(device))
        {
            error = "网卡名不合法";
            return null;
        }

        var probe = LinuxElevatedNet.RunCommand("nmcli",
            new[] { "-t", "-f", "GENERAL.CONNECTION", "device", "show", device }, 8000);
        if (!probe.Ok)
        {
            error = probe.Output.Contains("No such file", StringComparison.OrdinalIgnoreCase)
                || probe.Output.Contains("无法执行", StringComparison.Ordinal)
                    ? "未安装 nmcli,修改地址与 DNS 需要 NetworkManager"
                    : $"读取 NetworkManager 连接失败:{probe.Summary()}";
            return null;
        }

        foreach (var raw in probe.Output.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("GENERAL.CONNECTION:", StringComparison.Ordinal))
                continue;

            var value = line["GENERAL.CONNECTION:".Length..].Trim();
            if (value.Length > 0 && value != "--")
                return value;
        }

        error = $"网卡「{device}」没有对应的 NetworkManager 连接";
        return null;
    }

    // ---- 代理 / 回环端口 ----

    // ---- 系统代理(GNOME gsettings / KDE kioslaverc) ----

    private enum ProxyBackend
    {
        None,
        Gnome,
        Kde,
    }

    private static readonly Lazy<ProxyBackend> ProxyBackendKind = new(DetectProxyBackend, isThreadSafe: true);

    private sealed record ProxyServerParts(string? Http, string? Https);

    /// <summary>
    /// 读当前用户的系统代理:GNOME 读 gsettings,KDE 读 kioslaverc,
    /// 都认不出来时退回代理环境变量视图。
    /// </summary>
    public static SystemProxyState ReadSystemProxy() => ProxyBackendKind.Value switch
    {
        ProxyBackend.Gnome => ReadGnomeProxy(),
        ProxyBackend.Kde => ReadKdeProxy(),
        _ => ReadEnvironmentProxy(),
    };

    /// <summary>写系统代理。enabled=false 且 server 为空时同时清掉服务器与绕过列表(与 Windows 版口径一致)。</summary>
    public static CommandResult ApplySystemProxy(bool enabled, string server, string bypass)
    {
        var address = server.Trim();
        if (enabled && address.Length == 0)
            return CommandResult.Fail("启用系统代理需要填写服务器,例如 127.0.0.1:7890");

        return ProxyBackendKind.Value switch
        {
            ProxyBackend.Gnome => ApplyGnomeProxy(enabled, address, bypass),
            ProxyBackend.Kde => ApplyKdeProxy(enabled, address, bypass),
            _ => CommandResult.Fail("找不到可写的系统代理设置(需要 GNOME gsettings 或 KDE kwriteconfig)"),
        };
    }

    public static CommandResult ClearSystemProxy() => ApplySystemProxy(false, "", "");

    /// <summary>没有桌面代理后端时的兜底视图:进程环境变量里的代理设置。</summary>
    private static SystemProxyState ReadEnvironmentProxy()
    {
        var http = ProxyEnv("HTTP_PROXY");
        var https = ProxyEnv("HTTPS_PROXY");
        var all = ProxyEnv("ALL_PROXY");
        var bypass = ProxyEnv("NO_PROXY");

        string server;
        if (http.Length > 0 && https.Length > 0 && !http.Equals(https, StringComparison.OrdinalIgnoreCase))
            server = $"http={http};https={https}";
        else if (http.Length > 0)
            server = http;
        else if (https.Length > 0)
            server = https;
        else
            server = all;

        return new SystemProxyState(server.Length > 0, server, bypass, PacUrl: "");
    }

    private static ProxyBackend DetectProxyBackend()
    {
        var desktop = (Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "")
            + " " + (Environment.GetEnvironmentVariable("DESKTOP_SESSION") ?? "");
        var isKdeDesktop = desktop.Contains("KDE", StringComparison.OrdinalIgnoreCase)
            || desktop.Contains("Plasma", StringComparison.OrdinalIgnoreCase)
            || Environment.GetEnvironmentVariable("KDE_FULL_SESSION") is { Length: > 0 };

        var kdeTool = FindKdeConfigTool();
        if (isKdeDesktop)
            return kdeTool is not null ? ProxyBackend.Kde : ProxyBackend.None;

        if (GnomeAvailable())
            return ProxyBackend.Gnome;

        if (kdeTool is not null || File.Exists(KdeConfigPath()))
            return ProxyBackend.Kde;

        return ProxyBackend.None;
    }

    private static bool GnomeAvailable()
    {
        if (!HasCommand("gsettings"))
            return false;

        var probe = RunTool("gsettings", "list-schemas");
        return probe.Ok
            && probe.Output.Split('\n').Any(line => line.Trim() == "org.gnome.system.proxy");
    }

    private static bool HasCommand(string name)
    {
        if (name.Length == 0 || name.Contains('/'))
            return false;

        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (var dir in path.Split(':', StringSplitOptions.RemoveEmptyEntries))
        {
            try
            {
                if (File.Exists(Path.Combine(dir, name)))
                    return true;
            }
            catch
            {
                // 个别 PATH 项不合法,跳过继续找。
            }
        }

        return false;
    }

    private static string? FindKdeConfigTool() =>
        HasCommand("kwriteconfig6") ? "kwriteconfig6"
        : HasCommand("kwriteconfig5") ? "kwriteconfig5"
        : null;

    private static string KdeConfigPath()
    {
        var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        if (string.IsNullOrWhiteSpace(configHome))
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            configHome = Path.Combine(home, ".config");
        }

        return Path.Combine(configHome, "kioslaverc");
    }

    // ---- GNOME ----

    private static string GnomeGet(string schema, string key)
    {
        var result = RunTool("gsettings", "get", schema, key);
        return result.Ok ? result.Output.Trim() : "";
    }

    private static string UnquoteGvariant(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length < 2 || trimmed[0] != '\'' || trimmed[^1] != '\'')
            return trimmed;

        var body = trimmed[1..^1];
        var builder = new StringBuilder(body.Length);
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '\\' && i + 1 < body.Length)
            {
                builder.Append(body[++i]);
                continue;
            }

            builder.Append(body[i]);
        }

        return builder.ToString();
    }

    private static int ParseLeadingInt(string text)
    {
        var trimmed = text.Trim();
        var start = 0;
        while (start < trimmed.Length && !char.IsDigit(trimmed[start]))
            start++;

        var end = start;
        while (end < trimmed.Length && char.IsDigit(trimmed[end]))
            end++;

        return end > start
            && int.TryParse(trimmed[start..end], NumberStyles.None, CultureInfo.InvariantCulture, out var value)
                ? value
                : 0;
    }

    private static List<string> ParseGvariantStringArray(string text)
    {
        var list = new List<string>();
        var current = new StringBuilder();
        var inQuote = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (!inQuote)
            {
                if (c == '\'')
                {
                    inQuote = true;
                    current.Clear();
                }

                continue;
            }

            if (c == '\\' && i + 1 < text.Length)
            {
                current.Append(text[++i]);
                continue;
            }

            if (c == '\'')
            {
                list.Add(current.ToString());
                inQuote = false;
                continue;
            }

            current.Append(c);
        }

        return list;
    }

    private static string FormatGvariantStringArray(IReadOnlyList<string> items)
    {
        if (items.Count == 0)
            return "[]";

        return "[" + string.Join(", ", items.Select(item =>
            "'" + item.Replace("\\", "\\\\").Replace("'", "\\'") + "'")) + "]";
    }

    private static SystemProxyState ReadGnomeProxy()
    {
        var mode = UnquoteGvariant(GnomeGet("org.gnome.system.proxy", "mode"));
        var http = GnomeEndpoint("http");
        var https = GnomeEndpoint("https");
        var bypass = string.Join(";",
            ParseGvariantStringArray(GnomeGet("org.gnome.system.proxy", "ignore-hosts")));
        var pac = UnquoteGvariant(GnomeGet("org.gnome.system.proxy", "autoconfig-url"));

        return new SystemProxyState(mode == "manual", CombineEndpoints(http, https), bypass, pac);
    }

    private static string GnomeEndpoint(string scheme)
    {
        var schema = $"org.gnome.system.proxy.{scheme}";
        var host = UnquoteGvariant(GnomeGet(schema, "host"));
        var port = ParseLeadingInt(GnomeGet(schema, "port"));
        return host.Length > 0 && port > 0 ? $"{host}:{port}" : "";
    }

    private static string CombineEndpoints(string http, string https)
    {
        if (http.Length > 0 && https.Length > 0 && !http.Equals(https, StringComparison.OrdinalIgnoreCase))
            return $"http={http};https={https}";
        return http.Length > 0 ? http : https;
    }

    private static CommandResult ApplyGnomeProxy(bool enabled, string server, string bypass)
    {
        if (!TryParseProxyServer(server, out var parts, out var error))
            return CommandResult.Fail(error);

        var failure = "";
        void Set(string schema, string key, string value)
        {
            if (failure.Length > 0)
                return;

            var result = RunTool("gsettings", "set", schema, key, value);
            if (!result.Ok)
                failure = $"gsettings set {schema} {key} 失败:{result.Output}";
        }

        void SetEndpoint(string scheme, string? endpoint)
        {
            var schema = $"org.gnome.system.proxy.{scheme}";
            if (endpoint is not null && TryParseHostPort(endpoint, out var host, out var port))
            {
                Set(schema, "host", host);
                Set(schema, "port", port.ToString(CultureInfo.InvariantCulture));
            }
            else
            {
                Set(schema, "host", "");
                Set(schema, "port", "0");
            }
        }

        Set("org.gnome.system.proxy", "mode", enabled ? "manual" : "none");

        var hasServer = server.Length > 0;
        SetEndpoint("http", hasServer ? parts.Http : null);
        SetEndpoint("https", hasServer ? parts.Https : null);
        Set("org.gnome.system.proxy", "ignore-hosts", FormatGvariantStringArray(SplitBypass(bypass)));

        return failure.Length > 0
            ? CommandResult.Fail(failure)
            : new CommandResult(true, enabled ? "系统代理已启用" : "系统代理已关闭");
    }

    // ---- KDE ----

    private static Dictionary<string, string> ReadKdeProxySettings()
    {
        var values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var inGroup = false;
        foreach (var raw in ReadTextFile(KdeConfigPath()).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;

            if (line[0] == '[')
            {
                inGroup = line.Equals("[Proxy Settings]", StringComparison.OrdinalIgnoreCase);
                continue;
            }

            if (!inGroup)
                continue;

            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;

            values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }

        return values;
    }

    private static string NormalizeKdeProxy(string text)
    {
        var value = text.Trim();
        if (value.Length == 0)
            return "";

        value = value.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .TrimEnd('/');

        // 老版本 KDE 把主机与端口写成 "127.0.0.1 7890",统一成冒号形式。
        if (!value.Contains(':') && value.Contains(' '))
            value = value.Replace(' ', ':');

        return value;
    }

    private static SystemProxyState ReadKdeProxy()
    {
        var values = ReadKdeProxySettings();
        values.TryGetValue("ProxyType", out var proxyType);
        var http = NormalizeKdeProxy(values.GetValueOrDefault("httpProxy", ""));
        var https = NormalizeKdeProxy(values.GetValueOrDefault("httpsProxy", ""));
        var bypass = string.Join(";",
            values.GetValueOrDefault("NoProxyFor", "")
                .Split(',', StringSplitOptions.RemoveEmptyEntries)
                .Select(item => item.Trim())
                .Where(item => item.Length > 0));
        var pac = values.GetValueOrDefault("Proxy Config Script", "");

        return new SystemProxyState(proxyType == "1", CombineEndpoints(http, https), bypass, pac);
    }

    private static CommandResult ApplyKdeProxy(bool enabled, string server, string bypass)
    {
        if (!TryParseProxyServer(server, out var parts, out var error))
            return CommandResult.Fail(error);

        var tool = FindKdeConfigTool();
        if (tool is null)
            return CommandResult.Fail("找不到 kwriteconfig5 / kwriteconfig6,无法写入 KDE 代理设置");

        var failure = "";
        void Set(string key, string value)
        {
            if (failure.Length > 0)
                return;

            var result = RunTool(tool, "--file", "kioslaverc", "--group", "Proxy Settings", "--key", key, value);
            if (!result.Ok)
                failure = $"写入 KDE 代理设置失败:{result.Output}";
        }

        Set("ProxyType", enabled ? "1" : "0");

        var hasServer = server.Length > 0;
        Set("httpProxy", hasServer && parts.Http is not null ? "http://" + parts.Http : "");
        Set("httpsProxy", hasServer && parts.Https is not null ? "http://" + parts.Https : "");
        Set("NoProxyFor", string.Join(",", SplitBypass(bypass)));

        return failure.Length > 0
            ? CommandResult.Fail(failure)
            : new CommandResult(true, enabled ? "系统代理已启用" : "系统代理已关闭");
    }

    // ---- 代理文本解析 ----

    private static List<string> SplitBypass(string bypass) =>
        bypass.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(item => item.Trim())
            .Where(item => item.Length > 0)
            .ToList();

    /// <summary>解析服务器串:裸 host:port 或 http=…;https=… 分协议写法。</summary>
    private static bool TryParseProxyServer(string server, out ProxyServerParts parts, out string error)
    {
        parts = new ProxyServerParts(null, null);
        error = "";
        var text = server.Trim();
        if (text.Length == 0)
            return true;

        string? http = null;
        string? https = null;
        foreach (var raw in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var entry = raw.Trim();
            if (entry.Length == 0)
                continue;

            var scheme = "";
            var eq = entry.IndexOf('=');
            if (eq > 0)
            {
                scheme = entry[..eq].Trim().ToLowerInvariant();
                entry = entry[(eq + 1)..].Trim();
            }

            entry = entry.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
                .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
                .TrimEnd('/');

            if (!TryParseHostPort(entry, out var host, out var port))
            {
                error = $"代理服务器「{raw.Trim()}」格式应为 host:port,例如 127.0.0.1:7890";
                return false;
            }

            var endpoint = $"{host}:{port}";
            switch (scheme)
            {
                case "":
                    http ??= endpoint;
                    https ??= endpoint;
                    break;
                case "http":
                    http = endpoint;
                    break;
                case "https":
                    https = endpoint;
                    break;
                default:
                    error = $"不支持的协议前缀「{scheme}」,只支持 http 与 https";
                    return false;
            }
        }

        parts = new ProxyServerParts(http, https);
        return true;
    }

    private static bool TryParseHostPort(string text, out string host, out int port)
    {
        host = "";
        port = 0;
        var trimmed = text.Trim();
        var colon = trimmed.LastIndexOf(':');
        if (colon <= 0 || colon == trimmed.Length - 1)
            return false;

        host = trimmed[..colon].Trim().Trim('[', ']');
        return host.Length > 0
            && int.TryParse(trimmed[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    /// <summary>进程环境里的代理变量。改了要重启应用才生效,页面只读展示。</summary>
    public static IReadOnlyList<(string Name, string Value)> ReadProxyEnvironment()
    {
        string[] names = ["HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "NO_PROXY"];
        var list = new List<(string, string)>();
        foreach (var name in names)
            list.Add((name, ProxyEnv(name)));

        return list;
    }

    private static string ProxyEnv(string name) =>
        (Environment.GetEnvironmentVariable(name)
            ?? Environment.GetEnvironmentVariable(name.ToLowerInvariant())
            ?? "").Trim();

    /// <summary>只在本机回环上监听的端口。从 /proc/net/tcp 与 tcp6 的 LISTEN 行里取。</summary>
    public static IReadOnlyList<int> ReadLoopbackPorts()
    {
        var ports = new SortedSet<int>();
        ParseListenPorts("/proc/net/tcp", ipv6: false, ports);
        ParseListenPorts("/proc/net/tcp6", ipv6: true, ports);
        return ports.ToList();
    }

    private static void ParseListenPorts(string path, bool ipv6, SortedSet<int> ports)
    {
        var lines = ReadTextFile(path).Split('\n');
        // 第一行是表头。
        for (var i = 1; i < lines.Length; i++)
        {
            var parts = lines[i].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4 || parts[3] != "0A")
                continue;

            var local = parts[1];
            var colon = local.LastIndexOf(':');
            if (colon <= 0)
                continue;

            var address = local[..colon];
            if (!int.TryParse(local[(colon + 1)..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var port))
                continue;

            if (IsLoopbackHex(address, ipv6))
                ports.Add(port);
        }
    }

    private static bool IsLoopbackHex(string address, bool ipv6)
    {
        if (!ipv6)
        {
            // 127.0.0.0/8:小端 32 位值的最低字节就是首段 IP,0x7F = 127。
            return address.Length == 8
                && uint.TryParse(address, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value)
                && (value & 0xFF) == 127;
        }

        if (address.Length != 32)
            return false;

        // ::1
        if (address == "00000000000000000000000001000000")
            return true;

        // ::ffff:127.x.x.x(双栈套接字绑回环时常见):末 8 位按 IPv4 判。
        if (address.StartsWith("00000000000000000000FFFF", StringComparison.OrdinalIgnoreCase))
            return IsLoopbackHex(address[24..], ipv6: false);

        return false;
    }

    // ---- 工具(与 Windows 版同一套规则) ----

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

    private static CommandResult RunTool(string file, params string[] args)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = file,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo);
            if (process is null)
                return CommandResult.Fail($"{file} 启动失败");

            // stderr 先挂异步读,免得输出长时两边管子互相等满。
            var errorTask = process.StandardError.ReadToEndAsync();
            var stdout = process.StandardOutput.ReadToEnd();
            if (!process.WaitForExit(3000))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // 已经退出就不用杀了。
                }

                return CommandResult.Fail($"{file} 超时");
            }

            var stderr = errorTask.GetAwaiter().GetResult();
            return process.ExitCode == 0
                ? new CommandResult(true, stdout)
                : new CommandResult(false, string.IsNullOrWhiteSpace(stderr) ? stdout : stderr);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            // 没装 ip 命令之类:交给调用方走回退路径。
            return CommandResult.Fail(ex.Message);
        }
    }

    private static string ReadTextFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return "";
        }
    }
}
