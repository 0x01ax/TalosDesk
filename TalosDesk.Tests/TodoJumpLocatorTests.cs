using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 点击任务点跳转定位:优先落回该任务第一次进入 in_progress 的对话片段。
/// </summary>
public class TodoJumpLocatorTests
{
    private static ChatMessage User(string text) => new() { Role = "user", Content = text };

    private static ChatMessage TodoUpdate(string content, string status, string id) => new()
    {
        Role = "assistant",
        ToolCalls =
        [
            new ToolCall
            {
                Id = id,
                Function = new FunctionCall
                {
                    Name = TodoTools.Name,
                    Arguments = $$"""{"items":[{"content":{{System.Text.Json.JsonSerializer.Serialize(content)}},"status":"{{status}}"}]}""",
                },
            },
        ],
    };

    [Fact]
    public void CompletedTaskJumpsBackToItsFirstInProgressUpdate()
    {
        var history = new List<ChatMessage>
        {
            User("帮我排查"),
            TodoUpdate("收集日志", TodoStatus.Pending, "a"),        // 1
            new() { Role = "tool", ToolCallId = "a", Content = "ok" },
            TodoUpdate("收集日志", TodoStatus.InProgress, "b"),       // 3
            new() { Role = "tool", ToolCallId = "b", Content = "ok" },
            TodoUpdate("收集日志", TodoStatus.Completed, "c"),        // 5
            new() { Role = "assistant", Content = "已完成" },
        };

        Assert.Equal(3, TodoJumpLocator.FindTargetIndex(history, new TodoItem
        {
            Content = "收集日志",
            Status = TodoStatus.Completed,
        }));
    }

    [Fact]
    public void TaskWithoutInProgressFallsBackToFirstContainingTodoUpdate()
    {
        var history = new List<ChatMessage>
        {
            TodoUpdate("重启网关", TodoStatus.Pending, "a"),          // 0
            TodoUpdate("重启网关", TodoStatus.Completed, "b"),        // 1
        };

        Assert.Equal(0, TodoJumpLocator.FindTargetIndex(history, new TodoItem
        {
            Content = " 重启网关 ",
            Status = TodoStatus.Completed,
        }));
    }

    [Fact]
    public void FallsBackToAssistantTextContainingTaskWhenNoTodoCallMatches()
    {
        var history = new List<ChatMessage>
        {
            User("直接改配置"),
            new() { Role = "assistant", Content = "下面开始调整网卡参数" },
        };

        Assert.Equal(1, TodoJumpLocator.FindTargetIndex(history, new TodoItem
        {
            Content = "调整网卡参数",
            Status = TodoStatus.Completed,
        }));
    }

    [Fact]
    public void ReturnsMinusOneWhenTaskNotFoundAnywhere()
    {
        var history = new List<ChatMessage>
        {
            User("查一下"),
            new() { Role = "assistant", Content = "好的" },
        };

        Assert.Equal(-1, TodoJumpLocator.FindTargetIndex(history, new TodoItem { Content = "不存在任务" }));
        Assert.Equal(-1, TodoJumpLocator.FindTargetIndex(history, new TodoItem { Content = "   " }));
    }
}
