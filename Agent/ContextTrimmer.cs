namespace TalosDesk.Agent;

/// <summary>
/// 上下文窗口裁剪。把历史压进模型能吃的 token 预算里,免得长对话直接超限被接口拒。
///
/// 安全边界:只从最前面丢「纯文本」消息(user、或不带工具调用的 assistant),
/// 一旦碰到工具相关消息(带 ToolCalls 或 ToolCallId)就停手 —— 否则会拆散
/// tool_call 与它的 tool 结果,OpenAI/Anthropic 都会因孤儿 tool_call_id 报错。
///
/// 纯函数,不碰网络,钉测试。
/// </summary>
public static class ContextTrimmer
{
    /// <summary>没设最大输出时,给回复预留的余量,别把窗口全塞满输入。</summary>
    private const int DefaultOutputReserve = 4096;

    /// <summary>
    /// 估算一段文本的 token 数。中日韩字符基本一字一 token,其余按 4 字符≈1 token,
    /// 宁可高估也不要低估(低估会漏裁导致真超限)。
    /// </summary>
    public static int EstimateTokens(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var wide = 0;
        var narrow = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x2E80)
                wide++;
            else
                narrow++;
        }

        return wide + (narrow + 3) / 4;
    }

    private static int MessageTokens(ChatMessage m) =>
        EstimateTokens(m.Content) + EstimateTokens(m.Reasoning);

    /// <summary>这条能不能安全丢掉:纯 user,或不带任何工具关联的 assistant。</summary>
    private static bool Trimmable(ChatMessage m) =>
        m.ToolCallId is null
        && (m.ToolCalls is not { Count: > 0 })
        && (m.Role == "user" || (m.Role == "assistant" && m.ToolCalls is null));

    /// <summary>
    /// 按上下文窗口裁剪历史,返回要发出去的消息(不含 system)。
    /// contextWindow 为空或 ≤0 时原样返回(不裁)。裁的时候从最前面丢可丢的纯文本消息,
    /// 直到 system + 剩余历史落进「窗口 − 输出预留」的预算,或撞到不能丢的工具消息为止。
    /// </summary>
    public static List<ChatMessage> Apply(
        IReadOnlyList<ChatMessage> history, string systemPrompt, int? contextWindow, int? maxOutputTokens)
    {
        var list = history.ToList();
        if (contextWindow is not { } window || window <= 0)
            return list;

        var reserve = maxOutputTokens is > 0 ? maxOutputTokens.Value : DefaultOutputReserve;
        var budget = window - reserve;
        if (budget <= 0)
            return list;

        var systemTokens = EstimateTokens(systemPrompt);
        var total = systemTokens + list.Sum(MessageTokens);

        var head = 0;
        while (total > budget && head < list.Count && Trimmable(list[head]))
        {
            total -= MessageTokens(list[head]);
            head++;
        }

        return head == 0 ? list : list.Skip(head).ToList();
    }
}
