using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalosDesk.Agent;

public sealed class ChatMessage
{
    public string Role { get; set; } = "user";
    public string? Content { get; set; }
    public List<ToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }
}

public sealed class ToolCall
{
    public string Id { get; set; } = "";
    public FunctionCall Function { get; set; } = new();
}

public sealed class FunctionCall
{
    public string Name { get; set; } = "";
    public string Arguments { get; set; } = "";
}

/// <summary>给模型看的工具声明。ParametersJson 是 JSON Schema。</summary>
public sealed record ToolSpec(string Name, string Description, string ParametersJson);

/// <summary>
/// OpenAI 兼容的 Chat Completions 客户端。
///
/// 只依赖 /chat/completions 这一个接口:国内主流模型(DeepSeek、通义、Kimi 等)与
/// 各类中转服务都兼容它,不为一两家再写一套适配层。
/// </summary>
public sealed class LlmClient
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(120) };

    private readonly Settings _settings;

    public LlmClient(Settings settings) => _settings = settings;

    public async Task<ChatMessage> ChatAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = _settings.Model,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)Wire(m)).ToArray()),
            ["temperature"] = 0.2,
        };

        if (tools.Count > 0)
        {
            var specs = new JsonArray();
            foreach (var tool in tools)
            {
                specs.Add(new JsonObject
                {
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = tool.Name,
                        ["description"] = tool.Description,
                        ["parameters"] = JsonNode.Parse(tool.ParametersJson),
                    },
                });
            }
            payload["tools"] = specs;
            payload["tool_choice"] = "auto";
        }

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint());
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _settings.ApiKey);
        request.Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");

        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("请求模型超时");
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"模型返回 {(int)response.StatusCode}: {Shorten(body)}");

        return Parse(body);
    }

    private string Endpoint()
    {
        var baseUrl = _settings.BaseUrl.Trim().TrimEnd('/');
        return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";
    }

    private static ChatMessage Parse(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
            throw new InvalidOperationException("模型没有返回候选结果");
        if (!choices[0].TryGetProperty("message", out var message))
            throw new InvalidOperationException("模型返回里没有 message");

        var result = new ChatMessage { Role = "assistant" };

        if (message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
            result.Content = content.GetString();

        if (message.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
        {
            result.ToolCalls = new List<ToolCall>();
            foreach (var call in calls.EnumerateArray())
            {
                if (!call.TryGetProperty("function", out var fn))
                    continue;

                result.ToolCalls.Add(new ToolCall
                {
                    Id = call.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    Function = new FunctionCall
                    {
                        Name = fn.TryGetProperty("name", out var name) ? name.GetString() ?? "" : "",
                        Arguments = fn.TryGetProperty("arguments", out var args) ? args.GetString() ?? "" : "",
                    },
                });
            }
        }

        return result;
    }

    /// <summary>
    /// 回给模型的 assistant 消息。有 tool_calls 时 content 必须是 null,
    /// 塞空字符串会被部分服务判成格式错误。
    /// </summary>
    private static JsonObject Wire(ChatMessage message)
    {
        var node = new JsonObject { ["role"] = message.Role };

        if (message.Content is not null)
            node["content"] = message.Content;
        else
            node["content"] = message.ToolCalls is null ? "" : null;

        if (message.ToolCallId is not null)
            node["tool_call_id"] = message.ToolCallId;

        if (message.ToolCalls is { Count: > 0 })
        {
            var calls = new JsonArray();
            foreach (var call in message.ToolCalls)
            {
                calls.Add(new JsonObject
                {
                    ["id"] = call.Id,
                    ["type"] = "function",
                    ["function"] = new JsonObject
                    {
                        ["name"] = call.Function.Name,
                        ["arguments"] = call.Function.Arguments,
                    },
                });
            }
            node["tool_calls"] = calls;
        }

        return node;
    }

    private static string Shorten(string text) =>
        text.Length <= 400 ? text : text[..400] + "…";
}
