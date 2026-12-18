using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalosDesk.Agent;

public sealed class ChatMessage
{
    public string Role { get; set; } = "user";

    /// <summary>发给模型的正文;附件内容也拼在这里。</summary>
    public string? Content { get; set; }

    /// <summary>
    /// 气泡上显示的文字。带附件的提问只在这里写摘要(附件名),正文留在 Content 里,
    /// 不把几万字日志铺到屏幕上。null 表示与 Content 相同。不回传给模型。
    /// </summary>
    public string? Display { get; set; }

    public List<ToolCall>? ToolCalls { get; set; }
    public string? ToolCallId { get; set; }

    /// <summary>思考内容。只用于展示与历史存档,OpenAI 系不回传。</summary>
    public string? Reasoning { get; set; }

    /// <summary>
    /// Claude 的 thinking 内容块原文(JSON 数组)。带工具的多轮里必须原样回传
    /// (含 signature),否则接口拒绝 —— 所以单独存一份,不跟 Reasoning 混。
    /// </summary>
    public string? ThinkingRaw { get; set; }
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

/// <summary>给模型看的工具声明。ParametersJson 是紧凑格式的 JSON Schema。</summary>
public sealed record ToolSpec(string Name, string Description, string Schema)
{
    /// <summary>
    /// 参数 schema。工具声明每一步请求都要重发,而源码里的原文带缩进与换行 ——
    /// 构造时压成一行,一次对话几十步省下的都是白发的字节。
    /// </summary>
    public string ParametersJson { get; } = CompactSchema(Schema);

    private static string CompactSchema(string schema)
    {
        try
        {
            return JsonNode.Parse(string.IsNullOrWhiteSpace(schema) ? "{}" : schema)?.ToJsonString() ?? "{}";
        }
        catch (JsonException)
        {
            // 写错的 schema 留给发请求时暴露,不在这里默默吞成空对象。
            return schema;
        }
    }

    private static readonly JsonSerializerOptions QuoteOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>
    /// 把界面文案翻成当前语言并编码成 JSON 字符串字面量(含两侧引号)。
    /// 工具参数 schema 里的 description 要跟语言走时用它插值 ——
    /// 不能把 Loc.T(...) 直接写进普通 """ 字符串,那只会得到一段文本,
    /// 整个 schema 随之变成非法 JSON,发请求时就会在 BuildPayload 炸掉。
    /// </summary>
    public static string Quote(string text) => JsonSerializer.Serialize(Loc.T(text), QuoteOptions);
}

/// <summary>
/// OpenAI 兼容的 Chat Completions 客户端。
///
/// 只依赖 /chat/completions 这一个接口:国内主流模型(DeepSeek、千问、商汤、Kimi 等)
/// 与各类中转服务都兼容它。思考参数差异由 ThinkingWire 统一装配。
/// </summary>
public sealed class LlmClient : IChatClient
{
    /// <summary>整体超时(非流式)。流式那条不限时,交给链接的 CTS。</summary>
    private static readonly TimeSpan WholeTimeout = TimeSpan.FromSeconds(120);

    private readonly ModelEndpoint _ep;

    public LlmClient(ModelEndpoint ep) => _ep = ep;

    /// <summary>这次的请求走哪条连路:直连,或用户给这个厂商(全局)配的代理设置。</summary>
    private HttpClient Http => ApiTransport.For(_ep.ProxyId, WholeTimeout);

    /// <summary>流式响应可能持续几分钟(长思考),不设 HttpClient 超时。</summary>
    private HttpClient HttpStream => ApiTransport.For(_ep.ProxyId, TimeSpan.Zero);

    public ChatUsage? LastUsage { get; private set; }

