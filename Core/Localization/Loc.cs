using System.Text.Json;
using System.Text.RegularExpressions;

namespace TalosDesk;

/// <summary>
/// 界面本地化:源码与 XAML 里写的都是中文原文,切到英文时按字典翻译。
///
/// 【为什么用中文原文当键】整个界面原本就是中文写死的,直接以原文为键,
/// 不用给上千处文案逐个起 id;中文模式下直接原样返回,零改动、零开销。
///
/// 【插值句】带占位符的键(如 <c>已连接 {0}:{1}</c>)按模板匹配运行时已经拼好的文本,
/// 所以调用点只需 <c>Loc.T($"已连接 {host}:{port}")</c>,不用重排参数。
///
/// 【双向】英文切回中文时靠反向索引还原;菜单/设置等已经建好的控件由 <c>LocWalker</c> 重刷。
/// </summary>
public static class Loc
{
    public const string Chinese = "zh";
    public const string English = "en";

    private const string ResourceName = "TalosDesk.Localization.en.json";
    private const string PlaceholderPattern = @"\{\d+\}";

    private static readonly object Sync = new();
    private static volatile bool _loaded;

    private static Dictionary<string, string> _forwardExact = new(StringComparer.Ordinal);
    private static Dictionary<string, string> _reverseExact = new(StringComparer.Ordinal);
    private static List<TemplateEntry> _forwardTemplates = new();
    private static List<TemplateEntry> _reverseTemplates = new();
    private static Dictionary<char, List<TemplateEntry>> _forwardBuckets = new();
    private static List<TemplateEntry> _forwardFallback = new();
    private static Dictionary<char, List<TemplateEntry>> _reverseBuckets = new();
    private static List<TemplateEntry> _reverseFallback = new();

    private static string _language = Chinese;

    /// <summary>当前界面语言:<see cref="Chinese"/> 或 <see cref="English"/>。</summary>
    public static string Language => _language;

    public static bool IsEnglish => string.Equals(_language, English, StringComparison.Ordinal);

    /// <summary>语言切换后触发,宿主窗口据此刷新已有界面。</summary>
    public static event Action? Changed;

