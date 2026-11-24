using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 模型裁判的解析与信封。裁判是「名单外的语义判定」,
/// 解析要宽容(模型不一定听话给纯 JSON),信封要铁(带硬写信号裁判说了也不算)。
/// </summary>
public class CommandJudgeTests
{
    // ---- 回话解析 ----

    [Fact]
    public void ParsePureJson()
    {
        var v = CommandJudge.Parse("{\"class\":\"read\",\"reason\":\"查询封禁状态,不改配置\"}");
        Assert.NotNull(v);
        Assert.True(v!.IsReadOnly);
        Assert.Equal("查询封禁状态,不改配置", v.Reason);
    }

    [Fact]
    public void ParseJsonWrappedInProse()
    {
        // 模型不听话,JSON 前后带话:抽第一个对象。
        var v = CommandJudge.Parse("好的,判定如下:\n{\"class\":\"write\",\"reason\":\"重写 jail.local\"}\n以上。");
        Assert.NotNull(v);
        Assert.Equal("write", v!.Class);
        Assert.False(v.IsReadOnly);
    }

    [Theory]
    [InlineData("readonly")]
    [InlineData("read-only")]
    [InlineData("READ")]
    public void ParseNormalizesReadSynonyms(string cls)
    {
        var v = CommandJudge.Parse($"{{\"class\":\"{cls}\"}}");
        Assert.NotNull(v);
        Assert.True(v!.IsReadOnly);
    }

    [Theory]
    [InlineData("这条命令是只读查询,不影响状态。", "read")]
    [InlineData("会修改配置文件,但可逆。", "write")]
    [InlineData("不可逆操作,会删除数据。", "destructive")]
    public void ParseFallsBackToKeywords(string reply, string expected)
    {
        var v = CommandJudge.Parse(reply);
        Assert.NotNull(v);
        Assert.Equal(expected, v!.Class);
    }

    [Fact]
    public void ParseKeywordFallbackPrefersStricterClass()
    {
        // 同时提到 read 和 destructive 时往严了归。
        var v = CommandJudge.Parse("not read, it is destructive");
        Assert.Equal("destructive", v!.Class);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("我不知道")]
    [InlineData("{\"class\":\"banana\"}")]
    [InlineData("{broken json")]
    public void ParseUnrecognizableReturnsNull(string reply) =>
        Assert.Null(CommandJudge.Parse(reply));

    // ---- 硬写信号信封 ----

    [Theory]
    [InlineData("ls > out.txt")]
    [InlineData("cat a >> b")]
    [InlineData("echo `whoami`")]
    [InlineData("echo $(id)")]
    [InlineData("rm -rf /data")]
    [InlineData("sed -i s/a/b/ f")]
    [InlineData("find . -delete")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("dmesg -c")]
    [InlineData("")]
    public void HardWriteSignalsBlockJudgeTrust(string command) =>
        Assert.True(ApprovalPolicy.HasHardWriteSignal(command));

    [Theory]
    [InlineData("fail2ban-client status sshd")]
    [InlineData("cat /var/log/auth.log | grep Failed")]
    [InlineData("some-unknown-tool --query-status")]
    [InlineData("sudo iptables -L -n")]
    public void QueryShapedCommandsHaveNoHardWriteSignal(string command) =>
        Assert.False(ApprovalPolicy.HasHardWriteSignal(command));
}