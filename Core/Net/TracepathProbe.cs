using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TalosDesk.Net;

/// <summary>
/// 路径探测(tracepath):逐跳抬高 TTL,拿回每一跳的路由器地址与往返时间;
/// 到达目的地后再用「不分片 + 放大包」二分出路径 MTU。
///
/// 和 Linux tracepath 有两处骨子里的差别,界面文案必须如实说,不能装作一样:
/// 1. TtlExpired 回包的 RoundtripTime 恒为 0,所以每跳耗时是外面用 Stopwatch 量的,
///    和 ping.exe 的数字可能差 1ms 上下。
/// 2. PacketTooBig 不带源地址,所以只能得出「到目的地的路径 MTU」,定位不到是哪一跳变小。
///
/// 另外实测过:有的网络第一跳不回 TTL 过期,沉默跳必须如实显示成 *,不能算失败。
/// </summary>
public static class TracepathProbe
{
    public const int DefaultMaxHops = 20;
    public const int MinMaxHops = 1;
    public const int MaxMaxHops = 30;
    public const int DefaultHopTimeoutMs = 1000;
    public const int MinHopTimeoutMs = 300;
    public const int MaxHopTimeoutMs = 5000;

    /// <summary>每跳探测载荷:和 ping 默认一致,小包不会被 MTU 干扰。</summary>
    public const int PayloadBytes = 32;

    /// <summary>MTU 二分上界:1500 MTU 减去 20 字节 IP 头 + 8 字节 ICMP 头。</summary>
    public const int MaxPayloadBytes = 1472;
    public const int MinPayloadBytes = 32;

    /// <summary>
    /// 二分最多探几次,防止某条链路一直回怪状态时把页面拖住。
    /// 32..1472 的宽度要 ceil(log2 1440) = 11 次才能分完,再加封顶与基线两次探测共 13,
    /// 留一次余量;预算不够时宁可报「没测出来」也不四舍五入一个假 MTU。
    /// </summary>
    private const int MaxMtuProbes = 14;

    private const byte PayloadByte = 0x61;
    private const int MtuProbeTtl = 64;

    /// <param name="onHop">每探到一跳就回报一次,界面可以边探边显示。</param>
    public static Task<TracepathResult> RunAsync(
        string host,
        int maxHops = DefaultMaxHops,
        int hopTimeoutMs = DefaultHopTimeoutMs,
        bool probePathMtu = true,
        CancellationToken ct = default,
        IProgress<TraceHop>? onHop = null) =>
        RunAsync(host, maxHops, hopTimeoutMs, probePathMtu, ct, Dns.GetHostAddressesAsync,
            SendAsync, onHop);

