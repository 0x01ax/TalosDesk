namespace TalosDesk;

/// <summary>
/// 配色主题 id 清单(WPF 壳与 Avalonia 壳共用同一份判断)。
///
/// 【为什么只有 id,没有颜色】
/// 色值表要用各 UI 框架自己的颜色/画刷类型表达(WPF 的 Color 与 Avalonia 的 Color 不是同一个类型),
/// 所以颜色留在各壳的 ThemePalette 里;Core 只钉住「哪些 id 算合法」。
/// 偏好文件里的主题名写错时,两边都要归位到默认主题 —— 判定标准必须一致。
///
/// 【旧 id 别名】第五版主题目录把深色/浅色换成了四套方案 + 高对比;
/// 老 preference 里的 dark/light 通过 <see cref="Normalize"/> 迁到 glass/paper,用户设置不丢。
/// </summary>
public static class ThemeCatalog
{
    public const string Glass = "glass";
    public const string Linear = "linear";
    public const string Mica = "mica";
    public const string Paper = "paper";
    public const string HighContrast = "contrast";

    /// <summary>默认主题:暗色玻璃。</summary>
    public const string Default = Glass;

    /// <summary>旧主题 id → 规范 id。</summary>
    private static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["dark"] = Glass,
        ["light"] = Paper,
        ["contrast"] = HighContrast,
    };

    /// <summary>主题 id 清单。设置页按这个顺序排。</summary>
    public static IReadOnlyList<string> Ids { get; } = new[] { Glass, Linear, Mica, Paper, HighContrast };

    /// <summary>把 id(含旧别名)归到规范 id;未知返回 null。</summary>
    public static string? Normalize(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        foreach (var known in Ids)
        {
            if (string.Equals(known, id, StringComparison.OrdinalIgnoreCase))
                return known;
        }

        return Aliases.TryGetValue(id, out var canonical) ? canonical : null;
    }

    /// <summary>id 是不是已知主题(含旧别名,忽略大小写)。</summary>
    public static bool IsKnown(string? id) => Normalize(id) is not null;
}
