namespace TalosDesk.Agent;

/// <summary>
/// 上下文窗口裁剪。把历史压进模型能吃的 token 预算里,免得长对话直接超限被接口拒。
///
/// 安全边界:只丢「纯文本」消息(user、或不带工具调用的 assistant);
/// 工具相关消息(带 ToolCalls 或 ToolCallId)整块保留 —— 否则会拆散
/// tool_call 与它的 tool 结果,OpenAI/Anthropic 都会因孤儿 tool_call_id 报错。
/// 碰到工具块不是停手,而是整块跳过继续往后找可丢的(运维对话开头就是工具链很常见);
/// 最后一条永远不丢 —— 那是当前问题/最新进展,丢了模型就不知道在答什么。
///
/// 纯函数,不碰网络,钉测试。
/// </summary>
public static class ContextTrimmer
{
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

    /// <summary>
    /// 系统提示的 token 缓存:提示词只有固定几种组合(基础/视觉/知识库),
    /// 每步裁剪与压缩判定都重算同一段常量是浪费。不同提示词各自缓存,互不干扰。
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> PromptCache = new();

    public static int PromptTokens(string prompt) => PromptCache.GetOrAdd(prompt, EstimateTokens);

    /// <summary>
    /// 一条消息实际会发出去的 token。口径与 Wire 一致:
    /// Content 与 tool_calls 的参数都算(写文件类参数可能很大);
    /// ThinkingRaw 算(Claude 多轮必须原样回传);Reasoning 不算(只展示不回传,
    /// 算进去会虚高用量、提前触发压缩)。
    /// 按消息缓存:历史消息入列后不再改,每步 WireHistory/裁剪/压缩都重算同一段文本是浪费。
    /// </summary>
    public static int MessageTokens(ChatMessage m) =>
        TokenCache.GetValue(m, key => new System.Runtime.CompilerServices.StrongBox<int>(ComputeTokens(key))).Value;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ChatMessage, System.Runtime.CompilerServices.StrongBox<int>> TokenCache = new();

    private static int ComputeTokens(ChatMessage m)
    {
        var tokens = EstimateTokens(m.Content) + EstimateTokens(m.ThinkingRaw);
        if (m.ToolCalls is { } calls)
        {
            foreach (var call in calls)
                tokens += EstimateTokens(call.Function.Name) + EstimateTokens(call.Function.Arguments) + 8;
        }
        return tokens;
    }

    /// <summary>这条能不能安全丢掉:纯 user,或不带任何工具关联的 assistant。</summary>
    private static bool Trimmable(ChatMessage m) =>
        m.ToolCallId is null
        && (m.ToolCalls is not { Count: > 0 })
        && (m.Role == "user" || (m.Role == "assistant" && m.ToolCalls is null));

    /// <summary>
    /// 工具块的结束下标(不含):带 ToolCalls 的 assistant + 紧随的 tool 结果算一块,
    /// 孤立的 tool 结果连着也算一块。不是工具块返回原下标。
    /// </summary>
    private static int ToolBlockEnd(IReadOnlyList<ChatMessage> list, int start)
    {
        var m = list[start];
        var isBlock = m.Role == "tool" || m.ToolCallId is not null
            || (m.Role == "assistant" && m.ToolCalls is { Count: > 0 });
        if (!isBlock)
            return start;

        var i = start + 1;
        while (i < list.Count && (list[i].Role == "tool" || list[i].ToolCallId is not null))
            i++;
        return i;
    }

    /// <summary>一份线报文(含系统提示)的总估算 token。</summary>
    public static int TokensOf(IReadOnlyList<ChatMessage> wire) => wire.Sum(MessageTokens);

    /// <summary>类校准系数夹在合理区间内,外部传什么脏值都不会把预算算成负数。</summary>
    internal static double NormalizeFactor(double factor) =>
        double.IsFinite(factor) ? Math.Clamp(factor, 0.4, 2.5) : 1.0;

    /// <summary>
    /// 按上下文窗口裁剪历史,返回要发出去的消息(不含 system)。
    /// contextWindow 为空或 ≤0 时原样返回(不裁)。裁的时候从最前面丢可丢的纯文本消息,
    /// 碰到工具块整块跳过继续往后裁,直到落进「窗口 − 输出预留」的预算;
    /// 压缩摘要那类 system 消息永远留着(丢了等于把被摘要掉的历史彻底忘光),
    /// 最后一条也永远保留。
    /// tokenFactor 是校准系数:各家 tokenizer 对中英文的折算差得远,
    /// 拿模型回报的真实用量反推一系数,总比硬估准。
    /// </summary>
    public static List<ChatMessage> Apply(
        IReadOnlyList<ChatMessage> history, string systemPrompt, int? contextWindow, int? maxOutputTokens,
        double tokenFactor = 1.0)
    {
        var list = history.ToList();
        var budget = ContextBudget.Budget(contextWindow, maxOutputTokens);
        if (budget <= 0)
            return list;

        var factor = NormalizeFactor(tokenFactor);
        var systemTokens = PromptTokens(systemPrompt);
        var total = systemTokens + list.Sum(MessageTokens);
        if (total * factor <= budget)
            return list;

        var drop = new bool[list.Count];
        var any = false;
        var head = 0;
        while (total * factor > budget && head < list.Count - 1)
        {
            // 系统消息(压缩摘要)跳过但不清:后续消息仍可丢。
            if (list[head].Role == "system")
            {
                head++;
                continue;
            }

            if (Trimmable(list[head]))
            {
                total -= MessageTokens(list[head]);
                drop[head] = true;
                any = true;
                head++;
                continue;
            }

            var next = ToolBlockEnd(list, head);
            if (next <= head)
                break; // 既不可丢又不是工具块,没什么能做的了
            head = next;
        }

        if (!any && total * factor <= budget)
            return list;

        var kept = any ? list.Where((_, i) => !drop[i]).ToList() : list;
        if (total * factor <= budget)
            return kept;

        // 二次兜底:丢不掉工具块又超预算时,压结果正文而不是硬发超限请求。
        return ShrinkToolResults(kept, total, budget, factor);
    }

    /// <summary>兜底压缩时保留的头尾字符数(截断标记行另计)。</summary>
    private const int ShrinkHeadChars = 1200;
    private const int ShrinkTailChars = 400;

    /// <summary>
    /// 工具结果超预算时的最后一道:按发送顺序从最早的结果开始,换成「头 + 尾」的短副本。
    /// 只复制消息、不改原对象 —— 历史与存档里的原文照样完整,模型要全文可以分段再读。
    /// 消息一条不删,所以 tool_call 与结果的配对不会散;最后一条永远不动。
    /// </summary>
    private static List<ChatMessage> ShrinkToolResults(List<ChatMessage> list, int total, int budget, double factor)
    {
        for (var i = 0; i < list.Count - 1 && total * factor > budget; i++)
        {
            var message = list[i];
            if (message.Role != "tool"
                || message.Content is not { } content
                || content.Length <= ShrinkHeadChars + ShrinkTailChars)
                continue;

            var copy = new ChatMessage
            {
                Role = message.Role,
                ToolCallId = message.ToolCallId,
                ThinkingRaw = message.ThinkingRaw,
                Reasoning = message.Reasoning,
                Content = content[..ShrinkHeadChars]
                    + $"\n…(本次发送按上下文预算截断,原长 {content.Length} 字符;需要全文请分段重读)…\n"
                    + content[^ShrinkTailChars..],
            };

            total -= MessageTokens(message) - MessageTokens(copy);
            list[i] = copy;
        }

        return list;
    }
}
