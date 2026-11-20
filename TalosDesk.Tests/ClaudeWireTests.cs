using System.Text.Json.Nodes;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Claude Messages 报文互转:system 独立、内容块、角色交替、thinking 原样回传。
/// 这几处形状错了接口直接 400,全部钉死。
/// </summary>
public class ClaudeWireTests
{
    [Fact]
    public void SystemPromptIsLiftedOutOfMessages()
    {
        var (messages, system) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage { Role = "system", Content = "你是运维助手" },
            new ChatMessage { Role = "user", Content = "看看负载" },
        });

        Assert.Equal("你是运维助手", system);
        Assert.Single(messages);
        var user = (JsonObject)messages[0]!;
        Assert.Equal("user", (string?)user["role"]);
        Assert.Equal("text", (string?)((JsonArray)user["content"]!)[0]!["type"]);
        Assert.Equal("看看负载", (string?)((JsonArray)user["content"]!)[0]!["text"]);
    }

    [Fact]
    public void MultipleSystemMessagesAreJoined()
    {
        var (_, system) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage { Role = "system", Content = "甲" },
            new ChatMessage { Role = "system", Content = "乙" },
        });

        Assert.Equal("甲\n\n乙", system);
    }

    [Fact]
    public void ConsecutiveToolResultsMergeIntoOneUserTurn()
    {
        // Claude 要求角色交替:两条 tool 结果必须并进同一个 user turn。
        var (messages, _) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage { Role = "user", Content = "查两台机器" },
            new ChatMessage
            {
                Role = "assistant",
                ToolCalls = new List<ToolCall>
                {
                    new() { Id = "t1", Function = new FunctionCall { Name = "run_command", Arguments = """{"command":"uptime"}""" } },
                    new() { Id = "t2", Function = new FunctionCall { Name = "run_command", Arguments = """{"command":"df -h"}""" } },
                },
            },
            new ChatMessage { Role = "tool", ToolCallId = "t1", Content = "up 3 days" },
            new ChatMessage { Role = "tool", ToolCallId = "t2", Content = "/dev/sda1 40%" },
        });

        Assert.Equal(3, messages.Count);
        Assert.Equal("user", (string?)((JsonObject)messages[0]!)["role"]);
        Assert.Equal("assistant", (string?)((JsonObject)messages[1]!)["role"]);

        var last = (JsonObject)messages[2]!;
        Assert.Equal("user", (string?)last["role"]);
        var blocks = (JsonArray)last["content"]!;
        Assert.Equal(2, blocks.Count);
        Assert.Equal("tool_result", (string?)blocks[0]!["type"]);
        Assert.Equal("t1", (string?)blocks[0]!["tool_use_id"]);
        Assert.Equal("t2", (string?)blocks[1]!["tool_use_id"]);
    }

    [Fact]
    public void AssistantToolCallsBecomeToolUseBlocksWithParsedInput()
    {
        var (messages, _) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage
            {
                Role = "assistant",
                Content = "我来执行",
                ToolCalls = new List<ToolCall>
                {
                    new() { Id = "t1", Function = new FunctionCall { Name = "run_command", Arguments = """{"command":"ls"}""" } },
                },
            },
        });

        var blocks = (JsonArray)((JsonObject)messages[0]!)["content"]!;
        Assert.Equal("text", (string?)blocks[0]!["type"]);
        var toolUse = (JsonObject)blocks[1]!;
        Assert.Equal("tool_use", (string?)toolUse["type"]);
        Assert.Equal("t1", (string?)toolUse["id"]);
        Assert.Equal("run_command", (string?)toolUse["name"]);
        Assert.Equal("ls", (string?)toolUse["input"]!["command"]);
    }

    [Fact]
    public void ThinkingRawIsPassedThroughWithSignature()
    {
        // 开思考带工具时,thinking 块(含 signature)必须原样回传,否则下一轮 400。
        var raw = """[{"type":"thinking","thinking":"先看负载","signature":"EqQB-c2ln"}]""";
        var (messages, _) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage
            {
                Role = "assistant",
                ThinkingRaw = raw,
                ToolCalls = new List<ToolCall>
                {
                    new() { Id = "t1", Function = new FunctionCall { Name = "read_terminal", Arguments = "{}" } },
                },
            },
        });

        var blocks = (JsonArray)((JsonObject)messages[0]!)["content"]!;
        Assert.Equal("thinking", (string?)blocks[0]!["type"]);
        Assert.Equal("先看负载", (string?)blocks[0]!["thinking"]);
        Assert.Equal("EqQB-c2ln", (string?)blocks[0]!["signature"]);
        Assert.Equal("tool_use", (string?)blocks[1]!["type"]);
    }

    [Fact]
    public void CorruptThinkingRawIsIgnoredNotThrown()
    {
        var (messages, _) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage { Role = "assistant", ThinkingRaw = "{坏掉的", Content = "正文还在" },
        });

        var blocks = (JsonArray)((JsonObject)messages[0]!)["content"]!;
        Assert.Single(blocks);
        Assert.Equal("正文还在", (string?)blocks[0]!["text"]);
    }

    [Fact]
    public void EmptyAssistantMessageIsDropped()
    {
        var (messages, _) = ClaudeWire.BuildMessages(new[]
        {
            new ChatMessage { Role = "user", Content = "问" },
            new ChatMessage { Role = "assistant" },
        });

        Assert.Single(messages);
    }

    [Fact]
    public void ToolsUseInputSchemaNotFunctionWrapper()
    {
        var tools = ClaudeWire.BuildTools(new[]
        {
            new ToolSpec("run_command", "执行命令", """{"type":"object","properties":{"command":{"type":"string"}}}"""),
        });

        var tool = (JsonObject)tools[0]!;
        Assert.Equal("run_command", (string?)tool["name"]);
        Assert.Equal("执行命令", (string?)tool["description"]);
        Assert.Equal("object", (string?)tool["input_schema"]!["type"]);
        Assert.Null(tool["function"]);
    }
}