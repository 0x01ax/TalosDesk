using System.Text.RegularExpressions;

namespace TalosDesk.Agent;

/// <summary>
/// 模型的内置参考信息。厂商 /models 接口只回 id、不带上下文窗口这类字段,
/// 所以这里给一份「参考值」——只收录文档明确、稳定的窗口大小,认不准的一律回 null
/// (界面显示「未设置」),绝不瞎编。用户随时能在模型行的 ✎ 里改,改过的永远压过参考值。
///
/// 纯函数,钉测试。
/// </summary>
public static partial class ModelInfo
{
    /// <summary>
    /// 某模型的参考上下文窗口(tokens)。判定顺序:
    /// ① 模型名里写死的尺寸(moonshot-v1-8k / -32k / -128k / -1m)最具体,优先;
    /// ② 旗舰模型的固定表;③ 都认不出=null。
    /// </summary>
    public static int? KnownContextWindow(string providerId, string model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return null;

        if (TryParseSizeInName(model, out var parsed))
            return parsed;

        var m = model.ToLowerInvariant();
        foreach (var (needle, tokens) in KnownWindows)
        {
            if (m.Contains(needle, StringComparison.Ordinal))
                return tokens;
        }

        return null;
    }

    /// <summary>
    /// 从模型名里抠出显式尺寸:形如 8k / 32k / 128k / 1m,后面不能再跟字母数字
    /// (免得把 kimi-k2、gpt-4.1 这类误判)。k=1024、m=1024×1024。
    /// </summary>
    internal static bool TryParseSizeInName(string model, out int tokens)
    {
        tokens = 0;
        var match = SizeInName().Match(model.ToLowerInvariant());
        if (!match.Success)
            return false;

        var n = int.Parse(match.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        if (n <= 0 || n > 4096)
            return false;

        tokens = match.Groups[2].Value == "m" ? n * 1024 * 1024 : n * 1024;
        return true;
    }

    // 数字 + k/m,后面不接字母数字(\b 在 k2 这种位置不成立,故用负向预查)。
    [GeneratedRegex(@"(\d{1,4})\s*([km])(?![a-z0-9])")]
    private static partial Regex SizeInName();

    /// <summary>
    /// 旗舰模型的固定窗口表(按子串匹配,长名在前以免被短名先命中)。
    /// 只放文档明确的值;拿不准的宁可缺席,让界面显示「未设置」由用户填。
    /// </summary>
    private static readonly (string Needle, int Tokens)[] KnownWindows =
    {
        ("claude", 200_000),
        ("deepseek-reasoner", 64_000),
        ("deepseek-chat", 64_000),
        ("gpt-4.1", 1_047_576),
        ("gpt-5-mini", 400_000),
        ("gpt-5", 400_000),
        ("o4-mini", 200_000),
        ("o3-mini", 200_000),
        ("glm-4.6", 200_000),
        ("glm-4.5", 131_072),
        ("glm-4-flash", 131_072),
        ("qwq-plus", 131_072),
        ("qwen-plus", 131_072),
        ("qwen-turbo", 1_000_000),
        ("qwen-max", 32_768),
        ("kimi-k2", 131_072),
    };
}
