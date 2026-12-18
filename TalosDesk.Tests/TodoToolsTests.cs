using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Qoder 式任务待办与操作时间线的纯逻辑:update_todos 参数解析/摘要/回调、
/// 审批口径、会话存档往返、历史重画的最终答复判定与新增英文文案。
/// </summary>
public class TodoToolsTests
{
    private static ToolContext Context(Action<IReadOnlyList<TodoItem>>? onUpdate = null) => new()
    {
        Sessions = () => Array.Empty<HostSession>(),
        ActivePane = () => null,
        Settings = new Settings(),
        UpdateTodos = onUpdate,
    };

    private static ToolCall Call(string name, string args) => new()
    {
        Id = "t1",
        Function = new FunctionCall { Name = name, Arguments = args },
    };

    // ---- 状态归一 ----

    [Theory]
    [InlineData("completed", TodoStatus.Completed)]
    [InlineData("Complete", TodoStatus.Completed)]
    [InlineData("done", TodoStatus.Completed)]
    [InlineData("in_progress", TodoStatus.InProgress)]
    [InlineData("in-progress", TodoStatus.InProgress)]
    [InlineData("doing", TodoStatus.InProgress)]
    [InlineData("active", TodoStatus.InProgress)]
    [InlineData("pending", TodoStatus.Pending)]
    [InlineData("whatever", TodoStatus.Pending)]
    [InlineData(null, TodoStatus.Pending)]
    public void NormalizeStatusAcceptsAliases(string? input, string expected)
    {
        Assert.Equal(expected, TodoStatus.Normalize(input));
    }

    // ---- 参数解析 ----

