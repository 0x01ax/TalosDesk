using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TalosDesk.Net;

/// <summary>
/// ICMP 探测。回显按系统 ping 的样式逐包列出,后面再跟一句人话结论 ——
/// 「先看原始输出,再看分析」是本页的规矩:原始输出是证据,分析只是解读。
///
/// ICMP 通不通只说明路能不能走:端口和登录还得靠 TCP 测试与协议握手。
/// </summary>
public static class PingProbe
{
    public const int DefaultCount = 4;
    public const int PayloadBytes = 32;

    // 和 Windows ping -l 的上限一致:65500 字节 ICMP 载荷 + 28 字节 IP/ICMP 头仍在 65535 以内。
    public const int MaxPayloadBytes = 65500;

    /// <summary>次数上限:再往上就不是探针,是压测了。</summary>
    public const int MaxCount = 9999;

    /// <summary>次数填 0 = 不限次数:一直 ping,直到用户点「取消」。</summary>
    public const int UnlimitedCount = 0;

    /// <summary>一直 ping 时两包之间的间隔:和系统 ping -t 一样每秒一包,不刷屏也不打满链路。</summary>
    public const int UnlimitedIntervalMs = 1000;

    // Windows ping 的载荷是 32 个字母 a,这里照着来,报文长度才对得上。
    private const byte PayloadByte = 0x61;

    /// <param name="payloadBytes">每包载荷字节数,默认和 Windows ping 一样 32。</param>
    /// <param name="progress">逐包回报:填 0 一直 ping 时靠它把每一包即时写进结果卡。</param>
    public static Task<PingProbeResult> RunAsync(
        string host,
        int count = DefaultCount,
        int timeoutMs = NetworkProbe.DefaultTimeoutMs,
        int payloadBytes = PayloadBytes,
        CancellationToken ct = default,
        IProgress<PingSample>? progress = null) =>
        RunAsync(host, count, timeoutMs, ct, Dns.GetHostAddressesAsync,
            (address, timeout, token) => SendPingAsync(address, timeout, payloadBytes, token),
            payloadBytes, progress: progress);

