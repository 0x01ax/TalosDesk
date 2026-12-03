using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Ping 的原始回显和分析话术:回包全部注入,不碰真实网络。
/// 回显格式要和系统 ping 对得上,用户才有办法拿命令行结果做对照。
/// </summary>
public class PingProbeTests
{
    private static readonly IPAddress Target = IPAddress.Parse("192.0.2.7");

    private static Func<string, CancellationToken, Task<IPAddress[]>> Resolver =>
        (_, _) => Task.FromResult(new[] { Target });

    /// <summary>把发包器换成按脚本返回的假实现。</summary>
    private static Func<IPAddress, int, CancellationToken, Task<PingSample>> Scripted(
        params Func<PingSample>[] steps)
    {
        var index = -1;
        return (_, _, _) =>
        {
            index = Math.Min(index + 1, steps.Length - 1);
            return Task.FromResult(steps[index]());
        };
    }

    private static PingSample Reply(long roundtrip, int ttl = 51) =>
        new(Target, IPStatus.Success, roundtrip, ttl, PingProbe.PayloadBytes);

    private static PingSample NoReply() =>
        new(Target, IPStatus.TimedOut, 0, 0, PingProbe.PayloadBytes);

    /// <summary>同步收账的进度实现:Progress&lt;T&gt; 会往消息泵上抛,单测里等不到。</summary>
    private sealed class ListProgress : IProgress<PingSample>
    {
        public List<PingSample> Items { get; } = new();

        public void Report(PingSample value) => Items.Add(value);
    }

    [Fact]
    public async Task ZeroCountKeepsPingingUntilCancelled()
    {
        using var cts = new CancellationTokenSource();
        var progress = new ListProgress();
        var sends = 0;

        // 0 = 一直 ping:第三包投完后模拟用户点「取消」,已经收到的包必须留在结果里。
        var result = await PingProbe.RunAsync(
            "example.test", PingProbe.UnlimitedCount, NetworkProbe.DefaultTimeoutMs, cts.Token,
            Resolver,
            (_, _, _) =>
            {
                sends++;
                if (sends == 3)
                    cts.Cancel();
                return Task.FromResult(Reply(10));
            },
            unlimitedInterval: TimeSpan.Zero,
            progress: progress);

        Assert.Equal(PingProbeStatus.Succeeded, result.Status);
        Assert.Equal(3, result.Count);
        Assert.Equal(3, result.Received);
        Assert.Equal(0, result.Lost);
        Assert.Equal(3, progress.Items.Count);
        Assert.Contains("数据包: 已发送 = 3,已接收 = 3,丢失 = 0 (0% 丢失)", result.RawText());
    }

    [Fact]
    public async Task UnlimitedCancelledOnFirstPacketSendsNothing()
    {
        using var cts = new CancellationTokenSource();

        var result = await PingProbe.RunAsync(
            "example.test", PingProbe.UnlimitedCount, NetworkProbe.DefaultTimeoutMs, cts.Token,
            Resolver,
            async (_, _, ct) =>
            {
                await Task.Yield();
                cts.Cancel();
                throw new OperationCanceledException(ct);
            },
            unlimitedInterval: TimeSpan.Zero);

        Assert.Empty(result.Samples);
        Assert.Equal(0, result.Count);
        Assert.Contains("还没有发出数据包", result.RawText());
    }

    [Fact]
    public async Task CountAboveLimitIsClampedToMax()
    {
        var result = await PingProbe.RunAsync(
            "example.test", PingProbe.MaxCount + 1, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver, Scripted(() => Reply(1)));

        Assert.Equal(PingProbe.MaxCount, result.Count);
        Assert.Equal(PingProbe.MaxCount, result.Samples.Count);
    }

    [Fact]
    public async Task FullRepliesPrintEchoAndStatistics()
    {
        var result = await PingProbe.RunAsync(
            "example.test", 3, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver, Scripted(() => Reply(70), () => Reply(80), () => Reply(75)));

        Assert.Equal(PingProbeStatus.Succeeded, result.Status);
        Assert.Equal(3, result.Received);
        Assert.Equal(75, result.AverageRoundtrip);
        Assert.Equal(ProbeTone.Ok, result.Tone());

        var raw = result.RawText();
        Assert.Contains("正在 Ping example.test [192.0.2.7] 具有 32 字节的数据:", raw);
        Assert.Contains("来自 192.0.2.7 的回复: 字节=32 时间=70ms TTL=51", raw);
        Assert.Contains("数据包: 已发送 = 3,已接收 = 3,丢失 = 0 (0% 丢失)", raw);
        Assert.Contains("最短 = 70ms,最长 = 80ms,平均 = 75ms", raw);
        Assert.Contains("ICMP 通", result.Analysis());
        Assert.Contains("TCP", result.Analysis());
    }

