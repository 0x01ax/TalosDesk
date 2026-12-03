using TalosDesk.Sys;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 本机监控的换算与采集口径。
///
/// 采集结果随机器变,没法钉死具体数值;能钉的是「不许编数」:
/// 除零回 0、负值回「—」、百分比夹在 0~100。这几条写松了,
/// 页面上就会出现 NaN 宽度或 -1% 这种没法解释的格子。
/// </summary>
public class LocalFormatTests
{
    [Theory]
    [InlineData(0, "0 B")]
    [InlineData(1023, "1023 B")]
    [InlineData(1024, "1 KB")]
    [InlineData(1536, "1.5 KB")]
    [InlineData(1048576, "1 MB")]
    [InlineData(34359738368, "32 GB")]
    public void BytesSpeaksHuman(long bytes, string expected)
    {
        Assert.Equal(expected, LocalFormat.Bytes(bytes));
    }

    [Fact]
    public void NegativeBytesStayUnknown()
    {
        // 采集失败由调用方决定写「—」,这里也不该把 -1 翻成 "-1 B"。
        Assert.Equal("—", LocalFormat.Bytes(-1));
    }

    [Fact]
    public void RateAlwaysCarriesTheSuffix()
    {
        Assert.Equal("0 B/s", LocalFormat.Rate(0));
        Assert.Equal("2 KB/s", LocalFormat.Rate(2048));
    }

    [Fact]
    public void SpanDropsLeadingUnitsOnly()
    {
        Assert.Equal("30 秒", LocalFormat.Span(TimeSpan.FromSeconds(30)));
        Assert.Equal("5 分钟", LocalFormat.Span(TimeSpan.FromMinutes(5)));
        Assert.Equal("1 小时 30 分", LocalFormat.Span(TimeSpan.FromMinutes(90)));
        Assert.Equal("1 天 2 小时", LocalFormat.Span(new TimeSpan(1, 2, 0, 0)));
        Assert.Equal("—", LocalFormat.Span(TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void PercentClampsAndNeverDividesByZero()
    {
        Assert.Equal(50, LocalFormat.Percent(50, 100));
        Assert.Equal(0, LocalFormat.Percent(0, 0));
        Assert.Equal(100, LocalFormat.Percent(150, 100));
        Assert.Equal(0, LocalFormat.Percent(-5, 100));
    }
}

/// <summary>
/// 采集层冒烟:只看「这台机器上确实拿到了东西」,不比对具体数值。
/// 取不到的项允许是 0,但基础信息里的内存与线程数不该是 0 ——
/// 那说明 GlobalMemoryStatusEx 或进程本身出了问题。
/// </summary>
public class LocalProbeTests
{
    [Fact]
    public void FactsComeBackNonEmpty()
    {
        var facts = LocalProbe.ReadFacts();

        Assert.True(facts.RamTotal > 0);
        Assert.True(facts.Cores >= 1);
        Assert.False(string.IsNullOrWhiteSpace(facts.Machine));
        Assert.True(facts.Uptime > TimeSpan.Zero);
    }

    [Fact]
    public void FirstTickIsUsableAndSecondTickStaysInRange()
    {
        var probe = new LocalProbe();
        probe.Prime();

        var first = probe.Next();
        var second = probe.Next();

        Assert.InRange(first.CpuPercent, 0, 100);
        Assert.InRange(second.CpuPercent, 0, 100);
        Assert.True(first.RamTotal > 0);
        Assert.True(first.RamUsed >= 0 && first.RamUsed <= first.RamTotal);
        Assert.NotNull(first.Volumes);
        Assert.True(first.ProcessCount >= 1);
        Assert.NotNull(first.TopProcesses);
    }
}