    /// <summary>把偏好里的语言值归一成 zh / en;认不出来的一律回中文。</summary>
    public static string Normalize(string? language)
    {
        if (string.IsNullOrWhiteSpace(language))
            return Chinese;
        return language.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase) ? English : Chinese;
    }

    public static void SetLanguage(string? language)
    {
        var next = Normalize(language);
        EnsureLoaded();
        if (next == _language)
            return;
        _language = next;
        Changed?.Invoke();
    }

    /// <summary>翻译一条界面文案。中文模式原样返回。</summary>
    public static string T(string text)
    {
        if (string.IsNullOrEmpty(text) || !IsEnglish)
            return text;
        EnsureLoaded();
        return ToEnglishCore(text);
    }

    /// <summary>按指定方向翻译已经显示在控件上的文本(供语言切换时原地刷新)。</summary>
    public static string Translate(string? text, bool toEnglish)
    {
        if (string.IsNullOrEmpty(text))
            return text ?? "";
        EnsureLoaded();
        return toEnglish ? ToEnglishCore(text) : ToChineseCore(text);
    }

    private static string ToEnglishCore(string text)
    {
        if (_forwardExact.TryGetValue(text, out var exact))
            return exact;
        if (TryTemplates(_forwardBuckets, _forwardFallback, _forwardTemplates, text, out var translated))
            return translated;
        return text;
    }

    private static string ToChineseCore(string text)
    {
        if (_reverseExact.TryGetValue(text, out var exact))
            return exact;
        if (TryTemplates(_reverseBuckets, _reverseFallback, _reverseTemplates, text, out var translated))
            return translated;
        return text;
    }

    private static bool TryTemplates(
        Dictionary<char, List<TemplateEntry>> buckets,
        List<TemplateEntry> fallback,
        List<TemplateEntry> all,
        string text,
        out string result)
    {
        result = text;
        if (all.Count == 0)
            return false;

        var normalized = NormalizeSpace(text);
        if (normalized.Length == 0)
            return false;

        if (buckets.TryGetValue(normalized[0], out var list))
        {
            if (TryList(list, normalized, out result))
                return true;
        }

        if (fallback.Count > 0 && TryList(fallback, normalized, out result))
            return true;

        return false;
    }

    private static bool TryList(List<TemplateEntry> list, string normalized, out string result)
    {
        foreach (var entry in list)
        {
            var match = entry.Pattern.Match(normalized);
            if (!match.Success)
                continue;
            result = Fill(entry.Target, match);
            return true;
        }

        result = normalized;
        return false;
    }

    private static string Fill(string template, Match match)
    {
        if (template.IndexOf('{') < 0)
            return template;

        var sb = new System.Text.StringBuilder(template.Length + 16);
        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];
            if (ch == '{')
            {
                var j = i + 1;
                while (j < template.Length && char.IsAsciiDigit(template[j]))
                    j++;
                if (j > i + 1 && j < template.Length && template[j] == '}')
                {
                    var name = "g" + template.Substring(i + 1, j - i - 1);
                    var group = match.Groups[name];
                    if (group.Success)
                        sb.Append(group.Value);
                    i = j;
                    continue;
                }
            }

            sb.Append(ch);
        }

        return sb.ToString();
    }

    private static string NormalizeSpace(string text)
    {
        if (text.Length == 0)
            return text;
        var hasSpace = false;
        var allSingle = true;
        char prev = '\0';
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch))
            {
                hasSpace = true;
                if (prev != ' ')
                    allSingle = false;
                prev = ' ';
            }
            else
            {
                if (prev == ' ')
                    allSingle = false;
                prev = ch;
            }
        }

        if (!hasSpace && text[0] != ' ' && text[^1] != ' ')
            return text;
        if (allSingle && text.Length > 0 && text[0] != ' ' && text[^1] != ' ')
            return text;
        return Regex.Replace(text, @"\s+", " ").Trim();
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;
        lock (Sync)
        {
            if (_loaded)
                return;
            try
            {
                var assembly = typeof(Loc).Assembly;
                using var stream = assembly.GetManifestResourceStream(ResourceName);
                if (stream is null)
                    return;
                using var reader = new StreamReader(stream);
                LoadJson(reader.ReadToEnd());
            }
            catch (Exception ex)
            {
                AppLog.Write($"加载界面翻译失败: {ex.Message}");
            }
            finally
            {
                _loaded = true;
            }
        }
    }

    /// <summary>从 JSON 字典装载 en 文案。单测也走这里,便于验证模板与反向翻译。</summary>
    internal static void LoadJson(string json)
    {
        var map = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
        if (map is null)
            return;

        var forwardExact = new Dictionary<string, string>(StringComparer.Ordinal);
        var reverseExact = new Dictionary<string, string>(StringComparer.Ordinal);
        var forwardTemplates = new List<TemplateEntry>();
        var reverseTemplates = new List<TemplateEntry>();

        foreach (var (key, value) in map)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value))
                continue;

            var isTemplate = Regex.IsMatch(key, PlaceholderPattern);
            if (!isTemplate)
            {
                forwardExact[key] = value;
                if (!string.Equals(key, value, StringComparison.Ordinal))
                    reverseExact.TryAdd(value, key);
                continue;
            }

            var normalizedKey = NormalizeSpace(key);
            if (TryCompileTemplate(normalizedKey, out var forwardPattern))
                forwardTemplates.Add(new TemplateEntry(forwardPattern, value, normalizedKey));

            var normalizedValue = NormalizeSpace(value);
            if (TryCompileTemplate(normalizedValue, out var reversePattern))
                reverseTemplates.Add(new TemplateEntry(reversePattern, normalizedKey, normalizedValue));
        }

        _forwardExact = forwardExact;
        _reverseExact = reverseExact;
        _forwardTemplates = forwardTemplates;
        _reverseTemplates = reverseTemplates;
        (_forwardBuckets, _forwardFallback) = Bucket(forwardTemplates);
        (_reverseBuckets, _reverseFallback) = Bucket(reverseTemplates);
    }

    internal static int Count => _forwardExact.Count + _forwardTemplates.Count;

    private static bool TryCompileTemplate(string template, out Regex pattern)
    {
        pattern = null!;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var sb = new System.Text.StringBuilder("^");
        for (var i = 0; i < template.Length; i++)
        {
            var ch = template[i];
            if (ch == '{')
            {
                var j = i + 1;
                while (j < template.Length && char.IsAsciiDigit(template[j]))
                    j++;
                if (j > i + 1 && j < template.Length && template[j] == '}')
                {
                    var name = "g" + template.Substring(i + 1, j - i - 1);
                    sb.Append(seen.Add(name) ? $"(?<{name}>.+?)" : $@"\k<{name}>");
                    i = j;
                    continue;
                }
            }

            sb.Append(Regex.Escape(ch.ToString()));
        }

        sb.Append('$');
        try
        {
            pattern = new Regex(sb.ToString(), RegexOptions.Singleline | RegexOptions.CultureInvariant);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    private static (Dictionary<char, List<TemplateEntry>>, List<TemplateEntry>) Bucket(List<TemplateEntry> templates)
    {
        var buckets = new Dictionary<char, List<TemplateEntry>>();
        var fallback = new List<TemplateEntry>();
        foreach (var entry in templates)
        {
            var key = entry.KeyTemplate;
            var head = key.Length > 0 && key[0] != '{' ? key[0] : '\0';
            if (head == '\0')
            {
                fallback.Add(entry);
                continue;
            }

            if (!buckets.TryGetValue(head, out var list))
            {
                list = new List<TemplateEntry>();
                buckets[head] = list;
            }

            list.Add(entry);
        }

        return (buckets, fallback);
    }

    private sealed class TemplateEntry
    {
        public TemplateEntry(Regex pattern, string target, string keyTemplate)
        {
            Pattern = pattern;
            Target = target;
            KeyTemplate = keyTemplate;
        }

        public Regex Pattern { get; }
        public string Target { get; }
        public string KeyTemplate { get; }
    }
}