    [Fact]
    public async Task IpLiteralHeadingHasNoBrackets()
    {
        var result = await PingProbe.RunAsync(
            "192.0.2.7", 1, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver, Scripted(() => Reply(5)));

        Assert.Equal("正在 Ping 192.0.2.7 具有 32 字节的数据:", result.RawText().Split(Environment.NewLine)[0]);
        Assert.True(result.IsIpLiteral);
    }

    [Fact]
    public async Task CustomPayloadSizeIsEchoedInTheHeader()
    {
        var result = await PingProbe.RunAsync(
            "example.test", 1, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver,
            Scripted(() => new PingSample(Target, IPStatus.Success, 4, 51, 1400)),
            payloadBytes: 1400);

        Assert.Equal(1400, result.PayloadBytes);
        Assert.Equal("正在 Ping example.test [192.0.2.7] 具有 1400 字节的数据:",
            result.RawText().Split(Environment.NewLine)[0]);
        Assert.Contains("字节=1400", result.RawText());
    }

    [Fact]
    public async Task PartialLossIsFlaggedAsWarning()
    {
        var result = await PingProbe.RunAsync(
            "example.test", 4, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver, Scripted(() => Reply(12), NoReply, () => Reply(14), NoReply));

        Assert.Equal(PingProbeStatus.PartialLoss, result.Status);
        Assert.Equal(2, result.Received);
        Assert.Equal(2, result.Lost);
        Assert.Equal(ProbeTone.Warn, result.Tone());
        Assert.Contains("请求超时。", result.RawText());
        Assert.Contains("(50% 丢失)", result.RawText());
        Assert.Contains("有丢包", result.Analysis());
    }

    [Fact]
    public async Task AllSilentShowsNoStatisticsBlock()
    {
        var result = await PingProbe.RunAsync(
            "example.test", 3, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver, Scripted(NoReply, NoReply, NoReply));

        Assert.Equal(PingProbeStatus.NoResponse, result.Status);
        Assert.Equal(ProbeTone.Warn, result.Tone());

        var raw = result.RawText();
        Assert.DoesNotContain("统计信息", raw);
        Assert.Equal(4, raw.Split(Environment.NewLine).Length); // 标题 + 3 条超时
        Assert.Contains("屏蔽", result.Analysis());
    }

    [Fact]
    public async Task UnreachableRepliesAreReportedAsDanger()
    {
        var result = await PingProbe.RunAsync(
            "example.test", 2, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            Resolver,
            Scripted(
                () => new PingSample(Target, IPStatus.DestinationHostUnreachable, 0, 0, PingProbe.PayloadBytes),
                () => new PingSample(Target, IPStatus.DestinationHostUnreachable, 0, 0, PingProbe.PayloadBytes)));

        Assert.Equal(PingProbeStatus.Unreachable, result.Status);
        Assert.Equal(ProbeTone.Danger, result.Tone());
        Assert.Contains("无法访问目标主机。", result.RawText());
    }

    [Fact]
    public async Task DnsFailureNeverSendsPackets()
    {
        var result = await PingProbe.RunAsync(
            "missing.invalid", 2, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => throw new SocketException((int)SocketError.HostNotFound),
            (_, _, _) => throw new InvalidOperationException("解析失败时不该发包"));

        Assert.Equal(PingProbeStatus.DnsFailed, result.Status);
        Assert.Empty(result.Samples);
        Assert.Contains("Ping 请求找不到主机 missing.invalid", result.RawText());
        Assert.Contains("解析", result.Analysis());
    }

    [Fact]
    public async Task Ipv4IsPreferredOnDualStackHosts()
    {
        var v6 = IPAddress.Parse("2001:db8::7");
        IPAddress? sampled = null;

        var result = await PingProbe.RunAsync(
            "example.test", 1, NetworkProbe.DefaultTimeoutMs, CancellationToken.None,
            (_, _) => Task.FromResult(new[] { v6, Target }),
            (address, _, _) =>
            {
                sampled = address;
                return Task.FromResult(Reply(9));
            });

        Assert.Equal(Target, sampled);
        Assert.Equal(Target, result.Target);
    }

    [Fact]
    public async Task CallerCancellationPropagates()
    {
        using var cts = new CancellationTokenSource();

        var task = PingProbe.RunAsync(
            "example.test", 4, NetworkProbe.DefaultTimeoutMs, cts.Token,
            Resolver,
            async (_, _, ct) =>
            {
                cts.Cancel();
                await Task.Delay(Timeout.Infinite, ct);
                return Reply(1);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task EmptyHostIsRejected()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() =>
            PingProbe.RunAsync("   ", 1, NetworkProbe.DefaultTimeoutMs, CancellationToken.None, Resolver,
                Scripted(() => Reply(1))));
    }
}
