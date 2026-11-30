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
    public static Task<UdpProbeResult> RunAsync(
        string host, int port, int timeoutMs = NetworkProbe.DefaultTimeoutMs,
        CancellationToken ct = default) =>
        RunAsync(host, port, timeoutMs, ct, Dns.GetHostAddressesAsync, SendUdpAsync);

    /// <summary>可注入解析器与发送器,覆盖有回复、无回复、拒绝和取消等分支。</summary>
    internal static async Task<UdpProbeResult> RunAsync(
        string host,
        int port,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        Func<IPAddress, int, CancellationToken, Task<UdpProbeReply>> sender)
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
            return Failure(normalizedHost, port, false, UdpProbeStatus.TimedOut,
                "DNS 解析超时。", started, Array.Empty<UdpProbeAddressResult>());
        }

        if (dns.Status != DnsProbeStatus.Succeeded)
        {
            return Failure(normalizedHost, port, dns.IsIpLiteral,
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
                        normalizedHost, port, dns.IsIpLiteral, dns.Addresses, attempts,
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
            normalizedHost, port, dns.IsIpLiteral, dns.Addresses, attempts,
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
        string host, int port, bool isIpLiteral, UdpProbeStatus status,
        string? message, Stopwatch started, IReadOnlyList<UdpProbeAddressResult> attempts)
    {
        started.Stop();
        return new UdpProbeResult(
            host, port, isIpLiteral, Array.Empty<IPAddress>(), attempts,
            null, null, status, message, started.ElapsedMilliseconds);
    }

    private static async Task<UdpProbeReply> SendUdpAsync(
        IPAddress address, int port, CancellationToken ct)
    {
        using var client = new UdpClient(address.AddressFamily);
        client.Connect(address, port);

        // 空报文是合法的 UDP 探测载荷,不会假设目标运行哪种应用层协议。
        var payload = Array.Empty<byte>();
        await client.SendAsync(payload, payload.Length).WaitAsync(ct).ConfigureAwait(false);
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
    bool IsIpLiteral,
    IReadOnlyList<IPAddress> Addresses,
    IReadOnlyList<UdpProbeAddressResult> Attempts,
    IPAddress? RepliedAddress,
    int? ResponseBytes,
    UdpProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds)
{
    public string Describe()
    {
        var lines = new List<string> { $"目标:{Host}:{Port} (UDP)" };
        if (IsIpLiteral)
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
            lines.Add($"UDP:收到来自 {RepliedAddress} 的回复,响应 {ResponseBytes ?? 0} 字节,耗时 {ElapsedMilliseconds} ms。");
        }
        else if (Status == UdpProbeStatus.NoResponse)
        {
            lines.Add("UDP:未收到回复(不确定)。端口可能开放但不响应,也可能被防火墙过滤。");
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

        lines.Add("说明:UDP 无连接,本测试只发送空探测报文;无回复不能证明端口关闭。");
        return string.Join(Environment.NewLine, lines);
    }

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
