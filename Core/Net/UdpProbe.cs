using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TalosDesk.Net;

/// <summary>
/// UDP 响应探测:发送一个空探测报文并等待回复。
/// UDP 没有连接握手,「无回复」只能说明这次没收到响应,不能证明端口关闭。
/// </summary>
public static class UdpProbe
{
    /// <param name="payload">探测报文内容,不给就发空报文(合法的 UDP 探测载荷)。</param>
    public static Task<UdpProbeResult> RunAsync(
        string host, int port, int timeoutMs = NetworkProbe.DefaultTimeoutMs,
        byte[]? payload = null, CancellationToken ct = default) =>
        RunAsync(host, port, timeoutMs, ct, Dns.GetHostAddressesAsync,
            (address, targetPort, token) => SendUdpAsync(address, targetPort, payload, token),
            payload?.Length ?? 0);

    /// <summary>可注入解析器与发送器,覆盖有回复、无回复、拒绝和取消等分支。载荷长度放在最后。</summary>
    internal static async Task<UdpProbeResult> RunAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        Func<IPAddress, int, CancellationToken, Task<UdpProbeReply>> sender,
        int payloadBytes = 0)
    {
        var normalizedHost = NetworkProbe.NormalizeHost(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口要是 1-65535 之间的数字。");
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(sender);

        var timeout = Math.Clamp(timeoutMs, NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs);
        var started = Stopwatch.StartNew();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(timeout);

        DnsProbeResult dns;
        try
        {
            dns = await NetworkProbe.ResolveAsync(normalizedHost, timeout, budget.Token, resolver)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return Failure(normalizedHost, port, payloadBytes, false, UdpProbeStatus.TimedOut,
                "DNS 解析超时。", started, Array.Empty<UdpProbeAddressResult>());
        }

        if (dns.Status != DnsProbeStatus.Succeeded)
        {
            return Failure(normalizedHost, port, payloadBytes, dns.IsIpLiteral,
                dns.Status == DnsProbeStatus.TimedOut ? UdpProbeStatus.TimedOut : UdpProbeStatus.DnsFailed,
                dns.Error, started, Array.Empty<UdpProbeAddressResult>());
        }

        var attempts = new List<UdpProbeAddressResult>();
        foreach (var address in dns.Addresses)
        {
            var attemptStarted = Stopwatch.StartNew();
            try
            {
                var reply = await sender(address, port, budget.Token).ConfigureAwait(false);
                attemptStarted.Stop();
                attempts.Add(new UdpProbeAddressResult(
                    address, reply.Status, reply.ResponseBytes, reply.Error,
                    attemptStarted.ElapsedMilliseconds));

                if (reply.Status == UdpProbeStatus.Replied)
                {
                    started.Stop();
                    return new UdpProbeResult(
                        normalizedHost, port, payloadBytes, dns.IsIpLiteral, dns.Addresses, attempts,
                        address, reply.ResponseBytes, UdpProbeStatus.Replied, null,
                        started.ElapsedMilliseconds);
                }

                if (budget.IsCancellationRequested)
                    break;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                attemptStarted.Stop();
                attempts.Add(new UdpProbeAddressResult(
                    address, UdpProbeStatus.NoResponse, null, "等待 UDP 回复超时。",
                    attemptStarted.ElapsedMilliseconds));
                break;
            }
            catch (SocketException ex)
            {
                attemptStarted.Stop();
                var status = Classify(ex.SocketErrorCode);
                attempts.Add(new UdpProbeAddressResult(
                    address, status, null, ex.Message, attemptStarted.ElapsedMilliseconds));
                if (budget.IsCancellationRequested)
                    break;
            }
            catch (Exception ex)
            {
                attemptStarted.Stop();
                attempts.Add(new UdpProbeAddressResult(
                    address, UdpProbeStatus.Failed, null, ex.Message,
                    attemptStarted.ElapsedMilliseconds));
                if (budget.IsCancellationRequested)
                    break;
            }
        }

        started.Stop();
        var overall = OverallStatus(attempts);
        return new UdpProbeResult(
            normalizedHost, port, payloadBytes, dns.IsIpLiteral, dns.Addresses, attempts,
            null, null, overall, overall switch
            {
                UdpProbeStatus.ConnectionRefused => "目标端口拒绝 UDP(收到目标不可达)。",
                UdpProbeStatus.NetworkUnreachable => "目标网络不可达。",
                UdpProbeStatus.TimedOut => "UDP 探测超时。",
                UdpProbeStatus.NoResponse => "未收到 UDP 回复,结果不确定。",
                _ => "UDP 探测失败。",
            }, started.ElapsedMilliseconds);
    }

    private static UdpProbeResult Failure(
        string host, int port, int payloadBytes, bool isIpLiteral, UdpProbeStatus status,
        string? message, Stopwatch started, IReadOnlyList<UdpProbeAddressResult> attempts)
    {
        started.Stop();
        return new UdpProbeResult(
            host, port, payloadBytes, isIpLiteral, Array.Empty<IPAddress>(), attempts,
            null, null, status, message, started.ElapsedMilliseconds);
    }

    private static async Task<UdpProbeReply> SendUdpAsync(
        IPAddress address, int port, byte[]? payload, CancellationToken ct)
    {
        using var client = new UdpClient(address.AddressFamily);
        client.Connect(address, port);

        // 空报文也是合法的 UDP 探测载荷;填了内容就原样发出去。
        var datagram = payload ?? Array.Empty<byte>();
        await client.SendAsync(datagram, datagram.Length).WaitAsync(ct).ConfigureAwait(false);
        var response = await client.ReceiveAsync().WaitAsync(ct).ConfigureAwait(false);
        return new UdpProbeReply(UdpProbeStatus.Replied, response.Buffer.Length, null);
    }

    private static UdpProbeStatus OverallStatus(IReadOnlyList<UdpProbeAddressResult> attempts)
    {
        if (attempts.Count == 0)
            return UdpProbeStatus.Failed;
        if (attempts.All(a => a.Status == UdpProbeStatus.ConnectionRefused))
            return UdpProbeStatus.ConnectionRefused;
        if (attempts.All(a => a.Status == UdpProbeStatus.NetworkUnreachable))
            return UdpProbeStatus.NetworkUnreachable;
        if (attempts.All(a => a.Status == UdpProbeStatus.TimedOut))
            return UdpProbeStatus.TimedOut;
        if (attempts.Any(a => a.Status is UdpProbeStatus.NoResponse or UdpProbeStatus.TimedOut))
            return UdpProbeStatus.NoResponse;
        return UdpProbeStatus.Failed;
    }

    private static UdpProbeStatus Classify(SocketError error) => error switch
    {
        SocketError.ConnectionRefused => UdpProbeStatus.ConnectionRefused,
        SocketError.TimedOut => UdpProbeStatus.TimedOut,
        SocketError.NetworkUnreachable or SocketError.HostUnreachable => UdpProbeStatus.NetworkUnreachable,
        _ => UdpProbeStatus.Failed,
    };
}