    [Fact]
    public void TryParseReadsItemsAndStatuses()
    {
        var ok = TodoTools.TryParse(
            """{"items":[{"content":" 看负载 ","status":"in_progress"},{"content":"重启服务","status":"completed"},{"content":"验证","status":"pending"}]}""",
            out var items, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal(3, items.Count);
        Assert.Equal("看负载", items[0].Content);
        Assert.True(items[0].IsInProgress);
        Assert.True(items[1].IsCompleted);
        Assert.Equal(TodoStatus.Pending, items[2].Status);
    }

    [Fact]
    public void TryParseAcceptsAliasFieldsAndStatuses()
    {
        var ok = TodoTools.TryParse(
            """{"todos":[{"title":"第一步","status":"doing"},{"text":"第二步","status":"done"}]}""",
            out var items, out var error);

        Assert.True(ok);
        Assert.Null(error);
        Assert.Equal("第一步", items[0].Content);
        Assert.True(items[0].IsInProgress);
        Assert.Equal("第二步", items[1].Content);
        Assert.True(items[1].IsCompleted);
    }

    [Fact]
    public void TryParseEmptyListClearsTodos()
    {
        Assert.True(TodoTools.TryParse("""{"items":[]}""", out var items, out var error));
        Assert.Null(error);
        Assert.Empty(items);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"items":"oops"}""")]
    [InlineData("""{"items":["text"]}""")]
    [InlineData("""{"items":[{"status":"pending"}]}""")]
    [InlineData("""{"items":[{"content":"  ","status":"pending"}]}""")]
    public void TryParseRejectsBadInputs(string json)
    {
        Assert.False(TodoTools.TryParse(json, out _, out var error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void TryParseCapsItemsAndContentLength()
    {
        var rows = string.Join(",", Enumerable.Range(1, TodoTools.MaxItems + 5)
            .Select(i => "{\"content\":\"步骤" + i + "\",\"status\":\"pending\"}"));
        // 第一项故意超长:解析时截到上限,不让一条待办把面板撑爆。
        var longContent = new string('长', TodoTools.MaxContentChars + 20);
        var first = "{\"content\":\"" + longContent + "\",\"status\":\"pending\"}";
        var json = "{\"items\":[" + first + "," + rows + "]}";

        Assert.True(TodoTools.TryParse(json, out var items, out _));
        Assert.Equal(TodoTools.MaxItems, items.Count);
        Assert.Equal(TodoTools.MaxContentChars, items[0].Content.Length);
    }

    // ---- 工具执行与摘要 ----

    [Fact]
    public void ExecuteInvokesCallbackAndSummarizes()
    {
        IReadOnlyList<TodoItem>? seen = null;
        var result = TodoTools.Execute(
            Call(TodoTools.Name, """{"items":[{"content":"排查网络","status":"completed"},{"content":"修复路由","status":"in_progress"}]}"""),
            Context(items => seen = items));

        Assert.NotNull(seen);
        Assert.Equal(2, seen!.Count);
        Assert.Contains("2 项", result);
        Assert.Contains("[x] 排查网络", result);
        Assert.Contains("[>] 修复路由", result);
    }

    [Fact]
    public void ExecuteClearListReportsCleared()
    {
        var called = false;
        var result = TodoTools.Execute(Call(TodoTools.Name, """{"items":[]}"""), Context(_ => called = true));

        Assert.True(called);
        Assert.Equal("待办已清空。", result);
    }

    [Fact]
    public void ExecuteInvalidArgsSkipsCallback()
    {
        var called = false;
        var result = TodoTools.Execute(Call(TodoTools.Name, "bad"), Context(_ => called = true));

        Assert.False(called);
        Assert.Contains("参数无效", result);
    }

    [Fact]
    public void SummarizeMarksEachStatus()
    {
        var text = TodoTools.Summarize(new[]
        {
            new TodoItem { Content = "已完成项", Status = TodoStatus.Completed },
            new TodoItem { Content = "进行中项", Status = TodoStatus.InProgress },
            new TodoItem { Content = "待开始项", Status = TodoStatus.Pending },
        });

        Assert.Contains("3 项", text);
        Assert.Contains("1 项已完成", text);
        Assert.Contains("1 项进行中", text);
        Assert.Contains("1. [x] 已完成项", text);
        Assert.Contains("2. [>] 进行中项", text);
        Assert.Contains("3. [ ] 待开始项", text);
    }

    // ---- 收尾兜底 ----

    [Fact]
    public void NeedsFinishNudgeOnlyWhenOpenItemsRemain()
    {
        Assert.False(TodoTools.NeedsFinishNudge(Array.Empty<TodoItem>()));
        Assert.False(TodoTools.NeedsFinishNudge(new[]
        {
            new TodoItem { Content = "a", Status = TodoStatus.Completed },
            new TodoItem { Content = "b", Status = TodoStatus.Completed },
        }));
        Assert.True(TodoTools.NeedsFinishNudge(new[]
        {
            new TodoItem { Content = "a", Status = TodoStatus.Completed },
            new TodoItem { Content = "b", Status = TodoStatus.InProgress },
        }));
        Assert.True(TodoTools.NeedsFinishNudge(new[]
        {
            new TodoItem { Content = "a", Status = TodoStatus.Pending },
        }));
    }

    [Fact]
    public void FinishNudgePromptIsPseudoUserAndTranslated()
    {
        var nudge = new ChatMessage { Role = "user", Content = TodoTools.FinishNudgePrompt };
        Assert.True(TimelineRules.IsPseudoUser(nudge));
        var english = Loc.Translate(TodoTools.FinishNudgePrompt, true);
        Assert.StartsWith("[System] ", english);
        Assert.True(TimelineRules.IsPseudoUser(new ChatMessage { Role = "user", Content = english }));
    }

    // ---- 审批口径 ----

    [Fact]
    public void UpdateTodosIsReadOnlyInAllModes()
    {
        var risk = ApprovalPolicy.Assess(TodoTools.Name, null);
        Assert.True(risk.IsReadOnly);
        Assert.False(risk.IsDestructive);
        foreach (var mode in new[] { ApprovalMode.Manual, ApprovalMode.Smart, ApprovalMode.Auto })
            Assert.False(ApprovalPolicy.NeedsApproval(mode, TodoTools.Name, null));
    }

    // ---- 会话存档往返 ----

    [Fact]
    public void ChatSessionRoundTripsTodos()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "待办往返",
                CreatedUtc = DateTime.UtcNow,
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "查一下" } },
                Todos = new List<TodoItem>
                {
                    new() { Content = "看负载", Status = TodoStatus.Completed },
                    new() { Content = "重启", Status = TodoStatus.InProgress },
                },
            });

            var loaded = ChatStore.Load(id);
            Assert.NotNull(loaded);
            Assert.NotNull(loaded!.Todos);
            Assert.Equal(2, loaded.Todos!.Count);
            Assert.Equal("看负载", loaded.Todos[0].Content);
            Assert.True(loaded.Todos[0].IsCompleted);
            Assert.True(loaded.Todos[1].IsInProgress);
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    [Fact]
    public void ChatSessionRoundTripsEmptyTodosAsCleared()
    {
        var id = "test-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            ChatStore.Save(new ChatSession
            {
                Id = id,
                Title = "清空待办",
                Messages = new List<ChatMessage> { new() { Role = "user", Content = "算了" } },
                Todos = new List<TodoItem>(),
            });

            var loaded = ChatStore.Load(id);
            // 空列表必须落盘成非 null:恢复时据此知道「模型/用户清空了」,不能再从历史里捡回旧待办。
            Assert.NotNull(loaded?.Todos);
            Assert.Empty(loaded!.Todos!);
        }
        finally
        {
            ChatStore.Delete(id);
        }
    }

    // ---- 历史重画的轮次判定 ----

    private static ChatMessage User(string text) => new() { Role = "user", Content = text };
    private static ChatMessage Assistant(string? text, bool withTools = false) => new()
    {
        Role = "assistant",
        Content = text,
        ToolCalls = withTools
            ? new List<ToolCall> { Call("run_command", """{"command":"uptime"}""") }
            : null,
    };

    [Theory]
    [InlineData("user", "[系统] 已达单轮步数上限", true)]
    [InlineData("user", "[System] Per-turn step limit reached", true)]
    [InlineData("user", "普通提问", false)]
    [InlineData("user", "[系统]但不带空格", false)]
    [InlineData("assistant", "[系统] 不是用户消息", false)]
    [InlineData("user", null, false)]
    public void PseudoUserOnlyMatchesSystemPrefixedUserMessages(string role, string? content, bool expected)
    {
        Assert.Equal(expected, TimelineRules.IsPseudoUser(new ChatMessage { Role = role, Content = content }));
    }

    [Fact]
    public void FinalAnswerIsLastPlainAssistantContentInTurn()
    {
        var history = new List<ChatMessage>
        {
            User("查负载"),
            Assistant("我先看看", withTools: true),
            new() { Role = "tool", ToolCallId = "t1", Content = "up 3 days" },
            Assistant("负载正常"),
            User("再看看磁盘"),
            Assistant("磁盘充足"),
        };

        Assert.False(TimelineRules.IsFinalAnswer(history, 1)); // 中间回答带工具调用
        Assert.True(TimelineRules.IsFinalAnswer(history, 3));  // 上一轮的收尾纯正文也是它的最终答复
        Assert.True(TimelineRules.IsFinalAnswer(history, 5));  // 收尾纯正文
        Assert.False(TimelineRules.IsFinalAnswer(history, 0)); // 用户消息不是答复
        Assert.False(TimelineRules.IsFinalAnswer(history, 99));
    }

    [Fact]
    public void FinalAnswerRejectsToolCallOrBlankContent()
    {
        var history = new List<ChatMessage>
        {
            User("问"),
            Assistant("", withTools: true),
            Assistant("   "),
            Assistant(null),
        };

        for (var i = 1; i < history.Count; i++)
            Assert.False(TimelineRules.IsFinalAnswer(history, i));
    }

    [Fact]
    public void FinalAnswerIgnoresPseudoUserStepLimitPrompt()
    {
        var history = new List<ChatMessage>
        {
            User("查"),
            Assistant("中间说明", withTools: true),
            new() { Role = "tool", ToolCallId = "t1", Content = "ok" },
            User("[系统] 已达单轮步数上限。请总结。"),
            Assistant("总结:已完成"),
        };

        // 步数上限注入的伪用户提示不打断本轮,总结才是这一轮的最终答复。
        Assert.False(TimelineRules.IsFinalAnswer(history, 1));
        Assert.True(TimelineRules.IsFinalAnswer(history, 4));
    }

    [Fact]
    public void FinalAnswerFalseWhenLaterAssistantContentInSameTurn()
    {
        var history = new List<ChatMessage>
        {
            User("查"),
            Assistant("第一段"),
            Assistant("第二段"),
        };

        Assert.False(TimelineRules.IsFinalAnswer(history, 1));
        Assert.True(TimelineRules.IsFinalAnswer(history, 2));
    }

    // ---- 新增文案 ----

    [Fact]
    public void TimelineAndTodoStringsTranslate()
    {
        Assert.Equal("Processed 7 actions", Loc.Translate("已处理 7 个操作", true));
        Assert.Equal("Todo", Loc.Translate("待办", true));
        Assert.Equal("3/5 completed", Loc.Translate("3/5 已完成", true));
        Assert.Equal("Updated todos", Loc.Translate("已更新待办", true));
    }
}
