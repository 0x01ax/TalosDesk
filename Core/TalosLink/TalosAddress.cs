using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace TalosDesk.TalosLink;

/// <summary>
/// TalosLink 地址解析:IP 或域名,可带 :端口(缺省 36971)。
/// 客户端可直连公网地址(共享方需显式允许外网);留空时仍走局域网发现。
/// </summary>
public static class TalosAddress
{
    public const int DefaultPort = TalosServer.DefaultPort;

    /// <summary>把 "192.168.1.5"、"home.example.com:36971"、"[fd00::1]:36971" 拆成主机与端口。</summary>
    public static bool TryParse(string? text, out string host, out int port)
    {
        host = "";
        port = DefaultPort;
        var value = text?.Trim() ?? "";
        if (value.Length == 0 || value.Any(char.IsWhiteSpace))
            return false;

        if (value.StartsWith('['))
        {
            var end = value.IndexOf(']');
            if (end <= 1)
                return false;
            var inner = value[1..end];
            var rest = value[(end + 1)..];
            if (!IPAddress.TryParse(inner, out var ip)
                || ip.AddressFamily != AddressFamily.InterNetworkV6
                || IsUnspecified(ip))
                return false;
            if (rest.Length > 0 && (rest[0] != ':' || !TryPort(rest[1..], out port)))
                return false;
            host = inner;
            return true;
        }

        var colon = value.IndexOf(':');
        if (colon < 0)
        {
            if (!IPAddress.TryParse(value, out var ip))
            {
                if (!IsHostName(value))
                    return false;
                host = value;
                return true;
            }
            if (IsUnspecified(ip))
                return false;
            host = value;
            return true;
        }

        var hostPart = value[..colon];
        var restPart = value[(colon + 1)..];
        if (hostPart.Contains(':') || restPart.Contains(':'))
        {
            // 未加方括号的裸 IPv6 只接受不带端口的完整写法。
            if (!IPAddress.TryParse(value, out var bare)
                || bare.AddressFamily != AddressFamily.InterNetworkV6
                || IsUnspecified(bare))
                return false;
            host = value;
            return true;
        }

        if (IPAddress.TryParse(hostPart, out var literal))
        {
            if (IsUnspecified(literal))
                return false;
        }
        else if (!IsHostName(hostPart))
            return false;

        if (!TryPort(restPart, out port))
            return false;
        host = hostPart;
        return true;
    }

    /// <summary>解析 IP 或域名到可连接的端点;DNS 优先取 IPv4。</summary>
    public static async Task<IPEndPoint> ResolveAsync(string? text, CancellationToken token)
    {
        if (!TryParse(text, out var host, out var port))
            throw new ArgumentException("请输入有效的地址");
        if (IPAddress.TryParse(host, out var literal))
            return new IPEndPoint(literal, port);

        IPAddress[] addresses;
        try
        {
            addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            throw new InvalidOperationException("DNS 解析失败");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new InvalidOperationException("DNS 解析失败");
        }

        var address = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetworkV6);
        if (address is null)
            throw new InvalidOperationException("DNS 解析失败");
        return new IPEndPoint(address, port);
    }

    /// <summary>拼出可复制/展示的 endpoint,IPv6 自动加方括号。</summary>
    public static string FormatHost(string host, int port) =>
        IPAddress.TryParse(host, out var ip) && ip.AddressFamily == AddressFamily.InterNetworkV6
            ? $"[{host}]:{port}"
            : $"{host}:{port}";

    private static bool IsUnspecified(IPAddress address) =>
        address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any);

    private static bool TryPort(string text, out int port)
    {
        port = 0;
        return int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }

    private static bool IsHostName(string text)
    {
        if (text.Length is 0 or > 253)
            return false;
        var allNumeric = true;
        foreach (var label in text.Split('.'))
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return false;
            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                    return false;
                if (!char.IsAsciiDigit(ch))
                    allNumeric = false;
            }
        }
        // 全数字的标签只可能是写错的 IP,不当域名放行。
        return !allNumeric;
    }
}
