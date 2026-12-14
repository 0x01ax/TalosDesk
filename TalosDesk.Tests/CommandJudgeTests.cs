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
        Assert.True(v.IsReversible);
        Assert.False(v.IsDestructive);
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
        Assert.Equal(expected == "read", v.IsReadOnly);
        Assert.Equal(expected == "write", v.IsReversible);
        Assert.Equal(expected == "destructive", v.IsDestructive);
    }

    [Fact]
    public void ParseKeywordFallbackPrefersStricterClass()
    {
        // 同时提到 read 和 destructive 时往严了归。
        var v = CommandJudge.Parse("not read, it is destructive");
        Assert.Equal("destructive", v!.Class);
        Assert.True(v.IsDestructive);
        Assert.False(v.IsReversible);
        Assert.False(v.IsReadOnly);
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

    [Theory]
    [InlineData("du -sh /var/log/* 2>/dev/null | sort -rh | head -8")]
    [InlineData("systemctl status nginx >/dev/null 2>&1")]
    [InlineData("some-unknown-tool --run &>/dev/null")]
    [InlineData("some-unknown-tool 2>&-")]
    [InlineData("some-unknown-tool 2>nul")]
    public void DiscardRedirectsAreNotWriteSignals(string command) =>
        Assert.False(ApprovalPolicy.HasHardWriteSignal(command));

    [Theory]
    [InlineData("echo x > /tmp/a")]
    [InlineData("cat a 2> err.log")]
    [InlineData("cmd &> out.txt")]
    [InlineData("cmd >")]
    public void FileRedirectsStayHardWriteSignals(string command) =>
        Assert.True(ApprovalPolicy.HasHardWriteSignal(command));

    // ---- 会话级缓存 ----

    [Fact]
    public void CacheHitReturnsSameVerdict()
    {
        var cache = new JudgeCache();
        var verdict = new CommandVerdict("read", "查询");
        cache.Add("uptime", verdict);

        Assert.True(cache.TryGet("uptime", out var got));
        Assert.Same(verdict, got);
        Assert.False(cache.TryGet("whoami", out _));
    }

    [Fact]
    public void CacheEvictsOldestHalfNotAll()
    {
        var cache = new JudgeCache();
        var verdict = new CommandVerdict("read", "");
        for (var i = 0; i < JudgeCache.Capacity; i++)
            cache.Add("cmd-" + i, verdict);

        // 满后再来一条:淘汰最旧的一半,而不是全清。
        cache.Add("cmd-new", verdict);
        Assert.Equal(JudgeCache.Capacity / 2 + 1, cache.Count);
        Assert.False(cache.TryGet("cmd-0", out _));
        Assert.False(cache.TryGet("cmd-255", out _));
        Assert.True(cache.TryGet("cmd-256", out _));
        Assert.True(cache.TryGet("cmd-511", out _));
        Assert.True(cache.TryGet("cmd-new", out _));
    }

    [Fact]
    public void CacheDuplicateAddKeepsCountAndOrder()
    {
        var cache = new JudgeCache();
        var verdict = new CommandVerdict("read", "");
        cache.Add("a", verdict);
        for (var i = 0; i < 255; i++)
            cache.Add("fill-" + i, verdict);
        cache.Add("b", verdict);
        cache.Add("a", verdict);

        // 重复入缓存不计数也不重排队:a 仍在队首。
        Assert.Equal(257, cache.Count);
        for (var i = 255; i < 510; i++)
            cache.Add("fill-" + i, verdict);
        cache.Add("trigger", verdict);

        // 淘汰最旧 256 条恰好切在 a 与 b 之间:若重复 Add 重排了队,a 会活下来。
        Assert.False(cache.TryGet("a", out _));
        Assert.True(cache.TryGet("b", out _));
    }
}