public enum UdpProbeStatus
{
    Replied,
    ConnectionRefused,
    NoResponse,
    NetworkUnreachable,
    DnsFailed,
    TimedOut,
    Failed,
}

internal sealed record UdpProbeReply(UdpProbeStatus Status, int? ResponseBytes, string? Error);

public sealed record UdpProbeAddressResult(
    IPAddress Address,
    UdpProbeStatus Status,
    int? ResponseBytes,
    string? Error,
    long ElapsedMilliseconds);

public sealed record UdpProbeResult(
    string Host,
    int Port,
    int PayloadBytes,
    bool IsIpLiteral,
    IReadOnlyList<IPAddress> Addresses,
    IReadOnlyList<UdpProbeAddressResult> Attempts,
    IPAddress? RepliedAddress,
    int? ResponseBytes,
    UdpProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds)
{
    /// <summary>
    /// 经代理时写着「SOCKS5 10.0.0.1:1080」,直连为 null。
    /// 经代理时本机不解析 DNS(域名交给代理解析),地址列表为空。
    /// </summary>
    public string? Via { get; init; }

    public string Describe()
    {
        var lines = new List<string> { $"目标:{Host}:{Port} (UDP)" };
        if (Via is not null)
        {
            lines.Add($"经路:{Via}(UDP 经 SOCKS5 中继,域名由代理侧解析)");
        }
        else if (IsIpLiteral)
        {
            lines.Add("DNS:使用 IP 字面量,跳过解析。");
        }
        else if (Status is UdpProbeStatus.DnsFailed or UdpProbeStatus.TimedOut)
        {
            lines.Add($"DNS:{(Status == UdpProbeStatus.TimedOut ? "解析超时" : "解析失败")}。");
        }
        else
        {
            lines.Add($"DNS:解析成功({string.Join("、", Addresses.Select(a => a.ToString()))})。");
        }

        if (Status == UdpProbeStatus.Replied && RepliedAddress is not null)
        {
            lines.Add(Via is null
                ? $"UDP:收到来自 {RepliedAddress} 的回复,响应 {ResponseBytes ?? 0} 字节,耗时 {ElapsedMilliseconds} ms。"
                : $"UDP:经 {Via} 收到来自 {RepliedAddress} 的回复,响应 {ResponseBytes ?? 0} 字节,耗时 {ElapsedMilliseconds} ms。");
        }
        else if (Status == UdpProbeStatus.NoResponse)
        {
            lines.Add(Via is null
                ? "UDP:未收到回复(不确定)。端口可能开放但不响应,也可能被防火墙过滤。"
                : "UDP:经代理未收到回复(不确定)。可能是代理没回、目标不响应,或链路上被过滤。");
        }
        else if (Status == UdpProbeStatus.ConnectionRefused)
        {
            lines.Add("UDP:目标端口拒绝探测(收到 ICMP 目标不可达)。");
        }
        else if (Status == UdpProbeStatus.NetworkUnreachable)
        {
            lines.Add("UDP:目标网络不可达。");
        }
        else if (Status == UdpProbeStatus.TimedOut && Attempts.Count > 0)
        {
            lines.Add("UDP:探测超时。");
        }
        else if (Status == UdpProbeStatus.DnsFailed)
        {
            if (!string.IsNullOrWhiteSpace(Error))
                lines.Add($"诊断:{Error}");
        }
        else if (!string.IsNullOrWhiteSpace(Error))
        {
            lines.Add($"诊断:{Error}");
        }

        if (Status is not (UdpProbeStatus.Replied or UdpProbeStatus.DnsFailed))
        {
            foreach (var attempt in Attempts)
            {
                var detail = string.IsNullOrWhiteSpace(attempt.Error) ? "" : $":{attempt.Error}";
                lines.Add($"  {attempt.Address} — {StatusText(attempt.Status)}{detail}({attempt.ElapsedMilliseconds} ms)");
            }
        }

        lines.Add("说明:UDP 无连接,本测试只发送探测报文;无回复不能证明端口关闭。");
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>原始输出:发了什么、等到什么、花了多久。</summary>
    public string RawText()
    {
        var lines = new List<string> { $"目标: {Host}:{Port} (UDP)" };
        if (Via is not null)
            lines.Add($"经路: {Via}");
        else if (IsIpLiteral)
            lines.Add($"地址: {Host} (IP 字面量,跳过 DNS)");
        else if (Addresses.Count > 0)
            lines.Add($"地址: {string.Join("、", Addresses.Select(a => a.ToString()))}");

        if (Status == UdpProbeStatus.Replied && RepliedAddress is not null)
        {
            lines.Add(Via is null
                ? $"发送 {PayloadBytes} 字节探测报文 → 收到来自 {RepliedAddress} 的 {ResponseBytes ?? 0} 字节回复,耗时 {ElapsedMilliseconds} ms"
                : $"经 {Via} 发送 {PayloadBytes} 字节探测报文 → 收到来自 {RepliedAddress} 的 {ResponseBytes ?? 0} 字节回复,耗时 {ElapsedMilliseconds} ms");
            return string.Join(Environment.NewLine, lines);
        }

        if (!string.IsNullOrWhiteSpace(Error))
            lines.Add($"结果: {Error}");

        foreach (var attempt in Attempts)
        {
            var detail = string.IsNullOrWhiteSpace(attempt.Error) ? "" : $",{attempt.Error}";
            lines.Add($"发送 {PayloadBytes} 字节探测报文到 {attempt.Address}:{Port} → {StatusText(attempt.Status)}{detail},耗时 {attempt.ElapsedMilliseconds} ms");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string Analysis() => Via is not null
        ? Status switch
        {
            UdpProbeStatus.Replied =>
                $"经代理 {Via} 收到了 {ResponseBytes ?? 0} 字节回复:代理到目标的 UDP 双向都通。" +
                "耗时包含代理握手与中继,不等于直连 RTT。",
            UdpProbeStatus.NoResponse =>
                $"经代理 {Via} 没等到回复。UDP 无握手,可能是目标不响应、代理没转发,或回程被过滤。" +
                "先用直连模式对照:直连也不回,才说明端口真的不应答。",
            _ => $"经代理 {Via} 的 UDP 探测失败:{Error}",
        }
        : Status switch
        {
            UdpProbeStatus.Replied =>
                $"收到 {ResponseBytes ?? 0} 字节回复:这个 UDP 端口有服务在监听并愿意应答,链路双向通。",
            UdpProbeStatus.NoResponse =>
                "没有回复。UDP 无握手,既不等于端口关闭,也不等于服务异常:可能是端口没开、被防火墙过滤,或服务不应答这种探测报文。要确认只能发对业务报文或用 TCP 对照。",
            UdpProbeStatus.ConnectionRefused =>
                "收到 ICMP 端口不可达:这个端口当前确实没有服务。",
            UdpProbeStatus.NetworkUnreachable =>
                "网络不可达:本机或上游没有到目标的路径,先查路由。",
            UdpProbeStatus.DnsFailed =>
                $"域名没解析出来:{Error} 探测报文根本没发出去。",
            UdpProbeStatus.TimedOut =>
                "探测整体超时:目标可能在丢包,也可能回包在回程被拦。",
            _ => $"UDP 探测失败:{Error}",
        };

    public string Meta() => Via is not null
        ? $"{Host}:{Port} · 经 {Via} · {ElapsedMilliseconds} ms"
        : Status switch
        {
            UdpProbeStatus.Replied => $"{ResponseBytes ?? 0} 字节回复 · {ElapsedMilliseconds} ms",
            UdpProbeStatus.NoResponse => $"无回复 · {ElapsedMilliseconds} ms",
            _ => $"{Host}:{Port} · {ElapsedMilliseconds} ms",
        };

    public ProbeTone Tone() => Status switch
    {
        UdpProbeStatus.Replied => ProbeTone.Ok,
        UdpProbeStatus.NoResponse or UdpProbeStatus.TimedOut => ProbeTone.Warn,
        _ => ProbeTone.Danger,
    };

    private static string StatusText(UdpProbeStatus status) => status switch
    {
        UdpProbeStatus.Replied => "有回复",
        UdpProbeStatus.ConnectionRefused => "端口拒绝",
        UdpProbeStatus.NoResponse => "无回复(不确定)",
        UdpProbeStatus.NetworkUnreachable => "网络不可达",
        UdpProbeStatus.DnsFailed => "DNS 失败",
        UdpProbeStatus.TimedOut => "超时",
        _ => "失败",
    };
}
