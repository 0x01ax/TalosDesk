using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TalosDesk.Net;

/// <summary>连接前的只读网络诊断:解析域名并探测 TCP 端口,不建立协议会话。</summary>
public static class NetworkProbe
{
    public const int DefaultTimeoutMs = 3000;
    public const int MinTimeoutMs = 500;
    public const int MaxTimeoutMs = 10000;

    public static Task<NetworkProbeResult> RunAsync(
        string host, int port, int timeoutMs = DefaultTimeoutMs, CancellationToken ct = default) =>
        RunAsync(host, port, timeoutMs, ct, Dns.GetHostAddressesAsync, ConnectTcpAsync);

    public static Task<DnsProbeResult> ResolveAsync(
        string host, int timeoutMs = DefaultTimeoutMs, CancellationToken ct = default,
        AddressFamily? family = null) =>
        ResolveAsync(host, timeoutMs, ct, Dns.GetHostAddressesAsync, family);

    /// <summary>
    /// 只解析 DNS,不探测端口。可注入解析器供确定性测试使用。
    /// <paramref name="family"/> 不为空时只要该地址族的记录 —— 双栈主机上
    /// 同名域名常常同时有 A 和 AAAA,而排查时往往只关心其中一条。
    /// </summary>
    internal static async Task<DnsProbeResult> ResolveAsync(
        string host,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        AddressFamily? family = null)
    {
        var normalizedHost = NormalizeHost(host);
        ArgumentNullException.ThrowIfNull(resolver);

        var timeout = Math.Clamp(timeoutMs, MinTimeoutMs, MaxTimeoutMs);
        var started = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);

        if (IPAddress.TryParse(normalizedHost, out var literalAddress))
        {
            started.Stop();
            if (family is not null && literalAddress!.AddressFamily != family.Value)
            {
                return new DnsProbeResult(
                    normalizedHost, true, Array.Empty<IPAddress>(), DnsProbeStatus.DnsFailed,
                    $"填的是 {FamilyName(literalAddress.AddressFamily)} 地址,但只查 {FamilyName(family.Value)}。",
                    started.ElapsedMilliseconds);
            }

            return new DnsProbeResult(
                normalizedHost, true, new[] { literalAddress! }, DnsProbeStatus.Succeeded,
                null, started.ElapsedMilliseconds);
        }

        IPAddress[] addresses;
        try
        {
            addresses = await resolver(normalizedHost, budget.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            started.Stop();
            return new DnsProbeResult(
                normalizedHost, false, Array.Empty<IPAddress>(), DnsProbeStatus.TimedOut,
                "DNS 解析超时。", started.ElapsedMilliseconds);
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            started.Stop();
            return new DnsProbeResult(
                normalizedHost, false, Array.Empty<IPAddress>(), DnsProbeStatus.DnsFailed,
                $"DNS 解析失败:{ex.Message}", started.ElapsedMilliseconds);
        }

        addresses = addresses.Distinct(IPAddressComparer.Instance).ToArray();
        if (family is not null)
            addresses = addresses.Where(a => a.AddressFamily == family.Value).ToArray();

        if (addresses.Length == 0)
        {
            started.Stop();
            return new DnsProbeResult(
                normalizedHost, false, Array.Empty<IPAddress>(), DnsProbeStatus.DnsFailed,
                family is null ? "DNS 解析没有返回地址。" : $"这个域名没有 {FamilyName(family.Value)} 记录。",
                started.ElapsedMilliseconds);
        }

        started.Stop();
        return new DnsProbeResult(
            normalizedHost, false, addresses, DnsProbeStatus.Succeeded,
            null, started.ElapsedMilliseconds);
    }

