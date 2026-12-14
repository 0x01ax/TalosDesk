using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalosDesk.Agent;

/// <summary>
/// Anthropic Messages 协议客户端(/v1/messages)。
///
/// 报文形状与 OpenAI 完全不同:system 独立、内容块协议、工具走 tool_use/tool_result、
/// 思考走 thinking 块。互转逻辑在 ClaudeWire(纯函数),这里只管收发与流式拼装。
/// </summary>
public sealed class ClaudeClient : IChatClient
{
    private static readonly TimeSpan WholeTimeout = TimeSpan.FromSeconds(120);

    private readonly ModelEndpoint _ep;

    public ClaudeClient(ModelEndpoint ep) => _ep = ep;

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
        var (wire, system) = ClaudeWire.BuildMessages(messages);
        var plan = ThinkingWire.Build(_ep);

        // Claude 必填 max_tokens;开思考时要在预算之上再留输出余量。
        // 用户设了最大输出就尽量用它的,但不得低于思考预算+余量,否则接口拒。
        var maxTokens = plan.ClaudeBudget is { } budget
            ? Math.Max(budget + 4096, _ep.MaxOutputTokens ?? 0)
            : (_ep.MaxOutputTokens is > 0 ? _ep.MaxOutputTokens.Value : 8192);

        var payload = new JsonObject
        {
            ["model"] = plan.ModelOverride ?? _ep.Model,
            ["max_tokens"] = maxTokens,
            ["messages"] = wire,
        };

        if (system is not null)
            payload["system"] = system;

        if (!plan.DropTemperature)
            payload["temperature"] = 0.2;

        if (plan.ClaudeBudget is { } thinkBudget)
        {
            payload["thinking"] = new JsonObject
            {
                ["type"] = "enabled",
                ["budget_tokens"] = thinkBudget,
            };
        }

        if (tools.Count > 0)
            payload["tools"] = ClaudeWire.BuildTools(tools);

        if (onDelta is not null)
            payload["stream"] = true;

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _ep.ApiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        if (onDelta is null)
        {
            var body = await SendWholeAsync(request, ct);
            return ParseWhole(body);
        }

