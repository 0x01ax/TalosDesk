namespace TalosDesk.Agent;

/// <summary>
/// 工具结果入历史前的统一限长。
///
/// 一条 sftp_read_file 就能回 64KB(≈两万 token),而裁剪器不能丢 tool 消息
/// (会拆散 tool_call 对),这种大结果会一直占着窗口反复触发压缩。
/// 所以在入历史前就截:留头留尾,中间标注省略 —— 模型要全文可以分段再读。
///
/// 上限不是固定的 32K:32K/64K 窗口的模型上一次读文件就吃掉半个窗口。
/// 按窗口取 1/8(见 ContextBudget.ToolResultChars)大小窗口都合适。
///
/// 纯函数,钉测试。
/// </summary>
public static class ToolResultCap
{
    /// <summary>默认上限(窗口未知或未设时)。</summary>
    public const int MaxChars = ContextBudget.MaxToolResultChars;

    public const int HeadChars = 24_000;
    public const int TailChars = 7_680;

    /// <summary>按默认上限截(窗口未知的调用方与测试用)。</summary>
    public static string Apply(string? result) => Apply(result, null);

    /// <summary>按模型窗口截:上限取窗口的 1/8,夹在 4K~32K。</summary>
    public static string Apply(string? result, int? contextWindow)
    {
        if (string.IsNullOrEmpty(result))
            return result ?? "";

        var max = ContextBudget.ToolResultChars(contextWindow);
        if (result.Length <= max)
            return result;

        var head = (int)(max * 0.75);
        var tail = (int)(max * 0.24);
        var omitted = result.Length - head - tail;
        return result[..head]
            + $"\n…(中间省略 {omitted} 字符,共 {result.Length} 字符;需要全文请用行范围/偏移分段读取)…\n"
            + result[^tail..];
    }
}