    /// <summary>可注入解析器与发包器:单测不碰真实网络;参数顺序与生产入口一致。</summary>
    internal static async Task<TracepathResult> RunAsync(
        string host,
        int maxHops,
        int hopTimeoutMs,
        bool probePathMtu,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>> resolver,
        Func<IPAddress, int, int, int, CancellationToken, Task<TraceSample>> sampler,
        IProgress<TraceHop>? onHop)
    {
        var normalizedHost = NetworkProbe.NormalizeHost(host);
        ArgumentNullException.ThrowIfNull(resolver);
        ArgumentNullException.ThrowIfNull(sampler);

        maxHops = Math.Clamp(maxHops, MinMaxHops, MaxMaxHops);
        hopTimeoutMs = Math.Clamp(hopTimeoutMs, MinHopTimeoutMs, MaxHopTimeoutMs);

        var started = Stopwatch.StartNew();

        DnsProbeResult dns;
        try
        {
            dns = await NetworkProbe
                .ResolveAsync(normalizedHost, Math.Max(hopTimeoutMs, NetworkProbe.DefaultTimeoutMs),
                    ct, resolver)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }

        if (dns.Status != DnsProbeStatus.Succeeded || dns.Addresses.Count == 0)
        {
            started.Stop();
            return new TracepathResult(
                normalizedHost, null, dns.IsIpLiteral, Array.Empty<TraceHop>(),
                dns.Status == DnsProbeStatus.TimedOut ? TracepathStatus.TimedOut : TracepathStatus.DnsFailed,
                dns.Error ?? "DNS 解析失败。", null, 0, started.ElapsedMilliseconds,
                maxHops, hopTimeoutMs, probePathMtu);
        }

        // IPv4 优先:双栈主机上先探 v4,和 Ping 页的选择保持一致,结果才可比。
        var target = dns.Addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
                     ?? dns.Addresses[0];

        var hops = new List<TraceHop>();
        var reached = false;
        var stopped = false;
        string? stopError = null;
        TracepathStatus status = TracepathStatus.Incomplete;

        for (var ttl = 1; ttl <= maxHops; ttl++)
        {
            ct.ThrowIfCancellationRequested();

            TraceSample sample;
            try
            {
                sample = await sampler(target, ttl, PayloadBytes, hopTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                sample = new TraceSample(IPStatus.Unknown, null, 0, ex.Message);
            }

            TraceHop hop;
            switch (sample.Status)
            {
                case IPStatus.Success:
                    hop = new TraceHop(ttl, sample.Address ?? target, sample.ElapsedMilliseconds,
                        TraceHopKind.Destination, null);
                    reached = true;
                    break;

                case IPStatus.TtlExpired:
                    hop = new TraceHop(ttl, sample.Address, sample.ElapsedMilliseconds,
                        TraceHopKind.Router, null);
                    // 个别实现会把目的主机的地址放在 TtlExpired 里,按到达处理。
                    if (sample.Address is not null && sample.Address.Equals(target))
                        reached = true;
                    break;

                case IPStatus.TimedOut:
                    // 沉默跳很常见:继续往上抬 TTL,不能停。
                    hop = new TraceHop(ttl, null, sample.ElapsedMilliseconds,
                        TraceHopKind.Silent, "该跳没有回应");
                    break;

                case IPStatus.DestinationHostUnreachable:
                case IPStatus.DestinationNetworkUnreachable:
                case IPStatus.DestinationPortUnreachable:
                    hop = new TraceHop(ttl, sample.Address, sample.ElapsedMilliseconds,
                        TraceHopKind.Unreachable, StatusText(sample.Status));
                    stopped = true;
                    stopError = StatusText(sample.Status);
                    status = TracepathStatus.Unreachable;
                    break;

                case IPStatus.PacketTooBig:
                    // 32 字节载荷还能包太大,说明链路 MTU 异常地小;记下来停下。
                    hop = new TraceHop(ttl, sample.Address, sample.ElapsedMilliseconds,
                        TraceHopKind.Unreachable, "路径 MTU 比 60 字节还小");
                    stopped = true;
                    stopError = "路径 MTU 过小。";
                    status = TracepathStatus.Unreachable;
                    break;

                default:
                    hop = new TraceHop(ttl, sample.Address, sample.ElapsedMilliseconds,
                        TraceHopKind.Silent, sample.Error ?? StatusText(sample.Status));
                    break;
            }

            hops.Add(hop);
            onHop?.Report(hop);

            if (reached)
            {
                status = TracepathStatus.Reached;
                break;
            }
            if (stopped)
                break;
        }

        // PMTU:只有真到达了才值得测;半路停下的路径给它一个 MTU 会误导。
        int? mtuPayload = null;
        var mtuProbes = 0;
        if (probePathMtu && reached)
        {
            try
            {
                (mtuPayload, mtuProbes) = await MeasurePathMtuAsync(
                    target, sampler, hopTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
        }

        started.Stop();
        return new TracepathResult(
            normalizedHost, target, dns.IsIpLiteral, hops, status, stopError,
            mtuPayload, mtuProbes, started.ElapsedMilliseconds, maxHops, hopTimeoutMs, probePathMtu);
    }

    /// <summary>
    /// 二分路径 MTU:1472 通了就封顶,否则在 32..1472 之间找「能过 / 过不去」的分界。
    /// 中途丢包按「测不出来」处理,而不是猜一个数字。
    /// </summary>
    private static async Task<(int? PayloadBytes, int Probes)> MeasurePathMtuAsync(
        IPAddress target,
        Func<IPAddress, int, int, int, CancellationToken, Task<TraceSample>> sampler,
        int timeoutMs,
        CancellationToken ct)
    {
        var probes = 0;

        async Task<TraceSample?> TryAsync(int payload)
        {
            probes++;
            try
            {
                var sample = await sampler(target, MtuProbeTtl, payload, timeoutMs, ct)
                    .ConfigureAwait(false);
                return sample;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                return null;
            }
        }

        var top = await TryAsync(MaxPayloadBytes).ConfigureAwait(false);
        if (top is null)
            return (null, probes);
        if (top.Status == IPStatus.Success)
            return (MaxPayloadBytes, probes);
        if (top.Status == IPStatus.TimedOut)
        {
            // 大包超时可能是丢包,重试一次再判断;还超时就放弃,不瞎猜。
            top = await TryAsync(MaxPayloadBytes).ConfigureAwait(false);
            if (top is null || top.Status == IPStatus.TimedOut)
                return (null, probes);
        }

        var low = 0;                 // 已知能过的载荷,0 表示还没确认
        var high = MaxPayloadBytes;  // 已知过不去的载荷

        // 32 字节几乎是必然能过的基线;万一也不行,说明这条链路连 ICMP 都靠不住。
        var baseline = await TryAsync(MinPayloadBytes).ConfigureAwait(false);
        if (baseline is null || baseline.Status != IPStatus.Success)
            return (null, probes);
        low = MinPayloadBytes;

        while (high - low > 1 && probes < MaxMtuProbes)
        {
            ct.ThrowIfCancellationRequested();
            var mid = (low + high) / 2;
            var sample = await TryAsync(mid).ConfigureAwait(false);
            if (sample is null)
                return (null, probes);

            switch (sample.Status)
            {
                case IPStatus.Success:
                    low = mid;
                    break;
                case IPStatus.PacketTooBig:
                    high = mid;
                    break;
                case IPStatus.TimedOut:
                    // 超时不能当成"太大":重试一次,仍超时就把这次测量作废。
                    var again = await TryAsync(mid).ConfigureAwait(false);
                    if (again is null)
                        return (null, probes);
                    if (again.Status == IPStatus.Success)
                        low = mid;
                    else if (again.Status == IPStatus.TimedOut)
                        return (null, probes);
                    else
                        high = mid;
                    break;
                default:
                    high = mid;
                    break;
            }
        }

        return low >= MinPayloadBytes ? (low, probes) : (null, probes);
    }

    /// <summary>
    /// 发一个指定 TTL、指定载荷大小的 ICMP 回显,外面计时。
    /// dontFragment 常开:PMTU 就是靠它把「过不去」变成 PacketTooBig 的。
    /// </summary>
    private static async Task<TraceSample> SendAsync(
        IPAddress address, int ttl, int payloadBytes, int timeoutMs, CancellationToken ct)
    {
        using var ping = new Ping();
        var buffer = new byte[payloadBytes];
        Array.Fill(buffer, PayloadByte);
        var options = new PingOptions(ttl, dontFragment: true);
        var watch = Stopwatch.StartNew();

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
            watch.Stop();
            return new TraceSample(IPStatus.Unknown, null, watch.ElapsedMilliseconds,
                ex.InnerException?.Message ?? ex.Message);
        }

        watch.Stop();
        return new TraceSample(reply.Status, reply.Address, watch.ElapsedMilliseconds, null);
    }

    private static string StatusText(IPStatus status) => status switch
    {
        IPStatus.DestinationHostUnreachable => "目标主机不可达",
        IPStatus.DestinationNetworkUnreachable => "目标网络不可达",
        IPStatus.DestinationPortUnreachable => "目标端口不可达",
        IPStatus.PacketTooBig => "包太大(路径 MTU 更小)",
        IPStatus.TimedOut => "超时",
        IPStatus.TtlExpired => "TTL 过期",
        _ => status.ToString(),
    };

    /// <summary>单次探测的原始结果:被测地址、状态、本机量到的耗时。</summary>
    internal sealed record TraceSample(
        IPStatus Status,
        IPAddress? Address,
        long ElapsedMilliseconds,
        string? Error);
}

public enum TracepathStatus
{
    /// <summary>到达了目的地。</summary>
    Reached,

    /// <summary>跳数用完还没到,也没拿到明确的不可达。</summary>
    Incomplete,

    /// <summary>半路明确报了不可达 / 包太大。</summary>
    Unreachable,

    DnsFailed,
    TimedOut,
    Failed,
}

public enum TraceHopKind
{
    /// <summary>中间路由器回了 TTL 过期。</summary>
    Router,

    /// <summary>目的主机自己回的 Echo Reply。</summary>
    Destination,

    /// <summary>这一跳没回应(很常见)。</summary>
    Silent,

    /// <summary>明确不可达,探测到此为止。</summary>
    Unreachable,
}

/// <summary>一跳:TTL、是谁回的、往返多久、怎么归类。</summary>
public sealed record TraceHop(
    int Ttl,
    IPAddress? Address,
    long ElapsedMilliseconds,
    TraceHopKind Kind,
    string? Note)
{
    public string AddressText => Address?.ToString() ?? "*";

    public string NoteText => Kind switch
    {
        TraceHopKind.Destination => "到达",
        TraceHopKind.Silent => Note ?? "无回应",
        TraceHopKind.Unreachable => Note ?? "不可达",
        _ => Note ?? "",
    };
}

public sealed record TracepathResult(
    string Host,
    IPAddress? Target,
    bool IsIpLiteral,
    IReadOnlyList<TraceHop> Hops,
    TracepathStatus Status,
    string? Error,
    int? PathMtuPayloadBytes,
    int PathMtuProbes,
    long ElapsedMilliseconds,
    int MaxHops,
    int HopTimeoutMs,
    bool MtuProbed)
{
    /// <summary>IP 载荷 + 20+8 字节头,和 ping 报的 MTU 口径一致。</summary>
    public int? PathMtuBytes => PathMtuPayloadBytes is int payload ? payload + 28 : null;

    public int SilentHops => Hops.Count(h => h.Kind == TraceHopKind.Silent);

    public string TargetText => Target?.ToString() ?? Host;

    /// <summary>结果卡右上角:跳数、MTU、总耗时。</summary>
    public string Meta()
    {
        var parts = new List<string>();
        switch (Status)
        {
            case TracepathStatus.Reached:
                parts.Add($"{Hops.Count} 跳");
                break;
            case TracepathStatus.Incomplete:
                parts.Add($"{Hops.Count}/{MaxHops} 跳未到达");
                break;
            case TracepathStatus.DnsFailed:
                return "DNS 失败";
            case TracepathStatus.TimedOut:
                return "DNS 超时";
            case TracepathStatus.Unreachable:
                parts.Add($"{Hops.Count} 跳后不可达");
                break;
            default:
                parts.Add("探测失败");
                break;
        }

        if (PathMtuBytes is int mtu)
            parts.Add($"MTU {mtu}");
        else if (MtuProbed && Status == TracepathStatus.Reached)
            parts.Add("MTU 未测出");

        parts.Add($"{ElapsedMilliseconds} ms");
        return string.Join(" · ", parts);
    }

    /// <summary>路径明细 + 分析,给助手与日志当一整段证据用。</summary>
    public string Describe() =>
        RawText() + Environment.NewLine + Environment.NewLine + Analysis();

    /// <summary>原始输出:一行一跳,复制出去能直接对上 tracepath 的样子。</summary>
    public string RawText()
    {
        var lines = new List<string>
        {
            $"tracepath {Host}" + (IsIpLiteral ? "" : $" [{TargetText}]") +
            $",{MaxHops} 跳上限,每跳 {HopTimeoutMs} ms",
        };

        if (Hops.Count == 0)
        {
            lines.Add(Status == TracepathStatus.DnsFailed
                ? $"找不到主机 {Host}。"
                : Error ?? "没有拿到任何一跳。");
            return string.Join(Environment.NewLine, lines);
        }

        foreach (var hop in Hops)
        {
            var time = hop.Kind == TraceHopKind.Silent ? "*" : $"{hop.ElapsedMilliseconds} ms";
            var note = string.IsNullOrWhiteSpace(hop.NoteText) ? "" : $"   {hop.NoteText}";
            lines.Add($"{hop.Ttl,2}  {hop.AddressText,-39} {time,8}{note}");
        }

        if (PathMtuBytes is int mtu)
        {
            lines.Add("");
            lines.Add($"路径 MTU: {mtu} 字节(载荷 {PathMtuPayloadBytes} 不分片可达," +
                      $"共探了 {PathMtuProbes} 次)");
        }
        else if (MtuProbed && Status == TracepathStatus.Reached)
        {
            lines.Add("");
            lines.Add("路径 MTU: 没测出来(探测过程中出现丢包,不猜数字)。");
        }

        return string.Join(Environment.NewLine, lines);
    }

    public string Analysis() => Status switch
    {
        TracepathStatus.Reached =>
            $"用了 {Hops.Count} 跳到 {TargetText}" +
            (SilentHops > 0 ? $",其中 {SilentHops} 跳不回 ICMP(显示为 *),这不影响后面的跳。" : "。") +
            (PathMtuBytes is int mtu
                ? $"路径 MTU {mtu} 字节" + (mtu < 1500 ? ":有链路在做隧道或 PPPoE,大包会被分片或丢弃,别处连不稳时先看这里。" : ",是标准以太网 MTU。")
                : "。路径 MTU 没测出来。") +
            " 这只说明 ICMP 路径,端口与登录仍要看 TCP 测试和协议握手。",
        TracepathStatus.Incomplete =>
            $"{MaxHops} 跳内没到 {TargetText}" +
            (SilentHops > 0 ? $",中间有 {SilentHops} 跳不回 ICMP。" : "。") +
            " 目标可能在屏蔽 ICMP,也可能真没走通:先用 TCP 测试确认端口有没有响应,再判断是路的问题还是策略问题。",
        TracepathStatus.Unreachable =>
            $"第 {Hops.Count} 跳报了不可达({Error}):本机或上游没有到目标的路径,先查路由、网关和网段。",
        TracepathStatus.DnsFailed =>
            $"主机名没解析出来:{Error} 连第一跳都没发出去,先核对拼写和 DNS 设置。",
        TracepathStatus.TimedOut =>
            "解析阶段就超时了,通常是 DNS 服务器没有响应;可以先直接填 IP 绕过解析。",
        _ => $"路径探测失败:{Error}",
    };

    public ProbeTone Tone() => Status switch
    {
        TracepathStatus.Reached => ProbeTone.Ok,
        TracepathStatus.Incomplete => ProbeTone.Warn,
        _ => ProbeTone.Danger,
    };
}
