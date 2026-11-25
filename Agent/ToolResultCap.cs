namespace TalosDesk.Agent;

/// <summary>
/// 工具结果入历史前的统一限长。
///
/// 一条 sftp_read_file 就能回 64KB(≈两万 token),而裁剪器不能丢 tool 消息
/// (会拆散 tool_call 对),这种大结果会一直占着窗口反复触发压缩。
/// 所以在入历史前就截:留头留尾,中间标注省略 —— 模型要全文可以分段再读。
///
/// 纯函数,钉测试。
/// </summary>
public static class ToolResultCap
{
    /// <summary>超过这个长度才截。32K 字符:英文日志≈8k token,纯中文也就占默认窗口一成多,
    /// 单条不会撑爆窗口;日常命令输出远到不了,只拦大文件/超长日志。</summary>
    public const int MaxChars = 32_000;

    public const int HeadChars = 24_000;
    public const int TailChars = 7_500;

    public static string Apply(string? result)
    {
        if (string.IsNullOrEmpty(result) || result.Length <= MaxChars)
            return result ?? "";

        var omitted = result.Length - HeadChars - TailChars;
        return result[..HeadChars]
            + $"\n…(中间省略 {omitted} 字符,共 {result.Length} 字符;需要全文请用行范围/偏移分段读取)…\n"
            + result[^TailChars..];
    }
}