    public async Task<ChatMessage> ChatAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<ChatDelta>? onDelta,
        CancellationToken ct)
    {
        // 先把上一轮用量抹掉:重试后这次没带回 usage 时,不能拿旧数字充数。
        LastUsage = null;
        var stream = onDelta is not null;

        // 400/422 且报文指向思考字段时:学习后重建请求重发,最多几轮把不认的字段剪干净。
        // 失败发生在收到响应头之前(流式还没吐过增量),重发不会接出两份。
        for (var attempt = 0; ; attempt++)
        {
            var payload = BuildPayload(messages, tools, stream);
            using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _ep.ApiKey);

            try
            {
                if (!stream)
                {
                    var body = await SendWholeAsync(request, ct);
                    return Parse(body);
                }

                return await SendStreamingAsync(request, onDelta!, ct);
            }
            catch (ChatHttpException ex) when (IsThinkingRejection(ex) && attempt < MaxThinkingAdaptAttempts)
            {
                if (!ThinkingAdapt.TryAdapt(_ep, ex.ResponseBody))
                    throw;
            }
        }
    }

    private const int MaxThinkingAdaptAttempts = 5;

    private static bool IsThinkingRejection(ChatHttpException ex) =>
        ex.StatusCode is 400 or 422;

    public async Task<string> VisionAsync(byte[] png, string prompt, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = _ep.Model,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject { ["type"] = "text", ["text"] = prompt },
                        new JsonObject
                        {
                            ["type"] = "image_url",
                            ["image_url"] = new JsonObject
                            {
                                ["url"] = "data:image/png;base64," + Convert.ToBase64String(png),
                            },
                        },
                    },
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _ep.ApiKey);

        // 读图的 token 不进对话用量:LastUsage 是「本次用量」芯片的数据源。
        var saved = LastUsage;
        try
        {
            var body = await SendWholeAsync(request, ct);
            var reply = Parse(body);
            return string.IsNullOrWhiteSpace(reply.Content) ? "(视觉模型没有返回内容)" : reply.Content!;
        }
        finally
        {
            LastUsage = saved;
        }
    }

    // ---- 请求装配 ----

    private JsonObject BuildPayload(IReadOnlyList<ChatMessage> messages, IReadOnlyList<ToolSpec> tools, bool stream)
    {
        var plan = ThinkingWire.Build(_ep);

        var payload = new JsonObject
        {
            ["model"] = plan.ModelOverride ?? _ep.Model,
            ["messages"] = new JsonArray(messages.Select(m => (JsonNode)Wire(m)).ToArray()),
        };

        if (!plan.DropTemperature)
            payload["temperature"] = 0.2;

        if (plan.Extra is { } extra)
        {
            foreach (var (key, value) in extra)
                payload[key] = value?.DeepClone();
        }

        // 用户给这个模型设了最大输出才带 max_tokens,没设就交给接口默认。
        if (_ep.MaxOutputTokens is > 0)
            payload["max_tokens"] = _ep.MaxOutputTokens.Value;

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

        if (stream)
        {
            payload["stream"] = true;
            // 末尾补一块 usage —— 不开这个,流式拿不到 token 用量。
            payload["stream_options"] = new JsonObject { ["include_usage"] = true };
        }

        return payload;
    }

    private string Endpoint()
    {
        var baseUrl = _ep.BaseUrl.Trim().TrimEnd('/');
        return baseUrl.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/chat/completions";
    }

    private async Task<string> SendWholeAsync(HttpRequestMessage request, CancellationToken ct)
    {
        HttpResponseMessage response;
        try
        {
            response = await Http.SendAsync(request, ct);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("请求模型超时");
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new ChatHttpException((int)response.StatusCode, body, RetryAfter(response));
            return body;
        }
    }

    /// <summary>Retry-After 头(秒)。非数字/日期格式就不认,交给退避默认值。</summary>
    internal static int? RetryAfter(HttpResponseMessage response) =>
        response.Headers.TryGetValues("Retry-After", out var values)
        && int.TryParse(values.FirstOrDefault(), out var seconds)
            ? seconds
            : null;

    // ---- 流式 ----

    private async Task<ChatMessage> SendStreamingAsync(
        HttpRequestMessage request, Action<ChatDelta> onDelta, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(5));

        HttpResponseMessage response;
        try
        {
            response = await HttpStream.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new InvalidOperationException("请求模型超时");
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync(deadline.Token);
                throw new ChatHttpException((int)response.StatusCode, body, RetryAfter(response));
            }

            var result = new ChatMessage { Role = "assistant" };
            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var toolCalls = new SortedDictionary<int, ToolCall>();

            await foreach (var data in SseReader.DataAsync(response, deadline.Token))
            {
                if (data == "[DONE]")
                    break;

                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;

                if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
                    LastUsage = ReadUsage(usage);

                if (!root.TryGetProperty("choices", out var choices) || choices.GetArrayLength() == 0)
                    continue;

                if (!choices[0].TryGetProperty("delta", out var delta))
                    continue;

                if (delta.TryGetProperty("content", out var text) && text.ValueKind == JsonValueKind.String)
                {
                    var piece = text.GetString();
                    if (!string.IsNullOrEmpty(piece))
                    {
                        content.Append(piece);
                        onDelta(new ChatDelta(piece, null));
                    }
                }

                if (ReadReasoning(delta) is { Length: > 0 } thought)
                {
                    reasoning.Append(thought);
                    onDelta(new ChatDelta(null, thought));
                }

                if (delta.TryGetProperty("tool_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    AccumulateToolDeltas(calls, toolCalls);
            }

            result.Content = content.Length > 0 ? content.ToString() : null;
            result.Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null;
            if (toolCalls.Count > 0)
                result.ToolCalls = toolCalls.Values.ToList();
            return result;
        }
    }

    /// <summary>
    /// 工具调用的流式增量:按 index 归位,id/name 只在第一块给,
    /// arguments 是一片片续传的 JSON 文本,拼起来才是完整参数。
    /// </summary>
    internal static void AccumulateToolDeltas(JsonElement calls, SortedDictionary<int, ToolCall> into)
    {
        foreach (var call in calls.EnumerateArray())
        {
            var index = call.TryGetProperty("index", out var i) && i.TryGetInt32(out var n) ? n : 0;
            if (!into.TryGetValue(index, out var slot))
            {
                slot = new ToolCall();
                into[index] = slot;
            }

            if (call.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String)
                slot.Id = id.GetString() ?? "";

            if (!call.TryGetProperty("function", out var fn))
                continue;

            if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                slot.Function.Name += name.GetString();

            if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                slot.Function.Arguments += args.GetString();
        }
    }

    private static ChatUsage? ReadUsage(JsonElement usage)
    {
        var prompt = usage.TryGetProperty("prompt_tokens", out var p) && p.TryGetInt32(out var pv) ? pv : 0;
        var completion = usage.TryGetProperty("completion_tokens", out var c) && c.TryGetInt32(out var cv) ? cv : 0;
        return prompt == 0 && completion == 0 ? null : new ChatUsage(prompt, completion);
    }

    /// <summary>
    /// 思考字段的别名表。OpenAI 系中转常见 reasoning_content(DeepSeek/千问),
    /// 部分服务用 reasoning(OpenRouter 系)或 thinking;按序取第一个非空字符串。
    /// </summary>
    private static readonly string[] ReasoningFields = { "reasoning_content", "reasoning", "thinking" };

    /// <summary>从 message / delta 节点读思考文本。非字符串与空串都跳过,继续看下一个别名。</summary>
    internal static string? ReadReasoning(JsonElement node)
    {
        foreach (var field in ReasoningFields)
        {
            if (!node.TryGetProperty(field, out var value) || value.ValueKind != JsonValueKind.String)
                continue;
            var text = value.GetString();
            if (!string.IsNullOrEmpty(text))
                return text;
        }
        return null;
    }

    // ---- 整包解析 ----

    internal static ChatMessage Parse(string body)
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

        if (ReadReasoning(message) is { Length: > 0 } thought)
            result.Reasoning = thought;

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
    /// 塞空字符串会被部分服务判成格式错误。Reasoning 不回传。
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
}