using System.IO;
using System.Net.Http;
using System.Runtime.CompilerServices;

namespace TalosDesk.Agent;

/// <summary>流式增量:正文或思考内容,一次一小段。</summary>
public sealed record ChatDelta(string? Text, string? Thinking);

/// <summary>一次请求的 token 用量(接口给了才有)。</summary>
public sealed record ChatUsage(int PromptTokens, int CompletionTokens);

/// <summary>
/// 模型接口回了非成功状态码。带状态码才能让上层分清:
/// 429/5xx 是瞬时错误可退避重试,401/400 是配置/请求问题重试也没用。
/// </summary>
public sealed class ChatHttpException : Exception
{
    public int StatusCode { get; }

    /// <summary>服务端返回的完整错误报文(不被提示用的截断影响,自适应学习要读枚举与字段名)。</summary>
    public string ResponseBody { get; }

    /// <summary>服务端 Retry-After 头(秒),给了就优先听它的。</summary>
    public int? RetryAfterSeconds { get; }

    public ChatHttpException(int statusCode, string body, int? retryAfterSeconds = null)
        : base($"模型返回 {statusCode}: {Shorten(body)}")
    {
        StatusCode = statusCode;
        ResponseBody = body;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public bool IsTransient => StatusCode == 429 || StatusCode >= 500;

    private static string Shorten(string body) =>
        body.Length <= 400 ? body : body[..400] + "…";
}

/// <summary>
/// 瞬时错误重试的判定与延时,纯函数钉测试。
/// 只在还没收到任何流式增量时才能重 —— 半截回答已经上屏,重发会接出两份。
/// </summary>
public static class ChatRetry
{
    public const int MaxAttempts = 3;

    /// <summary>限流/服务端错误/网络层异常算瞬时;超时不算(已经白等了一轮,再等代价太大)。</summary>
    public static bool IsTransient(Exception ex) =>
        ex is ChatHttpException { IsTransient: true }
        || ex is HttpRequestException
        || ex is System.IO.IOException;

    /// <summary>退避延时:服务端 Retry-After 优先(夹在 1~30 秒),否则 1s/3s 递增。</summary>
    public static TimeSpan DelayFor(int attempt, int? retryAfterSeconds) =>
        retryAfterSeconds is int ra and > 0
            ? TimeSpan.FromSeconds(Math.Clamp(ra, 1, 30))
            : TimeSpan.FromSeconds(attempt <= 1 ? 1 : 3);
}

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