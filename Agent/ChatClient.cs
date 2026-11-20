using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;

namespace TalosDesk.Agent;

/// <summary>流式增量:正文或思考内容,一次一小段。</summary>
public sealed record ChatDelta(string? Text, string? Thinking);

/// <summary>一次请求的 token 用量(接口给了才有)。</summary>
public sealed record ChatUsage(int PromptTokens, int CompletionTokens);

/// <summary>
/// 对话客户端的统一形状。OpenAI 兼容与 Anthropic 协议各一个实现,
/// 面板只认这个接口 —— 换厂商换协议都不用动对话循环。
/// </summary>
public interface IChatClient
{
    /// <summary>
    /// 一轮对话。onDelta 非空时走流式(边收边回调);为空走整包。
    /// 工具调用在返回值里,思考内容在 Reasoning 字段(只展示,不回传)。
    /// </summary>
    Task<ChatMessage> ChatAsync(
        IReadOnlyList<ChatMessage> messages,
        IReadOnlyList<ToolSpec> tools,
        Action<ChatDelta>? onDelta,
        CancellationToken ct);

    /// <summary>
    /// 看一张图:把 PNG 交给视觉模型,按 prompt 返回文字描述。
    /// RDP/VNC 的屏幕理解走这里 —— 主模型可以是任意纯文本模型。
    /// </summary>
    Task<string> VisionAsync(byte[] png, string prompt, CancellationToken ct);

    /// <summary>最近一次请求的用量。流式结束时才有。</summary>
    ChatUsage? LastUsage { get; }
}

public static class ChatClients
{
    public static IChatClient Create(ModelEndpoint ep) =>
        ep.Format == ChatFormat.Anthropic ? new ClaudeClient(ep) : new LlmClient(ep);
}

/// <summary>
/// SSE 读取:只取 data: 行。OpenAI 与 Claude 的流都是这个信封,
/// 差异在 data 里的 JSON 形状,由各客户端自己解。
/// </summary>
internal static class SseReader
{
    public static async IAsyncEnumerable<string> DataAsync(
        HttpResponseMessage response,
        [EnumeratorCancellation] CancellationToken ct)
    {
        using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var reader = new StreamReader(stream);

        while (true)
        {
            var line = await reader.ReadLineAsync(ct);
            if (line is null)
                yield break;

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                var data = line[5..].Trim();
                if (data.Length > 0)
                    yield return data;
            }
        }
    }
}