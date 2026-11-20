using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalosDesk.Agent;

/// <summary>
/// Claude Messages 协议的报文互转。纯函数,单独钉测试。
///
/// 与 OpenAI 的三处形状差异:
/// ① system 不进 messages,是请求体顶层独立字段;
/// ② 内容全是块(text / thinking / tool_use / tool_result),工具结果放在 user  turn;
/// ③ 开思考带工具时,assistant 的 thinking 块(含 signature)必须原样回传。
/// </summary>
internal static class ClaudeWire
{
    /// <summary>把内部历史转成 Messages 数组,system 提示词单独拎出来。</summary>
    public static (JsonArray Messages, string? System) BuildMessages(IReadOnlyList<ChatMessage> history)
    {
        var system = new List<string>();
        var messages = new JsonArray();

        foreach (var message in history)
        {
            switch (message.Role)
            {
                case "system":
                    if (!string.IsNullOrWhiteSpace(message.Content))
                        system.Add(message.Content!);
                    continue;

                case "assistant":
                    var assistant = AssistantBlocks(message);
                    if (assistant.Count > 0)
                        messages.Add(new JsonObject { ["role"] = "assistant", ["content"] = assistant });
                    continue;

                case "tool":
                    var result = new JsonObject
                    {
                        ["type"] = "tool_result",
                        ["tool_use_id"] = message.ToolCallId ?? "",
                        ["content"] = message.Content ?? "",
                    };
                    AppendUserBlock(messages, result);
                    continue;

                default:
                    AppendUserBlock(messages, new JsonObject
                    {
                        ["type"] = "text",
                        ["text"] = message.Content ?? "",
                    });
                    continue;
            }
        }

        return (messages, system.Count > 0 ? string.Join("\n\n", system) : null);
    }

    /// <summary>
    /// user 块追加:上一条已经是 user 就并进它的 content 数组 ——
    /// Claude 要求角色交替,连续多条 tool 结果必须合成一个 user turn。
    /// </summary>
    private static void AppendUserBlock(JsonArray messages, JsonObject block)
    {
        if (messages.Count > 0 && messages[^1] is JsonObject last && (string?)last["role"] == "user")
        {
            ((JsonArray)last["content"]!).Add(block);
            return;
        }

        messages.Add(new JsonObject
        {
            ["role"] = "user",
            ["content"] = new JsonArray { block },
        });
    }

    private static JsonArray AssistantBlocks(ChatMessage message)
    {
        var blocks = new JsonArray();

        // thinking 块原文回传(含 signature)—— 少了它,带工具的下一轮直接 400。
        if (!string.IsNullOrWhiteSpace(message.ThinkingRaw))
        {
            try
            {
                if (JsonNode.Parse(message.ThinkingRaw!) is JsonArray raw)
                {
                    foreach (var node in raw)
                    {
                        if (node is not null)
                            blocks.Add(node.DeepClone());
                    }
                }
            }
            catch (JsonException)
            {
                // 存档损坏就当没有思考块,正文和工具调用照常回传。
            }
        }

        if (!string.IsNullOrEmpty(message.Content))
            blocks.Add(new JsonObject { ["type"] = "text", ["text"] = message.Content });

        if (message.ToolCalls is { Count: > 0 })
        {
            foreach (var call in message.ToolCalls)
            {
                JsonNode input;
                try
                {
                    input = JsonNode.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                        ? "{}"
                        : call.Function.Arguments) ?? new JsonObject();
                }
                catch (JsonException)
                {
                    input = new JsonObject();
                }

                blocks.Add(new JsonObject
                {
                    ["type"] = "tool_use",
                    ["id"] = call.Id,
                    ["name"] = call.Function.Name,
                    ["input"] = input,
                });
            }
        }

        return blocks;
    }

    /// <summary>工具声明:Claude 用 input_schema,不是 OpenAI 的 function.parameters 套壳。</summary>
    public static JsonArray BuildTools(IReadOnlyList<ToolSpec> tools)
    {
        var array = new JsonArray();
        foreach (var tool in tools)
        {
            array.Add(new JsonObject
            {
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["input_schema"] = JsonNode.Parse(tool.ParametersJson),
            });
        }
        return array;
    }
}