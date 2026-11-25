using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>上下文窗口裁剪:压进预算,且绝不拆散 tool_call 与它的结果。</summary>
public class ContextTrimmerTests
{
    private static ChatMessage User(string content) => new() { Role = "user", Content = content };

    private static ChatMessage Assistant(string content) => new() { Role = "assistant", Content = content };

    /// <summary>400 个 ASCII 字符 ≈ 100 tokens(窄字符 4 字符≈1 token)。</summary>
    private static string Blob(char c) => new(c, 400);

    [Fact]
    public void EstimatesTokensByWidth()
    {
        Assert.Equal(0, ContextTrimmer.EstimateTokens(null));
        Assert.Equal(0, ContextTrimmer.EstimateTokens(""));
        Assert.Equal(100, ContextTrimmer.EstimateTokens(Blob('a')));
        // 中日韩字符基本一字一 token。
        Assert.Equal(4, ContextTrimmer.EstimateTokens("你好世界"));
    }

    [Fact]
    public void NoWindowMeansNoTrim()
    {
        var history = new List<ChatMessage> { User(Blob('a')), Assistant(Blob('b')) };
        Assert.Equal(2, ContextTrimmer.Apply(history, "", null, null).Count);
        Assert.Equal(2, ContextTrimmer.Apply(history, "", 0, null).Count);
    }

    [Fact]
    public void UnderBudgetKeepsEverything()
    {
        var history = new List<ChatMessage> { User(Blob('a')), Assistant(Blob('b')) };
        // 预算 = 1000 - 50 = 950,总量 200,远未超,全留。
        var kept = ContextTrimmer.Apply(history, "", 1000, 50);
        Assert.Equal(2, kept.Count);
    }

    [Fact]
    public void OverBudgetDropsOldestPlainText()
    {
        var history = new List<ChatMessage> { User(Blob('a')), Assistant(Blob('b')), User(Blob('c')) };
        // 预算 = 250 - 50 = 200,总量 300 → 丢最早的 user(100),剩 200 达标。
        var kept = ContextTrimmer.Apply(history, "", 250, 50);
        Assert.Equal(2, kept.Count);
        Assert.Equal(Blob('b'), kept[0].Content);
        Assert.Equal(Blob('c'), kept[1].Content);
    }

    [Fact]
    public void NeverOrphansToolCalls()
    {
        var withCall = new ChatMessage
        {
            Role = "assistant",
            Content = Blob('b'),
            ToolCalls = new List<ToolCall> { new() { Id = "t1" } },
        };
        var toolResult = new ChatMessage { Role = "tool", ToolCallId = "t1", Content = Blob('r') };
        var history = new List<ChatMessage> { User(Blob('a')), withCall, toolResult, User(Blob('c')) };

        // 预算再紧也只能丢掉最前面那条纯 user;碰到带 ToolCalls 的 assistant 立刻停手。
        var kept = ContextTrimmer.Apply(history, "", 250, 50);
        Assert.Equal(3, kept.Count);
        Assert.Same(withCall, kept[0]);
        Assert.Same(toolResult, kept[1]);
    }

    [Fact]
    public void SystemPromptCountsAgainstBudget()
    {
        var history = new List<ChatMessage> { User(Blob('a')), User(Blob('c')) };
        // system 占 100,历史 200,合计 300;预算 = 260 - 50 = 210 → 丢一条 user 到 200。
        var kept = ContextTrimmer.Apply(history, Blob('s'), 260, 50);
        Assert.Single(kept);
        Assert.Equal(Blob('c'), kept[0].Content);
    }

    [Fact]
    public void SkipsToolBlockAndKeepsTrimmingBehindIt()
    {
        var withCall = new ChatMessage
        {
            Role = "assistant",
            Content = Blob('b'),
            ToolCalls = new List<ToolCall> { new() { Id = "t1" } },
        };
        var toolResult = new ChatMessage { Role = "tool", ToolCallId = "t1", Content = Blob('r') };
        var history = new List<ChatMessage>
        {
            withCall, toolResult, User(Blob('a')), User(Blob('d')), User(Blob('c')),
        };

        // 开头就是工具链:旧行为会一条都裁不掉。新行为整块跳过继续往后丢,
        // 预算 = 250 - 50 = 200,总量 500 → 丢 a、d,工具块与最后一条保留。
        var kept = ContextTrimmer.Apply(history, "", 250, 50);
        Assert.Equal(3, kept.Count);
        Assert.Same(withCall, kept[0]);
        Assert.Same(toolResult, kept[1]);
        Assert.Equal(Blob('c'), kept[2].Content);
    }

    [Fact]
    public void NeverDropsTheLastMessage()
    {
        // 最后一条是当前问题,预算再紧也不能丢。
        var history = new List<ChatMessage> { User(Blob('a')) };
        var kept = ContextTrimmer.Apply(history, "", 60, 50);
        Assert.Single(kept);

        var two = new List<ChatMessage> { User(Blob('a')), User(Blob('c')) };
        var keptTwo = ContextTrimmer.Apply(two, "", 60, 50);
        Assert.Single(keptTwo);
        Assert.Equal(Blob('c'), keptTwo[0].Content);
    }

    [Fact]
    public void MessageTokensCountsWhatIsActuallySent()
    {
        // tool_calls 参数算进去(写文件类参数可能很大)。
        var withCall = new ChatMessage
        {
            Role = "assistant",
            ToolCalls = new List<ToolCall>
            {
                new() { Id = "t1", Function = new FunctionCall { Name = "sftp_write", Arguments = Blob('x') } },
            },
        };
        Assert.True(ContextTrimmer.MessageTokens(withCall) >= 100);

        // Reasoning 只展示不回传,不算;ThinkingRaw(Claude 必须回传)算。
        var reasoningOnly = new ChatMessage { Role = "assistant", Content = "ok", Reasoning = Blob('r') };
        Assert.Equal(ContextTrimmer.EstimateTokens("ok"), ContextTrimmer.MessageTokens(reasoningOnly));
        var thinkingRaw = new ChatMessage { Role = "assistant", Content = "ok", ThinkingRaw = Blob('t') };
        Assert.True(ContextTrimmer.MessageTokens(thinkingRaw) >= 100);
    }

    [Fact]
    public void MessageTokensCacheStaysConsistent()
    {
        // 缓存后重复调用与首算一致,且与口径公式对得上。
        var m = new ChatMessage { Role = "user", Content = Blob('a') };
        var first = ContextTrimmer.MessageTokens(m);
        Assert.Equal(100, first);
        Assert.Equal(first, ContextTrimmer.MessageTokens(m));
        Assert.Equal(first, ContextTrimmer.EstimateTokens(m.Content));
    }

    [Fact]
    public void PromptTokensMatchesEstimateAndCaches()
    {
        // 系统提示缓存与直算同口径;不同提示词各自缓存互不干扰。
        var prompt = Blob('p') + "运维助手";
        var expected = ContextTrimmer.EstimateTokens(prompt);
        Assert.Equal(expected, ContextTrimmer.PromptTokens(prompt));
        Assert.Equal(expected, ContextTrimmer.PromptTokens(prompt));
        Assert.Equal(ContextTrimmer.EstimateTokens("另一段"), ContextTrimmer.PromptTokens("另一段"));
    }
}
