using System.Net;
using System.Net.NetworkInformation;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Tracepath:逐跳归类、沉默跳、不可达、路径 MTU 二分全靠注入的采样器驱动,不碰真实网络。
///
/// 【为什么不用真网络】TtlExpired 的 RoundtripTime 恒为 0、PacketTooBig 不带源地址,
/// 这两个「本机真实行为」只有脚本化采样器才能稳定复现;真跑一遍还会随线路时好时坏。
/// </summary>
public class TracepathProbeTests
{
    private static readonly IPAddress Target = IPAddress.Parse("203.0.113.9");

    private static Func<string, CancellationToken, Task<IPAddress[]>> ResolvesTo(params string[] addresses) =>
        (_, _) => Task.FromResult(addresses.Select(IPAddress.Parse).ToArray());

    private static TracepathProbe.TraceSample Sample(
        IPStatus status, string? address = null, long elapsed = 12, string? error = null) =>
        new(status, address is null ? null : IPAddress.Parse(address), elapsed, error);

    private static Task<TracepathResult> Run(
        Func<IPAddress, int, int, TracepathProbe.TraceSample> script,
        int maxHops = 20,
        bool probePathMtu = false,
        CancellationToken ct = default,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolver = null,
        IProgress<TraceHop>? onHop = null) =>
        TracepathProbe.RunAsync(
            "example.test", maxHops, 1000, probePathMtu, ct,
            resolver ?? ResolvesTo(Target.ToString()),
            (_, ttl, payload, _, _) => Task.FromResult(script(Target, ttl, payload)),
            onHop);

    [Fact]
    public async Task ReachesTargetAndNumbersEveryHop()
    {
        var result = await Run((_, ttl, _) => ttl switch
        {
            1 => Sample(IPStatus.TtlExpired, "192.168.1.1"),
            2 => Sample(IPStatus.TtlExpired, "10.0.0.1", 21),
            _ => Sample(IPStatus.Success, Target.ToString(), 33),
        });

        Assert.Equal(TracepathStatus.Reached, result.Status);
        Assert.Equal(3, result.Hops.Count);
        Assert.Equal(TraceHopKind.Router, result.Hops[0].Kind);
        Assert.Equal("192.168.1.1", result.Hops[0].AddressText);
        Assert.Equal(TraceHopKind.Destination, result.Hops[2].Kind);
        Assert.Equal(Target, result.Hops[2].Address);
        Assert.Equal("到达", result.Hops[2].NoteText);
        Assert.Contains("3 跳", result.Meta());
        Assert.Equal(ProbeTone.Ok, result.Tone());
    }

    [Fact]
    public async Task SilentHopIsKeptAndTracingContinues()
    {
        var result = await Run((_, ttl, _) => ttl switch
        {
            1 => Sample(IPStatus.TimedOut),
            2 => Sample(IPStatus.TtlExpired, "10.0.0.1"),
            _ => Sample(IPStatus.Success, Target.ToString()),
        });

        // 沉默跳很常见:必须如实显示成 *,而不是当成失败或从表里抹掉。
        Assert.Equal(TracepathStatus.Reached, result.Status);
        Assert.Equal(1, result.SilentHops);
        Assert.Equal("*", result.Hops[0].AddressText);
        Assert.Contains("该跳没有回应", result.RawText());
        Assert.Contains("1 跳不回 ICMP", result.Analysis());
    }

    [Fact]
    public async Task UnreachableStopsTheTrace()
    {
        var result = await Run((_, ttl, _) => ttl == 1
            ? Sample(IPStatus.TtlExpired, "192.168.1.1")
            : Sample(IPStatus.DestinationHostUnreachable, "192.168.1.1"));

        Assert.Equal(TracepathStatus.Unreachable, result.Status);
        Assert.Equal(2, result.Hops.Count);
        Assert.Equal(TraceHopKind.Unreachable, result.Hops[1].Kind);
        Assert.Contains("目标主机不可达", result.Hops[1].NoteText);
        Assert.Contains("不可达", result.Analysis());
        Assert.Equal(ProbeTone.Danger, result.Tone());
    }

    [Fact]
    public async Task DnsFailureSkipsProbingEntirely()
    {
        var sampled = 0;
        var result = await Run(
            (_, _, _) =>
            {
                sampled++;
                return Sample(IPStatus.Success, Target.ToString());
            },
            resolver: (_, _) => Task.FromResult(Array.Empty<IPAddress>()));

        Assert.Equal(TracepathStatus.DnsFailed, result.Status);
        Assert.Empty(result.Hops);
        Assert.Equal(0, sampled);
        Assert.Contains("找不到主机", result.RawText());
        Assert.Null(result.PathMtuBytes);
    }

    [Fact]
    public async Task PathMtuIsBisectedDownToTheExactPayload()
    {
        const int pathMtuPayload = 1372;

        var result = await Run(
            (_, ttl, payload) => ttl != 64 || payload <= pathMtuPayload
                ? Sample(IPStatus.Success, Target.ToString())
                : Sample(IPStatus.PacketTooBig, "10.0.0.1"),
            probePathMtu: true);

        Assert.Equal(TracepathStatus.Reached, result.Status);
        Assert.Equal(pathMtuPayload, result.PathMtuPayloadBytes);
        // 对外报的是 IP 层 MTU:载荷 + 20 字节 IP 头 + 8 字节 ICMP 头。
        Assert.Equal(pathMtuPayload + 28, result.PathMtuBytes);
        Assert.Contains("路径 MTU: 1400 字节", result.RawText());
        Assert.Contains("MTU 1400", result.Meta());
    }

    [Fact]
    public async Task MtuProbeIsSkippedWhenTargetIsNotReached()
    {
        var mtuSampled = false;
        var result = await Run(
            (_, ttl, _) =>
            {
                if (ttl == 64)
                {
                    mtuSampled = true;
                    return Sample(IPStatus.Success, Target.ToString());
                }

                return Sample(IPStatus.TimedOut);
            },
            maxHops: 3,
            probePathMtu: true);

        // 半路停下的路径给一个 MTU 只会误导,所以干脆不探。
        Assert.Equal(TracepathStatus.Incomplete, result.Status);
        Assert.True(result.MtuProbed);
        Assert.False(mtuSampled);
        Assert.Null(result.PathMtuBytes);
        Assert.Contains("3/3 跳未到达", result.Meta());
    }

    [Fact]
    public async Task EachHopIsReportedWhileTracing()
    {
        var collector = new Collector();

        await Run((_, ttl, _) => ttl < 3
                ? Sample(IPStatus.TtlExpired, $"10.0.0.{ttl}")
                : Sample(IPStatus.Success, Target.ToString()),
            onHop: collector);

        Assert.Equal(new[] { 1, 2, 3 }, collector.Ttls);
    }

    [Fact]
    public async Task CancellationStopsTheTrace()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Run(
            (_, _, _) => Sample(IPStatus.TtlExpired, "192.168.1.1"), ct: cts.Token));
    }

    private sealed class Collector : IProgress<TraceHop>
    {
        public List<int> Ttls { get; } = new();

        public void Report(TraceHop value) => Ttls.Add(value.Ttl);
    }
}
