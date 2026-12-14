using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>自动上下文压缩:阈值判定、安全切分、摘要素材构建。</summary>
public class ContextCompactorTests
{
    [Fact]
    public void ShouldCompactReturnsFalseWhenUnderThreshold()
    {
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "hello" },
            new() { Role = "assistant", Content = "hi" },
        };

        // 200K window, tiny history → no compact
        Assert.False(ContextCompactor.ShouldCompact(history, "system", 200_000, null));
    }

    [Fact]
    public void ShouldCompactReturnsTrueWhenOverThreshold()
    {
        // Build a history that fills ~80% of a small window
        var history = new List<ChatMessage>();
        for (var i = 0; i < 40; i++)
            history.Add(new ChatMessage { Role = "user", Content = new string('A', 400) });

        // window=10000, reserve=4096 → budget=5904, threshold=75% → 4428 tokens
        // 40 messages × 100 tokens each = 4000 tokens < 4428 → false
        // Actually 400 chars / 4 = 100 tokens per message, total 4000.
        // Let's use a smaller window to trigger.
        // window=6000, reserve=4096 → budget=1904, threshold=75% → 1428
        // 4000 > 1428 → true
        Assert.True(ContextCompactor.ShouldCompact(history, "sys", 6000, null));
    }

    [Fact]
    public void ShouldCompactReturnsFalseWhenWindowIsNull()
    {
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = new string('X', 10000) },
        };
        Assert.False(ContextCompactor.ShouldCompact(history, "sys", null, null));
    }

    [Fact]
    public void SplitKeepsRecentMessagesAndReturnsOldOnes()
    {
        var history = new List<ChatMessage>();
        for (var i = 0; i < 20; i++)
            history.Add(new ChatMessage { Role = i % 2 == 0 ? "user" : "assistant", Content = new string('X', 400) });

        // window=6000, reserve=4096, budget=1904, keepBudget=1904*0.35≈666
        // each msg ≈ 100 tokens, so ~6 fit in recent, rest in old
        var (old, recent) = ContextCompactor.Split(history, 6000, null);

        Assert.True(old.Count > 0);
        Assert.True(recent.Count >= 2);
        Assert.Equal(history.Count, old.Count + recent.Count);

        // Recent should be from the tail
        Assert.Equal(history[^1].Content, recent[^1].Content);
    }

    [Fact]
    public void SplitDoesNotBreakToolCallSequences()
    {
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "do something" },
            new() { Role = "assistant", Content = "ok", ToolCalls = new List<ToolCall> { new() { Id = "tc1", Function = new FunctionCall { Name = "run_command", Arguments = "{}" } } } },
            new() { Role = "tool", ToolCallId = "tc1", Content = "done" },
            new() { Role = "assistant", Content = "finished" },
            new() { Role = "user", Content = "next task" },
            new() { Role = "assistant", Content = "working on it" },
        };

        // Use a small window so the split point would naturally fall in the tool sequence
        var (old, recent) = ContextCompactor.Split(history, 500, 100);

        // The tool call sequence should be intact in either old or recent, not split
        if (recent.Any(m => m.Role == "tool"))
        {
            // If tool result is in recent, the assistant with ToolCalls must also be in recent
            Assert.Contains(recent, m => m.Role == "assistant" && m.ToolCalls is { Count: > 0 });
        }
    }

    [Fact]
    public void SplitReturnsEmptyOldWhenHistoryIsTooShort()
    {
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "hi" },
            new() { Role = "assistant", Content = "hello" },
        };

        var (old, recent) = ContextCompactor.Split(history, 200_000, null);
        Assert.Empty(old);
        Assert.Equal(2, recent.Count);
    }

    [Fact]
    public void SplitNeverStartsWithOrphanToolResult()
    {
        // 切点原本落在 3,近段只剩一条又得回退到 2 —— 旧实现直接赋 2,
        // 近段首条就成了孤儿 tool 结果(接口直接 400)。
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "do something" },
            new() { Role = "assistant", Content = "ok", ToolCalls = new List<ToolCall> { new() { Id = "tc1", Function = new FunctionCall { Name = "run_command", Arguments = "{}" } } } },
            new() { Role = "tool", ToolCallId = "tc1", Content = "done" },
            new() { Role = "user", Content = new string('X', 200) },
        };

        var (old, recent) = ContextCompactor.Split(history, 100, 90);

        Assert.Equal(history.Count, old.Count + recent.Count);
        AssertToolCallsIntact(recent);
    }

    [Fact]
    public void SplitBacksOffToWholeToolSequenceWhenRecentWouldBeTooShort()
    {
        // 尾部只剩一条时往后退,必须退到整组 tool 之前,不能切在 tool 结果前面。
        var history = new List<ChatMessage>
        {
            new() { Role = "user", Content = "do something" },
            new() { Role = "assistant", Content = "ok" },
            new() { Role = "user", Content = "read the log" },
            new() { Role = "assistant", Content = "reading", ToolCalls = new List<ToolCall> { new() { Id = "tc2", Function = new FunctionCall { Name = "read_file", Arguments = "{}" } } } },
            new() { Role = "tool", ToolCallId = "tc2", Content = "log body" },
            new() { Role = "user", Content = new string('X', 200) },
        };

        var (old, recent) = ContextCompactor.Split(history, 100, 90);

        // 旧段仍是 2 条以上(压缩不退化),近段完整地从 tool 对之前开始。
        Assert.Equal(2, old.Count);
        Assert.Equal("user", recent[0].Role);
        AssertToolCallsIntact(recent);
    }

    [Fact]
    public void SplitStillCompactsWhenTailMessageExceedsKeepBudget()
    {
        // 一次大文件读取就能吃掉全部保留预算:旧实现里 tokens>0 永不成立,
        // splitIndex 落到 0,整段历史压不动,只能看着窗口被塞满。
        var history = new List<ChatMessage>();
        for (var i = 0; i < 10; i++)
            history.Add(new ChatMessage { Role = i % 2 == 0 ? "user" : "assistant", Content = new string('Y', 100) });
        history.Add(new ChatMessage { Role = "assistant", Content = "reading", ToolCalls = new List<ToolCall> { new() { Id = "tc9", Function = new FunctionCall { Name = "read_file", Arguments = "{}" } } } });
        history.Add(new ChatMessage { Role = "tool", ToolCallId = "tc9", Content = new string('Z', 60_000) });
        history.Add(new ChatMessage { Role = "user", Content = "继续" });

        var (old, recent) = ContextCompactor.Split(history, 8_000, 1_000);

        Assert.True(old.Count > 0);
        Assert.True(recent.Count >= 2);
        Assert.Equal(history.Count, old.Count + recent.Count);
        AssertToolCallsIntact(recent);
    }

    /// <summary>近段里每一条 tool 结果都能找到它对应的 assistant tool_calls。</summary>
    private static void AssertToolCallsIntact(List<ChatMessage> recent)
    {
        foreach (var tool in recent.Where(m => m.Role == "tool"))
        {
            var id = tool.ToolCallId;
            Assert.Contains(recent, m => m.ToolCalls?.Any(c => c.Id == id) == true);
        }
    }

    [Fact]
    public void BuildSummarySourceFormatsMessagesCorrectly()
    {
        var old = new List<ChatMessage>
        {
            new() { Role = "user", Content = "连接服务器" },
            new() { Role = "assistant", Content = "已连接" },
            new() { Role = "tool", ToolCallId = "tc1", Content = "output here" },
        };

        var source = ContextCompactor.BuildSummarySource(old);

        Assert.Contains("用户: 连接服务器", source);
        Assert.Contains("助手: 已连接", source);
        Assert.Contains("工具(tc1): output here", source);
    }

    [Fact]
    public void BuildSummarySourceTruncatesLongMessages()
    {
        var old = new List<ChatMessage>
        {
            new() { Role = "user", Content = new string('B', 5000) },
        };

        var source = ContextCompactor.BuildSummarySource(old);

        Assert.Contains("…(已截断)", source);
        Assert.True(source.Length < 2000);
    }
}