    /// <summary>可注入解析器与发包器:单测不碰真实网络。载荷大小放在最后,默认就是 32。</summary>
    /// <param name="unlimitedInterval">一直 ping 的包间隔;单测传零,免得真等一秒。</param>
    internal static async Task<PingProbeResult> RunAsync(
        string host,
        int count,
        int timeoutMs,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        Func<IPAddress, int, CancellationToken, Task<PingSample>> sampler,
        int payloadBytes = PayloadBytes,
        TimeSpan? unlimitedInterval = null,
        IProgress<PingSample>? progress = null)
    {
        var normalizedHost = NetworkProbe.NormalizeHost(host);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(sampler);

        var unlimited = count == UnlimitedCount;
        if (!unlimited)
            count = Math.Clamp(count, 1, MaxCount);

        var interval = unlimitedInterval ?? TimeSpan.FromMilliseconds(UnlimitedIntervalMs);
        payloadBytes = Math.Clamp(payloadBytes, 0, MaxPayloadBytes);
        var perPacketTimeout = Math.Clamp(timeoutMs, NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs);
        var started = Stopwatch.StartNew();

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // 一直 ping 没有总时长:只有用户点取消才停,别给它设一个跑完的期限。
        if (!unlimited)
            budget.CancelAfter(perPacketTimeout * count + 500);

        DnsProbeResult dns;
        try
        {
            dns = await NetworkProbe
                .ResolveAsync(normalizedHost, perPacketTimeout, budget.Token, resolver)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            started.Stop();
            return Failure(normalizedHost, count, payloadBytes, false, PingProbeStatus.TimedOut, "DNS 解析超时。", started);
        }

        if (dns.Status != DnsProbeStatus.Succeeded || dns.Addresses.Count == 0)
        {
            started.Stop();
            return Failure(
                normalizedHost, count, payloadBytes, dns.IsIpLiteral,
                dns.Status == DnsProbeStatus.TimedOut ? PingProbeStatus.TimedOut : PingProbeStatus.DnsFailed,
                dns.Error ?? "DNS 解析失败。", started);
        }

        // IPv4 优先:双栈主机上先探 v4 更贴近直觉,也是绝大多数内网设备唯一走的那条路。
        var target = dns.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? dns.Addresses[0];

        var samples = new List<PingSample>();
        while (unlimited || samples.Count < count)
        {
            // 一直 ping 按系统 ping 的节奏一秒一包;睡觉期间被取消就直接收尾,
            // 已经收到的包不丢 —— 那正是用户点取消后要看的东西。
            if (unlimited && samples.Count > 0)
            {
                try
                {
                    await Task.Delay(interval, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }

            var token = unlimited ? ct : budget.Token;
            try
            {
                samples.Add(await sampler(target, perPacketTimeout, token).ConfigureAwait(false));
                progress?.Report(samples[^1]);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                if (!unlimited)
                    throw;

                // 一直 ping 的取消是正常收尾,不是失败。
                break;
            }
            catch (OperationCanceledException)
            {
                var timeoutSample = new PingSample(target, IPStatus.TimedOut, 0, 0, payloadBytes, "等待回包超时。");
                samples.Add(timeoutSample);
                progress?.Report(timeoutSample);
                break;
            }
            catch (Exception ex)
            {
                var failed = new PingSample(target, IPStatus.Unknown, 0, 0, payloadBytes, ex.Message);
                samples.Add(failed);
                progress?.Report(failed);
                break;
            }
        }

        started.Stop();

        // 一直 ping 的「次数」就是实际发出去的包数:统计与丢包百分比都得按它算。
        var sent = unlimited ? samples.Count : count;

        var received = samples.Count(s => s.Status == IPStatus.Success);
        var status = received == 0
            ? samples.Any(s => s.Status is IPStatus.DestinationHostUnreachable or IPStatus.DestinationNetworkUnreachable)
                ? PingProbeStatus.Unreachable
                : PingProbeStatus.NoResponse
            : received < samples.Count
                ? PingProbeStatus.PartialLoss
                : PingProbeStatus.Succeeded;

        return new PingProbeResult(
            normalizedHost, sent, payloadBytes, dns.IsIpLiteral, target, samples, status, null,
            started.ElapsedMilliseconds);
    }

    private static PingProbeResult Failure(
        string host, int count, int payloadBytes, bool isIpLiteral, PingProbeStatus status,
        string error, Stopwatch started) =>
        new(host, count, payloadBytes, isIpLiteral, null, Array.Empty<PingSample>(), status, error,
            started.ElapsedMilliseconds);

    private static async Task<PingSample> SendPingAsync(
        IPAddress address, int timeoutMs, int payloadBytes, CancellationToken ct)
    {
        using var ping = new Ping();
        var buffer = new byte[payloadBytes];
        Array.Fill(buffer, PayloadByte);

        // TTL 64 + 不分片:和 Windows ping 默认行为一致,结果才有可比性。
        var options = new PingOptions(64, dontFragment: true);
        PingReply reply;
        try
        {
            reply = await ping
                .SendPingAsync(address, timeoutMs, buffer, options)
                .WaitAsync(ct)
                .ConfigureAwait(false);
        }
        catch (PingException ex)
        {
            return new PingSample(address, IPStatus.Unknown, 0, 0, payloadBytes, ex.InnerException?.Message ?? ex.Message);
        }

        return reply.Status == IPStatus.Success
            ? new PingSample(address, reply.Status, reply.RoundtripTime, reply.Options?.Ttl ?? 0, payloadBytes)
            : new PingSample(address, reply.Status, 0, 0, payloadBytes);
    }

    /// <summary>系统 ping 的开场白:主机名带方括号地址,直接写 IP 就不带。逐包回显也用它。</summary>
    public static string Heading(string host, IPAddress? target, int payloadBytes)
    {
        var address = target?.ToString() ?? host;
        return string.Equals(host, address, StringComparison.OrdinalIgnoreCase)
            ? $"正在 Ping {address} 具有 {payloadBytes} 字节的数据:"
            : $"正在 Ping {host} [{address}] 具有 {payloadBytes} 字节的数据:";
    }

    /// <summary>单包回显:一直 ping 时每回一包就调它拼一行。</summary>
    public static string Describe(PingSample sample) => sample.Status switch
    {
        IPStatus.Success when sample.RoundtripMilliseconds < 1 =>
            $"来自 {sample.Address} 的回复: 字节={sample.Bytes} 时间<1ms TTL={sample.Ttl}",
        IPStatus.Success =>
            $"来自 {sample.Address} 的回复: 字节={sample.Bytes} 时间={sample.RoundtripMilliseconds}ms TTL={sample.Ttl}",
        IPStatus.TimedOut => "请求超时。",
        IPStatus.DestinationHostUnreachable => "无法访问目标主机。",
        IPStatus.DestinationNetworkUnreachable => "无法访问目标网络。",
        IPStatus.TtlExpired => "TTL 在传输中过期。",
        _ => $"失败:{sample.Status}{(string.IsNullOrWhiteSpace(sample.Error) ? "" : $"({sample.Error})")}"
    };
}

public enum PingProbeStatus
{
    Succeeded,
    PartialLoss,
    NoResponse,
    Unreachable,
    DnsFailed,
    TimedOut,
    Failed,
}

/// <summary>单个回包:只有 Success 时时间和 TTL 才有意义。</summary>
public sealed record PingSample(
    IPAddress? Address,
    IPStatus Status,
    long RoundtripMilliseconds,
    int Ttl,
    int Bytes,
    string? Error = null)
{
    public bool IsSuccess => Status == IPStatus.Success;
}

public sealed record PingProbeResult(
    string Host,
    int Count,
    int PayloadBytes,
    bool IsIpLiteral,
    IPAddress? Target,
    IReadOnlyList<PingSample> Samples,
    PingProbeStatus Status,
    string? Error,
    long ElapsedMilliseconds)
{
    public int Received => Samples.Count(s => s.Status == IPStatus.Success);

    public int Lost => Count - Received;

    public long MinRoundtrip => Samples.Where(s => s.Status == IPStatus.Success)
        .Select(s => s.RoundtripMilliseconds).DefaultIfEmpty(0).Min();

    public long MaxRoundtrip => Samples.Where(s => s.Status == IPStatus.Success)
        .Select(s => s.RoundtripMilliseconds).DefaultIfEmpty(0).Max();

    public long AverageRoundtrip => Received == 0
        ? 0
        : (long)Samples.Where(s => s.Status == IPStatus.Success)
            .Average(s => (double)s.RoundtripMilliseconds);

    /// <summary>给结果卡右上角用的一行数字。</summary>
    public string Meta() => Received == 0
        ? $"{Count} 发送 / 0 接收"
        : $"{Count} 发送 / {Received} 接收 · 平均 {AverageRoundtrip} ms";

    /// <summary>原始回显:格式对齐系统 ping,方便和外面对照。</summary>
    public string RawText()
    {
        if (Samples.Count == 0)
        {
            if (Status is PingProbeStatus.DnsFailed or PingProbeStatus.TimedOut)
                return $"Ping 请求找不到主机 {Host}。请检查该名称,然后重试。";

            // 一直 ping 刚开跑就被取消:一个包也没发出去。
            return string.IsNullOrWhiteSpace(Error)
                ? $"Ping {Host} 还没有发出数据包。"
                : $"Ping {Host} 失败:{Error}";
        }

        var target = Target?.ToString() ?? Host;
        var heading = PingProbe.Heading(Host, Target, PayloadBytes);

        var lines = new List<string> { heading };
        foreach (var sample in Samples)
            lines.Add(PingProbe.Describe(sample));

        if (Received > 0)
        {
            lines.Add("");
            lines.Add($"{target} 的 Ping 统计信息:");
            lines.Add($"    数据包: 已发送 = {Count},已接收 = {Received},丢失 = {Lost} ({Lost * 100 / Count}% 丢失)");
            lines.Add("往返行程的估计时间(以毫秒为单位):");
            lines.Add($"    最短 = {MinRoundtrip}ms,最长 = {MaxRoundtrip}ms,平均 = {AverageRoundtrip}ms");
        }

        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>人话结论:原始输出已经摆在上面的前提下,这里只说该怎么理解。</summary>
    public string Analysis() => Status switch
    {
        PingProbeStatus.Succeeded =>
            $"ICMP 通:{Count} 个包全部回来,平均 {AverageRoundtrip} ms、抖动 {MaxRoundtrip - MinRoundtrip} ms。" +
            "这一步只证明路能走通;端口开没开、能不能登录,还得看 TCP 测试和协议握手。",
        PingProbeStatus.PartialLoss =>
            $"有丢包:{Count} 个包里丢了 {Lost} 个({Lost * 100 / Count}%),平均 {AverageRoundtrip} ms。" +
            "链路不稳,或者中间设备对 ICMP 限速;远端连接可能时好时坏,重连频繁时优先怀疑这里。",
        PingProbeStatus.NoResponse =>
            $"{Count} 个包全部没有回音。常见原因是对方或路径上的设备屏蔽了 ICMP,也可能主机不在线 ——" +
            "先别下“不通”的结论,换 TCP 测试看端口有没有响应。",
        PingProbeStatus.Unreachable =>
            "回包里明确说目标主机/网络不可达:本机或上游没有到目标的路径,先查网段、网关和路由。",
        PingProbeStatus.DnsFailed =>
            $"主机名没能解析成地址:{Error} 域名问题与端口无关,先核对拼写和本机 DNS 设置。",
        PingProbeStatus.TimedOut =>
            "解析阶段就超时了,通常是 DNS 服务器没有响应;可先直接填 IP 绕过解析。",
        _ => $"探测没能完成:{Error}",
    };

    public ProbeTone Tone() => Status switch
    {
        PingProbeStatus.Succeeded => ProbeTone.Ok,
        PingProbeStatus.PartialLoss or PingProbeStatus.NoResponse => ProbeTone.Warn,
        _ => ProbeTone.Danger,
    };
}
