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
        string host, int timeoutMs = DefaultTimeoutMs, CancellationToken ct = default) =>
        ResolveAsync(host, timeoutMs, ct, Dns.GetHostAddressesAsync);

    /// <summary>只解析 DNS,不探测端口。可注入解析器供确定性测试使用。</summary>
    internal static async Task<DnsProbeResult> ResolveAsync(
        string host,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver)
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
        if (addresses.Length == 0)
        {
            started.Stop();
            return new DnsProbeResult(
                normalizedHost, false, Array.Empty<IPAddress>(), DnsProbeStatus.DnsFailed,
                "DNS 解析没有返回地址。", started.ElapsedMilliseconds);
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
    public string Describe()
    {
        var lines = new List<string>
        {
            $"目标:{Host}:{Port}",
            IsIpLiteral
                ? "DNS:使用 IP 字面量,跳过解析。"
                : Status == NetworkProbeStatus.DnsFailed
                    ? "DNS:解析失败。"
                    : $"DNS:解析成功({string.Join("、", Addresses.Select(a => a.ToString()))})。",
        };

        if (Status == NetworkProbeStatus.Succeeded && ConnectedAddress is not null)
        {
            lines.Add($"端口:可连接,实际地址 {ConnectedAddress},耗时 {ElapsedMilliseconds} ms。");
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

        lines.Add("说明:这是本机直连 TCP 探测,不代表协议握手或认证成功。");
        return string.Join(Environment.NewLine, lines);
    }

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