        return await SendStreamingAsync(request, onDelta, ct);
    }

    public async Task<string> VisionAsync(byte[] png, string prompt, CancellationToken ct)
    {
        var payload = new JsonObject
        {
            ["model"] = _ep.Model,
            ["max_tokens"] = 4096,
            ["messages"] = new JsonArray
            {
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = new JsonArray
                    {
                        new JsonObject
                        {
                            ["type"] = "image",
                            ["source"] = new JsonObject
                            {
                                ["type"] = "base64",
                                ["media_type"] = "image/png",
                                ["data"] = Convert.ToBase64String(png),
                            },
                        },
                        new JsonObject { ["type"] = "text", ["text"] = prompt },
                    },
                },
            },
        };

        using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint())
        {
            Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        request.Headers.TryAddWithoutValidation("x-api-key", _ep.ApiKey);
        request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");

        // 读图的 token 不进对话用量:LastUsage 是「本次用量」芯片的数据源。
        var saved = LastUsage;
        try
        {
            var body = await SendWholeAsync(request, ct);
            var reply = ParseWhole(body);
            return string.IsNullOrWhiteSpace(reply.Content) ? "(视觉模型没有返回内容)" : reply.Content!;
        }
        finally
        {
            LastUsage = saved;
        }
    }

    private string Endpoint()
    {
        var baseUrl = _ep.BaseUrl.Trim().TrimEnd('/');
        return baseUrl.EndsWith("/messages", StringComparison.OrdinalIgnoreCase)
            ? baseUrl
            : baseUrl + "/messages";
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
                throw new ChatHttpException((int)response.StatusCode, Shorten(body), LlmClient.RetryAfter(response));
            return body;
        }
    }

    // ---- 整包 ----

    private ChatMessage ParseWhole(string body)
    {
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        var result = new ChatMessage { Role = "assistant" };
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var thinkingRaw = new JsonArray();
        var calls = new List<ToolCall>();

        if (root.TryGetProperty("content", out var blocks) && blocks.ValueKind == JsonValueKind.Array)
        {
            foreach (var block in blocks.EnumerateArray())
            {
                var type = block.GetProperty("type").GetString() ?? "";
                switch (type)
                {
                    case "text":
                        content.Append(block.GetProperty("text").GetString());
                        break;
                    case "thinking":
                        reasoning.Append(block.GetProperty("thinking").GetString());
                        thinkingRaw.Add(JsonNode.Parse(block.GetRawText()));
                        break;
                    case "tool_use":
                        calls.Add(new ToolCall
                        {
                            Id = block.GetProperty("id").GetString() ?? "",
                            Function = new FunctionCall
                            {
                                Name = block.GetProperty("name").GetString() ?? "",
                                Arguments = block.TryGetProperty("input", out var input) ? input.GetRawText() : "{}",
                            },
                        });
                        break;
                }
            }
        }

        result.Content = content.Length > 0 ? content.ToString() : null;
        result.Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null;
        result.ThinkingRaw = thinkingRaw.Count > 0 ? thinkingRaw.ToJsonString() : null;
        if (calls.Count > 0)
            result.ToolCalls = calls;

        if (root.TryGetProperty("usage", out var usage))
            LastUsage = ReadUsage(usage, 0);

        return result;
    }

    // ---- 流式 ----

    /// <summary>一个内容块的拼装状态。Claude 的流按 index 交错送多个块。</summary>
    private sealed class BlockState
    {
        public string Type = "";
        public string Id = "";
        public string Name = "";
        public readonly StringBuilder Text = new();
        public readonly StringBuilder Thinking = new();
        public readonly StringBuilder Signature = new();
        public readonly StringBuilder Json = new();
    }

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
                throw new ChatHttpException((int)response.StatusCode, Shorten(body), LlmClient.RetryAfter(response));
            }

            var result = new ChatMessage { Role = "assistant" };
            var content = new StringBuilder();
            var reasoning = new StringBuilder();
            var thinkingRaw = new JsonArray();
            var calls = new List<ToolCall>();
            var blocks = new Dictionary<int, BlockState>();
            var inputTokens = 0;
            var outputTokens = 0;

            await foreach (var data in SseReader.DataAsync(response, deadline.Token))
            {
                using var doc = JsonDocument.Parse(data);
                var root = doc.RootElement;
                var type = root.GetProperty("type").GetString() ?? "";

                switch (type)
                {
                    case "message_start":
                        if (root.TryGetProperty("message", out var msg)
                            && msg.TryGetProperty("usage", out var startUsage)
                            && startUsage.TryGetProperty("input_tokens", out var it) && it.TryGetInt32(out var itv))
                            inputTokens = itv;
                        break;

                    case "content_block_start":
                        var index = root.GetProperty("index").GetInt32();
                        var block = root.GetProperty("content_block");
                        var state = new BlockState { Type = block.GetProperty("type").GetString() ?? "" };
                        if (state.Type == "tool_use")
                        {
                            state.Id = block.GetProperty("id").GetString() ?? "";
                            state.Name = block.GetProperty("name").GetString() ?? "";
                        }
                        blocks[index] = state;
                        break;

                    case "content_block_delta":
                        var di = root.GetProperty("index").GetInt32();
                        if (!blocks.TryGetValue(di, out var target))
                            break;
                        var delta = root.GetProperty("delta");
                        var deltaType = delta.GetProperty("type").GetString() ?? "";
                        switch (deltaType)
                        {
                            case "text_delta":
                                var piece = delta.GetProperty("text").GetString();
                                if (!string.IsNullOrEmpty(piece))
                                {
                                    target.Text.Append(piece);
                                    content.Append(piece);
                                    onDelta(new ChatDelta(piece, null));
                                }
                                break;
                            case "thinking_delta":
                                var thought = delta.GetProperty("thinking").GetString();
                                if (!string.IsNullOrEmpty(thought))
                                {
                                    target.Thinking.Append(thought);
                                    reasoning.Append(thought);
                                    onDelta(new ChatDelta(null, thought));
                                }
                                break;
                            case "signature_delta":
                                target.Signature.Append(delta.GetProperty("signature").GetString());
                                break;
                            case "input_json_delta":
                                target.Json.Append(delta.GetProperty("partial_json").GetString());
                                break;
                        }
                        break;

                    case "content_block_stop":
                        var si = root.GetProperty("index").GetInt32();
                        if (!blocks.TryGetValue(si, out var done))
                            break;
                        if (done.Type == "thinking")
                        {
                            thinkingRaw.Add(new JsonObject
                            {
                                ["type"] = "thinking",
                                ["thinking"] = done.Thinking.ToString(),
                                ["signature"] = done.Signature.ToString(),
                            });
                        }
                        else if (done.Type == "tool_use")
                        {
                            calls.Add(new ToolCall
                            {
                                Id = done.Id,
                                Function = new FunctionCall
                                {
                                    Name = done.Name,
                                    Arguments = done.Json.Length > 0 ? done.Json.ToString() : "{}",
                                },
                            });
                        }
                        blocks.Remove(si);
                        break;

                    case "message_delta":
                        if (root.TryGetProperty("usage", out var deltaUsage)
                            && deltaUsage.TryGetProperty("output_tokens", out var ot) && ot.TryGetInt32(out var otv))
                            outputTokens = otv;
                        break;

                    case "error":
                        var errorText = root.TryGetProperty("error", out var err)
                            ? err.GetProperty("message").GetString()
                            : null;
                        throw new InvalidOperationException("模型流中断: " + (errorText ?? data));
                }
            }

            result.Content = content.Length > 0 ? content.ToString() : null;
            result.Reasoning = reasoning.Length > 0 ? reasoning.ToString() : null;
            result.ThinkingRaw = thinkingRaw.Count > 0 ? thinkingRaw.ToJsonString() : null;
            if (calls.Count > 0)
                result.ToolCalls = calls;
            if (inputTokens > 0 || outputTokens > 0)
                LastUsage = new ChatUsage(inputTokens, outputTokens);
            return result;
        }
    }

    private static ChatUsage? ReadUsage(JsonElement usage, int fallbackOutput)
    {
        var input = usage.TryGetProperty("input_tokens", out var i) && i.TryGetInt32(out var iv) ? iv : 0;
        var output = usage.TryGetProperty("output_tokens", out var o) && o.TryGetInt32(out var ov) ? ov : fallbackOutput;
        return input == 0 && output == 0 ? null : new ChatUsage(input, output);
    }

    private static string Shorten(string text) =>
        text.Length <= 400 ? text : text[..400] + "…";
}