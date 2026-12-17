namespace TalosDesk.Agent;

/// <summary>
/// 自动上下文压缩(类 Qoder IDE 行为)。
///
/// 当对话历史的 token 估算超过上下文窗口预算的阈值时,把较早的消息交给模型
/// 做摘要,用一条「[上下文摘要]」消息替代原始旧消息,保留近期上下文不动。
///
/// 安全边界:切分点永远不在 tool_call / tool_result 对的中间,
/// 避免拆散 tool_call_id 导致接口报错。
///
/// 纯函数(Split/ShouldCompact)可钉测试;CompactAsync 依赖 IChatClient。
/// </summary>
public static class ContextCompactor
{
    /// <summary>token 使用率超过此比例时触发压缩。</summary>
    private const double Threshold = 0.75;

    /// <summary>压缩后保留近期消息占预算的比例。</summary>
    private const double KeepRatio = 0.35;

    /// <summary>每条旧消息最多取多少字符进摘要素材(太长的截断)。</summary>
    private const int MaxCharsPerMessage = 1200;

    /// <summary>
    /// 是否需要压缩:已用 token(含系统提示,乘校准系数)超过预算 × Threshold 就返回 true。
    /// contextWindow 为空或 ≤0 时不压缩(用户没设窗口=不限)。
    /// </summary>
    public static bool ShouldCompact(
        IReadOnlyList<ChatMessage> history, string systemPrompt, int? contextWindow, int? maxOutputTokens,
        double tokenFactor = 1.0)
    {
        var budget = ContextBudget.Budget(contextWindow, maxOutputTokens);
        if (budget <= 0)
            return false;

        var used = ContextTrimmer.PromptTokens(systemPrompt)
            + history.Sum(ContextTrimmer.MessageTokens);

        return used * ContextTrimmer.NormalizeFactor(tokenFactor) > budget * Threshold;
    }

    /// <summary>
    /// 把历史切成"旧段(要摘要)"和"近段(要保留)"。
    /// 近段从尾部往前数,直到占满 budget×KeepRatio 的 token,
    /// 且切分点不落在 tool_call 序列的中间。
    /// </summary>
    public static (List<ChatMessage> Old, List<ChatMessage> Recent) Split(
        IReadOnlyList<ChatMessage> history, int? contextWindow, int? maxOutputTokens, double tokenFactor = 1.0)
    {
        if (history.Count <= 2)
            return (new(), history.ToList());

        var budget = ContextBudget.Budget(contextWindow ?? Settings.DefaultContextWindow, maxOutputTokens);
        if (budget <= 0)
            return (new(), history.ToList());

        // 近段预算同样按校准系数换算:估算偏高时少留、偏低时多留。
        var keepBudget = (int)(budget * KeepRatio / ContextTrimmer.NormalizeFactor(tokenFactor));

        // 从尾部往前扫,累积 token 直到超 keepBudget
        var splitIndex = history.Count;
        var tokens = 0;
        for (var i = history.Count - 1; i >= 0; i--)
        {
            var mt = ContextTrimmer.MessageTokens(history[i]);
            if (tokens + mt > keepBudget && tokens > 0)
            {
                splitIndex = i + 1;
                break;
            }
            tokens += mt;
            if (i == 0)
                splitIndex = 0;
        }

        // 安全:不要在 tool_call 对中间切 —— 往前推到安全边界
        splitIndex = SafeSplitPoint(history, splitIndex);

        // 尾部单条就吃掉全部保留预算(常见于一次大文件读取):不能因此整段不压缩,
        // 退回「保留最近两条」,超出的部分交给 ContextTrimmer 兜底收缩。
        if (splitIndex <= 0 && history.Count > 3)
            splitIndex = SafeSplitPoint(history, history.Count - 2);

        // 至少保留 2 条近期消息;至少要有 2 条旧消息才值得摘要
        if (splitIndex < 2)
            return (new(), history.ToList());

        // 回退后同样要重走安全边界:切在 tool 结果前面,近段首条就是孤儿 tool_call_id,
        // OpenAI/Anthropic 会直接拒掉整条请求。
        if (history.Count - splitIndex < 2)
            splitIndex = SafeSplitPoint(history, history.Count - 2);
        if (splitIndex < 2)
            return (new(), history.ToList());

        return (history.Take(splitIndex).ToList(), history.Skip(splitIndex).ToList());
    }

    /// <summary>
    /// 确保 splitIndex 不在 tool_call 序列的中间。
    /// 如果 history[splitIndex] 是 tool role(即它是某个 assistant tool_calls 的结果),
    /// 则往前推到那个 assistant 之前。
    /// </summary>
    private static int SafeSplitPoint(IReadOnlyList<ChatMessage> history, int splitIndex)
    {
        if (splitIndex <= 0 || splitIndex >= history.Count)
            return splitIndex;

        // 向前扫描:如果当前位置是 tool 结果或带 tool_calls 的 assistant,继续往前
        while (splitIndex > 0)
        {
            var m = history[splitIndex];
            if (m.Role == "tool" || m.ToolCallId is not null)
            {
                splitIndex--;
                continue;
            }
            if (m.Role == "assistant" && m.ToolCalls is { Count: > 0 })
            {
                splitIndex--;
                continue;
            }
            break;
        }

        return splitIndex;
    }

    /// <summary>构建摘要素材:把旧消息压成纯文本给模型读。</summary>
    public static string BuildSummarySource(List<ChatMessage> old)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var m in old)
        {
            var role = m.Role switch
            {
                "user" => "用户",
                "assistant" => "助手",
                "tool" => $"工具({m.ToolCallId})",
                "system" => "系统(早先的压缩摘要)",
                _ => m.Role,
            };

            var content = m.Content ?? "";
            if (content.Length > MaxCharsPerMessage)
                content = content[..MaxCharsPerMessage] + "…(已截断)";

            sb.Append(role).Append(": ").AppendLine(content);
        }
        return sb.ToString();
    }

    private const string SummarySystemPrompt = """
        你是一个对话摘要器。给定一段运维助手的对话历史,请用中文输出一份简洁的摘要,保留:
        1. 用户的关键意图和需求;
        2. 已执行的操作及其结果(命令、连接、文件操作等);
        3. 重要的上下文信息(主机名、IP、路径、配置值等);
        4. 当前进展和待解决的问题。
        不要输出无关的寒暄或重复内容。控制在 800 字以内。
        """;

    /// <summary>
    /// 执行压缩:用模型把旧消息摘要,返回摘要文本。失败返回 null(不压缩,让 ContextTrimmer 兜底)。
    /// </summary>
    public static async Task<string?> SummarizeAsync(
        IChatClient client, List<ChatMessage> old, CancellationToken ct)
    {
        try
        {
            var source = BuildSummarySource(old);
            var messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = SummarySystemPrompt },
                new() { Role = "user", Content = source },
            };

            var reply = await client.ChatAsync(messages, Array.Empty<ToolSpec>(), null, ct);
            var text = reply.Content?.Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }
}
