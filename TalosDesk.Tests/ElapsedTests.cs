using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 耗时文案回归:思考/操作行直接报秒数(「思考了 8.3s」),不写「点击展开」话术。
/// 格式钉死:不满一分钟一位小数秒,满一分钟「Xm Ys」。
/// </summary>
public class ElapsedTests
{
    [Fact]
    public void SubMinuteReportsOneDecimalSecond()
    {
        Assert.Equal("3.2s", Elapsed.Describe(TimeSpan.FromSeconds(3.24)));
        Assert.Equal("0.4s", Elapsed.Describe(TimeSpan.FromMilliseconds(430)));
        Assert.Equal("45s", Elapsed.Describe(TimeSpan.FromSeconds(45)));
    }

    [Fact]
    public void WholeMinuteAndAboveReportsMinutesAndSeconds()
    {
        Assert.Equal("1m 15s", Elapsed.Describe(TimeSpan.FromSeconds(75)));
        Assert.Equal("2m 0s", Elapsed.Describe(TimeSpan.FromSeconds(120)));
        Assert.Equal("1m 5s", Elapsed.Describe(TimeSpan.FromSeconds(65.7)));
    }

    [Fact]
    public void ZeroReportsZeroSeconds() => Assert.Equal("0s", Elapsed.Describe(TimeSpan.Zero));
}