    /// <summary>
    /// 可注入解析器与连接器的测试入口。生产调用只走上面的重载,
    /// 避免为了单测把真实 DNS/网络行为散落到各层。
    /// </summary>
    internal static async Task<NetworkProbeResult> RunAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        Func<IPAddress, int, CancellationToken, Task> connector)
    {
        var normalizedHost = NormalizeHost(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口要是 1-65535 之间的数字。");
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(connector);

        var timeout = Math.Clamp(timeoutMs, MinTimeoutMs, MaxTimeoutMs);
        var started = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);

        IPAddress[] addresses;
        var isIpLiteral = IPAddress.TryParse(normalizedHost, out var literalAddress);
        if (isIpLiteral)
        {
            addresses = new[] { literalAddress! };
        }
        else
        {
            try
            {
                addresses = await resolver(normalizedHost, budget.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                return Failure(normalizedHost, port, false, NetworkProbeStatus.TimedOut,
                    "DNS 解析超时。", started, Array.Empty<NetworkProbeAddressResult>());
            }
            catch (Exception ex) when (ex is SocketException or ArgumentException)
            {
                return Failure(normalizedHost, port, false, NetworkProbeStatus.DnsFailed,
                    $"DNS 解析失败:{ex.Message}", started, Array.Empty<NetworkProbeAddressResult>());
            }

            addresses = addresses
                .Distinct(IPAddressComparer.Instance)
                .ToArray();
            if (addresses.Length == 0)
            {
                return Failure(normalizedHost, port, false, NetworkProbeStatus.DnsFailed,
                    "DNS 解析没有返回地址。", started, Array.Empty<NetworkProbeAddressResult>());
            }
        }

        var attempts = new List<NetworkProbeAddressResult>();
        foreach (var address in addresses)
        {
            var attemptStarted = Stopwatch.StartNew();
            try
            {
                await connector(address, port, budget.Token).ConfigureAwait(false);
                attemptStarted.Stop();
                attempts.Add(new NetworkProbeAddressResult(
                    address, NetworkProbeStatus.Succeeded, null, attemptStarted.ElapsedMilliseconds));
                started.Stop();
                return new NetworkProbeResult(
                    normalizedHost, port, isIpLiteral, addresses, attempts,
                    address, NetworkProbeStatus.Succeeded, null, started.ElapsedMilliseconds);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                attemptStarted.Stop();
                attempts.Add(new NetworkProbeAddressResult(
                    address, NetworkProbeStatus.TimedOut, "连接超时。", attemptStarted.ElapsedMilliseconds));
                break;
            }
            catch (SocketException ex)
            {
                attemptStarted.Stop();
                var status = Classify(ex.SocketErrorCode);
                attempts.Add(new NetworkProbeAddressResult(
                    address, status, ex.Message, attemptStarted.ElapsedMilliseconds));
                if (budget.IsCancellationRequested)
                    break;
            }
            catch (Exception ex)
            {
                attemptStarted.Stop();
                attempts.Add(new NetworkProbeAddressResult(
                    address, NetworkProbeStatus.Failed, ex.Message, attemptStarted.ElapsedMilliseconds));
                if (budget.IsCancellationRequested)
                    break;
            }
        }

        started.Stop();
        var overall = attempts.Count > 0 && attempts.All(a => a.Status == NetworkProbeStatus.TimedOut)
            ? NetworkProbeStatus.TimedOut
            : attempts.Count > 0 && attempts.All(a => a.Status == NetworkProbeStatus.NetworkUnreachable)
                ? NetworkProbeStatus.NetworkUnreachable
                : attempts.Count > 0 && attempts.All(a => a.Status == NetworkProbeStatus.ConnectionRefused)
                    ? NetworkProbeStatus.ConnectionRefused
                    : NetworkProbeStatus.Failed;

        return new NetworkProbeResult(
            normalizedHost, port, isIpLiteral, addresses, attempts,
            null, overall, overall switch
            {
                NetworkProbeStatus.TimedOut => "TCP 连接超时。",
                NetworkProbeStatus.NetworkUnreachable => "目标网络不可达。",
                NetworkProbeStatus.ConnectionRefused => "目标端口拒绝连接。",
                _ => "TCP 端口探测失败。",
            }, started.ElapsedMilliseconds);
    }

    private static NetworkProbeResult Failure(
        string host, int port, bool isIpLiteral, NetworkProbeStatus status,
        string message, Stopwatch started, IReadOnlyList<NetworkProbeAddressResult> attempts)
    {
        started.Stop();
        return new NetworkProbeResult(
            host, port, isIpLiteral, Array.Empty<IPAddress>(), attempts,
            null, status, message, started.ElapsedMilliseconds);
    }

    private static async Task ConnectTcpAsync(IPAddress address, int port, CancellationToken ct)
    {
        using var client = new TcpClient(address.AddressFamily);
        await client.ConnectAsync(address, port, ct).ConfigureAwait(false);
    }

    private static NetworkProbeStatus Classify(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => NetworkProbeStatus.ConnectionRefused,
        SocketError.TimedOut => NetworkProbeStatus.TimedOut,
        SocketError.NetworkUnreachable or SocketError.HostUnreachable
            => NetworkProbeStatus.NetworkUnreachable,
        _ => NetworkProbeStatus.Failed,
    };

    internal static string NormalizeHost(string host)
    {
        var text = host?.Trim() ?? "";
        if (text.StartsWith('[') && text.EndsWith(']'))
            text = text[1..^1].Trim();
        if (text.Length == 0)
            throw new ArgumentException("主机地址不能为空。", nameof(host));
        if (text.Any(char.IsWhiteSpace) || text.Contains("://", StringComparison.Ordinal)
            || text.Contains('/') || text.Contains('@'))
        {
            throw new ArgumentException("只填主机地址,不要带协议、用户名或路径。", nameof(host));
        }

        return text;
    }

    /// <summary>用户看得懂的地址族名字,和界面上「全部 / 仅 IPv4 / 仅 IPv6」对得上。</summary>
    internal static string FamilyName(AddressFamily family) => family switch
    {
        AddressFamily.InterNetwork => "IPv4(A)",
        AddressFamily.InterNetworkV6 => "IPv6(AAAA)",
        _ => family.ToString(),
    };

    private sealed class IPAddressComparer : IEqualityComparer<IPAddress>
    {
        public static readonly IPAddressComparer Instance = new();

        public bool Equals(IPAddress? x, IPAddress? y) =>
            x is not null && y is not null && x.Equals(y);

        public int GetHashCode(IPAddress obj) => obj.GetHashCode();
    }
}

