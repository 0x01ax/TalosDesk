using System.Collections.Concurrent;

namespace TalosDesk.Agent;

/// <summary>
/// 上下文预算与 token 估算校准。三处口径 —— 用量芯片、裁剪、自动压缩 ——
/// 必须算同一个数,否则用户会看到「才用了一半,历史怎么就被摘要了」。
///
/// 预算 = 窗口 − 输出预留;已用 = (系统提示 + 历史) × 校准系数。
/// </summary>
public static class ContextBudget
{
    /// <summary>没设最大输出时,给回复预留的余量,别把窗口全塞满输入。</summary>
    public const int DefaultOutputReserve = 4096;

    /// <summary>工具结果入历史的默认上限(字符)。</summary>
    public const int MaxToolResultChars = 32_000;

    /// <summary>小窗口模型的下限:再小连一段日志都放不下,没必要继续收。</summary>
    public const int MinToolResultChars = 4_000;

    public static int Reserve(int? maxOutputTokens) =>
        maxOutputTokens is > 0 ? maxOutputTokens.Value : DefaultOutputReserve;

    /// <summary>可用输入预算;返回 0 表示不限(用户没设窗口或窗口小于输出预留)。</summary>
    public static int Budget(int? contextWindow, int? maxOutputTokens)
    {
        if (contextWindow is not { } window || window <= 0)
            return 0;

        return Math.Max(0, window - Reserve(maxOutputTokens));
    }

    /// <summary>
    /// 单条工具结果的字符上限:取窗口的 1/8,夹在 4K 与 32K 之间。
    /// 固定的 32K 对 32K/64K 窗口的模型等于「一次读文件吃掉半个窗口」,
    /// 会不停触发压缩;按窗口缩放后大窗口不浪费、小窗口不炸。
    /// </summary>
    public static int ToolResultChars(int? contextWindow)
    {
        if (contextWindow is not { } window || window <= 0)
            return MaxToolResultChars;

        return Math.Clamp(window / 8, MinToolResultChars, MaxToolResultChars);
    }
}

/// <summary>
/// 估算系数校准。各家 tokenizer 对中英文的折算比例差得很远(同一段中文在
/// Claude 上比在 DeepSeek 上多出近一倍 token),固定用「中文一字一 token、
/// 其余四字符一 token」硬估,长对话必然算偏。
///
/// 模型每次都在 usage.prompt_tokens 里回报真实值,拿它反推一个按模型
/// 隔离的滑动平均系数即可 —— 估算器不用改,tokenizer 差异被系数吸收。
/// </summary>
public static class TokenCalibration
{
    /// <summary>估算器本身带高估倾向,系数落在这个区间之外说明数据异常,直接夹住。</summary>
    private const double MinFactor = 0.4;
    private const double MaxFactor = 2.5;

    private const double PreviousWeight = 0.7;
    private const double SampleWeight = 0.3;

    private static readonly ConcurrentDictionary<string, double> Factors = new(StringComparer.Ordinal);

    /// <summary>某模型的系数;还没测过就是 1.0(完全信估算器)。</summary>
    public static double Factor(string? modelKey) =>
        modelKey is not null && Factors.TryGetValue(modelKey, out var factor) ? factor : 1.0;

    /// <summary>
    /// 用一次真实用量校准。estimated 是发出去之前的估算 token,actual 是模型
    /// 回报的 prompt_tokens。任一不可用就跳过,不污染已有系数。
    /// </summary>
    public static void Observe(string? modelKey, int estimated, int actual)
    {
        if (string.IsNullOrEmpty(modelKey) || estimated <= 0 || actual <= 0)
            return;

        var sample = Math.Clamp((double)actual / estimated, MinFactor, MaxFactor);
        Factors.AddOrUpdate(
            modelKey,
            sample,
            (_, previous) => Math.Clamp(previous * PreviousWeight + sample * SampleWeight, MinFactor, MaxFactor));
    }

    /// <summary>测试与切换模型时清干净,免得旧会话的系数串到新模型上。</summary>
    internal static void Reset() => Factors.Clear();

    /// <summary>把落盘的系数灌回内存(启动时一次);坏值跳过,不让一处脏数据拖住估算。</summary>
    internal static void Seed(IReadOnlyDictionary<string, double> saved)
    {
        foreach (var (key, value) in saved)
        {
            if (!string.IsNullOrEmpty(key) && double.IsFinite(value))
                Factors[key] = Math.Clamp(value, MinFactor, MaxFactor);
        }
    }

    /// <summary>当前系数的快照:存配置时顺带落盘,重启不必从 1.0 重新猜。</summary>
    internal static Dictionary<string, double> Snapshot() => new(Factors);
}