public enum DnsProbeStatus
{
    Succeeded,
    DnsFailed,
    TimedOut,
}

public sealed record DnsProbeResult(
    string Host,
    bool IsIpLiteral,
    IReadOnlyList<IPAddress> Addresses,
    DnsProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds)
{
    public string Describe()
    {
        var lines = new List<string> { $"目标:{Host}" };
        if (IsIpLiteral)
        {
            lines.Add("DNS:使用 IP 字面量,跳过解析。");
        }
        else if (Status == DnsProbeStatus.Succeeded)
        {
            lines.Add($"DNS:解析成功({string.Join("、", Addresses.Select(a => a.ToString()))}),耗时 {ElapsedMilliseconds} ms。");
        }
        else
        {
            lines.Add($"DNS:{(Status == DnsProbeStatus.TimedOut ? "解析超时" : "解析失败")}。");
            if (!string.IsNullOrWhiteSpace(Error))
                lines.Add($"诊断:{Error}");
        }

        lines.Add("说明:只做 DNS 解析,不连接任何端口。");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>原始输出:问了什么、拿到什么,原样摆出来。</summary>
    public string RawText()
    {
        var lines = new List<string> { $"查询: {Host}" };
        if (IsIpLiteral)
        {
            lines.Add($"地址: {Host} (IP 字面量)");
            lines.Add("DNS: 跳过解析。");
            return string.Join(Environment.NewLine, lines);
        }

        if (Status == DnsProbeStatus.Succeeded)
        {
            foreach (var address in Addresses)
                lines.Add($"地址: {address}");
        }
        else
        {
            lines.Add($"结果: {(Status == DnsProbeStatus.TimedOut ? "解析超时" : "解析失败")}");
            if (!string.IsNullOrWhiteSpace(Error))
                lines.Add($"错误: {Error}");
        }

        lines.Add($"耗时: {ElapsedMilliseconds} ms");
        return string.Join(Environment.NewLine, lines);
    }

    public string Analysis()
    {
        if (IsIpLiteral)
            return "填的是 IP 字面量,没有域名可解析;后面两步直接对着这个地址测。";

        if (Status == DnsProbeStatus.Succeeded)
        {
            return $"解析到 {Addresses.Count} 个地址({string.Join("、", Addresses.Select(a => a.ToString()))})," +
                   $"耗时 {ElapsedMilliseconds} ms。名字能变成地址只说明 DNS 正常,连不连得上还要看端口。";
        }

        return $"名字没能变成地址({(Status == DnsProbeStatus.TimedOut ? "解析超时" : "解析失败")})。" +
               "先核对拼写,再查本机 DNS 设置;这一步不过,后面的端口测试也不会有结果。";
    }

    public string Meta() => IsIpLiteral
        ? $"跳过解析 · {ElapsedMilliseconds} ms"
        : Status == DnsProbeStatus.Succeeded
            ? $"{Addresses.Count} 个地址 · {ElapsedMilliseconds} ms"
            : $"{(Status == DnsProbeStatus.TimedOut ? "解析超时" : "解析失败")} · {ElapsedMilliseconds} ms";

    public ProbeTone Tone() => Status == DnsProbeStatus.Succeeded ? ProbeTone.Ok : ProbeTone.Danger;
}

public enum NetworkProbeStatus
{
    Succeeded,
    DnsFailed,
    ConnectionRefused,
    TimedOut,
    NetworkUnreachable,
    Failed,
}

public sealed record NetworkProbeAddressResult(
    IPAddress Address,
    NetworkProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds);

public sealed record NetworkProbeResult(
    string Host,
    int Port,
    bool IsIpLiteral,
    IReadOnlyList<IPAddress> Addresses,
    IReadOnlyList<NetworkProbeAddressResult> Attempts,
    IPAddress? ConnectedAddress,
    NetworkProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds)
{
    /// <summary>
    /// 经代理时写着代理端点(如「SOCKS5 10.0.0.1:1080」),直连为 null。
    /// 经代理时本机不解析 DNS,地址列表为空,连没连上由代理告诉我们。
    /// </summary>
    public string? Via { get; init; }

    public string Describe()
    {
        var lines = new List<string>
        {
            $"目标:{Host}:{Port}",
            Via is not null
                ? $"经路:{Via}(由代理侧解析域名)"
                : IsIpLiteral
                    ? "DNS:使用 IP 字面量,跳过解析。"
                    : Status == NetworkProbeStatus.DnsFailed
                        ? "DNS:解析失败。"
                        : $"DNS:解析成功({string.Join("、", Addresses.Select(a => a.ToString()))})。",
        };

        if (Status == NetworkProbeStatus.Succeeded && ConnectedAddress is not null)
        {
            lines.Add($"端口:可连接,实际地址 {ConnectedAddress},耗时 {ElapsedMilliseconds} ms。");
        }
        else if (Status == NetworkProbeStatus.Succeeded && Via is not null)
        {
            lines.Add($"端口:经 {Via} 可连接,隧道建立耗时 {ElapsedMilliseconds} ms。");
        }
        else
        {
            if (Status == NetworkProbeStatus.DnsFailed)
            {
                if (!string.IsNullOrWhiteSpace(Error))
                    lines.Add($"诊断:{Error}");
            }
            else
            {
                if (!string.IsNullOrWhiteSpace(Error))
                    lines.Add($"端口:{Error}");
                foreach (var attempt in Attempts)
                {
                    var detail = string.IsNullOrWhiteSpace(attempt.Error) ? "" : $":{attempt.Error}";
                    lines.Add($"  {attempt.Address} — {StatusText(attempt.Status)}{detail}({attempt.ElapsedMilliseconds} ms)");
                }
            }
        }

        lines.Add(Via is null
            ? "说明:这是本机直连 TCP 探测,不代表协议握手或认证成功。"
            : "说明:这是经代理的 TCP 探测,耗时含代理握手;不代表协议握手或认证成功。");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>原始输出:每条地址试了什么、回什么、花了多久。</summary>
    public string RawText()
    {
        var lines = new List<string> { $"目标: {Host}:{Port} (TCP)" };
        if (Via is not null)
            lines.Add($"经路: {Via}");
        else if (IsIpLiteral)
            lines.Add($"地址: {Host} (IP 字面量,跳过 DNS)");
        else if (Addresses.Count > 0)
            lines.Add($"地址: {string.Join("、", Addresses.Select(a => a.ToString()))}");

        if (Status == NetworkProbeStatus.Succeeded && ConnectedAddress is not null)
        {
            lines.Add($"连接 {ConnectedAddress}:{Port} 成功(三次握手完成),耗时 {ElapsedMilliseconds} ms");
            return string.Join(Environment.NewLine, lines);
        }

        if (Status == NetworkProbeStatus.Succeeded)
        {
            lines.Add($"经 {Via} 建立到 {Host}:{Port} 的隧道成功,耗时 {ElapsedMilliseconds} ms");
            return string.Join(Environment.NewLine, lines);
        }

        if (!string.IsNullOrWhiteSpace(Error))
            lines.Add($"结果: {Error}");

        foreach (var attempt in Attempts)
        {
            var detail = string.IsNullOrWhiteSpace(attempt.Error) ? "" : $",{attempt.Error}";
            lines.Add($"连接 {attempt.Address}:{Port} 失败:{StatusText(attempt.Status)}{detail},耗时 {attempt.ElapsedMilliseconds} ms");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string Analysis() => Via is not null && Status == NetworkProbeStatus.Succeeded
        ? $"经代理 {Via} 连到了 {Host}:{Port}:代理出口到目标端口的 TCP 链路是通的。" +
          "耗时包含代理握手,不等于直连 RTT;这条结果也只证明端口可达,能不能登录仍要看协议握手。"
        : Status switch
        {
            NetworkProbeStatus.Succeeded =>
                $"端口可达,握手耗时 {ElapsedMilliseconds} ms。到这里只证明端口有服务在听," +
                "能不能登录还要看协议握手和认证结果。",
            NetworkProbeStatus.ConnectionRefused =>
                Via is not null
                    ? $"代理 {Via} 成功连上了 {Host}:{Port},但目标回了拒绝:这个端口没有服务在监听。"
                    : "收到拒绝(RST):主机在线,但这个端口没有服务在监听,或被策略主动拒绝。先确认服务端端口对不对。",
            NetworkProbeStatus.TimedOut =>
                Via is not null
                    ? $"经代理 {Via} 等不到目标回应:代理到目标的这一段被丢包或过滤了。先用直连模式对照一次,分清是代理出口的问题还是目标的问题。"
                    : "连接没等到回应:可能是防火墙直接丢包,也可能主机不在线。先用 Ping 测试看 ICMP 通不通,再判断是“没开端口”还是“路被挡”。",
            NetworkProbeStatus.NetworkUnreachable =>
                "网络不可达:本机或上游没有到目标的路径,先查网段、网关和路由。",
            NetworkProbeStatus.DnsFailed =>
                $"域名没解析出来:{Error} 端口还没测到就已经失败了。",
            _ => Via is not null ? $"经代理 {Via} 探测失败:{Error}" : $"端口探测失败:{Error}",
        };

    public string Meta() => Via is null
        ? $"{Host}:{Port} · {ElapsedMilliseconds} ms"
        : $"{Host}:{Port} · 经 {Via} · {ElapsedMilliseconds} ms";

    public ProbeTone Tone() => Status switch
    {
        NetworkProbeStatus.Succeeded => ProbeTone.Ok,
        NetworkProbeStatus.TimedOut => ProbeTone.Warn,
        _ => ProbeTone.Danger,
    };

    private static string StatusText(NetworkProbeStatus status) => status switch
    {
        NetworkProbeStatus.Succeeded => "可连接",
        NetworkProbeStatus.DnsFailed => "DNS 失败",
        NetworkProbeStatus.ConnectionRefused => "连接被拒绝",
        NetworkProbeStatus.TimedOut => "超时",
        NetworkProbeStatus.NetworkUnreachable => "网络不可达",
        _ => "失败",
    };
}

/// <summary>结果卡左侧状态点的颜色语义:只是视觉分级,不参与任何判断逻辑。</summary>
public enum ProbeTone
{
    Ok,
    Warn,
    Danger,
}
