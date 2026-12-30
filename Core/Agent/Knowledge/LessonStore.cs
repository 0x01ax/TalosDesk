using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.Agent.Knowledge;

public enum LessonUpdateResult
{
    Updated,
    Unchanged,
    NotFound,
}

/// <summary>一条习得守则:助手在使用中沉淀的「以后该怎么做」。</summary>
public sealed class Lesson
{
    public string Id { get; set; } = "";
    public string Text { get; set; } = "";
    public DateTime AddedUtc { get; set; }

    /// <summary>停用而不删除:某条守则不合适时先关掉,就是最轻的回滚。</summary>
    public bool Enabled { get; set; } = true;
}

/// <summary>
/// 习得守则库:Agent 自我升级的行为层。
///
/// 与知识库的分工 —— 知识库存「事实与文档」(排障结论、配置手册),
/// 守则库存「策略与偏好」(用户纠正过的做法、验证有效的步骤顺序)。
/// 守则会在拼装系统提示词时注入,直接改变助手后续的行为。
///
/// 落盘 %APPDATA%\TalosDesk\knowledge\lessons.json;每条可停用/删除 = 可回滚。
/// </summary>
public sealed class LessonStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public List<Lesson> Lessons { get; internal set; } = new();

    /// <summary>启用守则上限:守则全量注入系统提示,无限增长会挤占上下文窗口。</summary>
    public const int MaxActive = 50;

    public int ActiveCount => Lessons.Count(l => l.Enabled);

    private static string FilePath => System.IO.Path.GetFullPath(
        System.IO.Path.Combine(KnowledgeStore.Root, "..", "lessons.json"));

    internal static string DefaultFilePath => FilePath;

    public static LessonStore Load() => Load(FilePath);

    internal static LessonStore Load(string path)
    {
        var store = new LessonStore();
        try
        {
            if (File.Exists(path))
                store.Lessons = JsonSerializer.Deserialize<List<Lesson>>(File.ReadAllText(path), JsonOptions) ?? new();
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取习得守则失败: {ex.Message}");
        }
        return store;
    }

    private static readonly object SharedGate = new();
    private static LessonStore? _shared;
    private static DateTime _sharedStamp;
    private static string _sharedSection = "";

    /// <summary>
    /// 提示词用的共享实例:按文件时间戳失效。
    /// 系统提示每一步对话(含每一步工具往返)都要拼一次,不能每次都读盘一遍。
    /// 写入路径(Add/Remove/SetEnabled)落盘后主动失效。
    /// </summary>
    public static LessonStore LoadShared()
    {
        var stamp = Stamp();
        lock (SharedGate)
        {
            if (_shared is not null && _sharedStamp == stamp)
                return _shared;
        }

        var store = Load();
        lock (SharedGate)
        {
            _shared = store;
            _sharedStamp = stamp;
            _sharedSection = store.BuildPromptSection();
        }
        return store;
    }

    /// <summary>注入系统提示的那段共享缓存(与 LoadShared 同一份新鲜度)。</summary>
    public static string SharedPromptSection()
    {
        LoadShared();
        lock (SharedGate)
            return _sharedSection;
    }

    private static DateTime Stamp()
    {
        try
        {
            return File.Exists(FilePath) ? File.GetLastWriteTimeUtc(FilePath) : DateTime.MinValue;
        }
        catch
        {
            return DateTime.MinValue;
        }
    }

    private static void InvalidateShared()
    {
        lock (SharedGate)
        {
            _shared = null;
            _sharedStamp = DateTime.MinValue;
            _sharedSection = "";
        }
    }

    /// <summary>启用中的守则条数(提示词是否注入用,共享实例不重复读盘)。</summary>
    public static bool HasActive()
    {
        try
        {
            // 文件存在且含有启用的守则就算有;此处只读头不够(要判 enabled),文件很小,整读。
            return File.Exists(FilePath) && LoadShared().Lessons.Any(l => l.Enabled && l.Text.Trim().Length > 0);
        }
        catch
        {
            return false;
        }
    }

    public void Save() => Save(FilePath);

    internal void Save(string path)
    {
        try
        {
            var dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            var tmp = path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Lessons, JsonOptions));
            File.Move(tmp, path, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存习得守则失败: {ex.Message}");
        }
        finally
        {
            // 写完立刻让提示词缓存失效:下一步就该看到新守则。
            InvalidateShared();
        }
    }

    /// <summary>新增一条守则;同文本(去空白、忽略大小写)幂等返回 false。</summary>
    public bool Add(string text) => Add(text, FilePath);

    internal bool Add(string text, string path)
    {
        var clean = Normalize(text);
        if (clean.Length == 0)
            return false;
        // 完全相同(规范化后)或近乎重复(二元组 Jaccard ≥ 0.8)都视为已有,不重复记。
        // 只抓近乎重复;真正的语义合并不做 —— 没 embedding 时不可靠,误并两条不同守则更糟。
        if (Lessons.Any(l => l.Enabled && IsDuplicate(l.Text, clean)))
            return false;

        Lessons.Add(new Lesson
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            // 存原文(保留标点),规范化只用于比较。
            Text = text.Trim(),
            AddedUtc = DateTime.UtcNow,
            Enabled = true,
        });
        Save(path);
        return true;
    }

    private static bool IsDuplicate(string existing, string normalizedNew)
    {
        var old = Normalize(existing);
        return old.Equals(normalizedNew, StringComparison.OrdinalIgnoreCase)
            || Similarity(old, normalizedNew) >= 0.8;
    }

    /// <summary>规范化:去空白与标点、转小写,让「同义不同写法」能比到一起。</summary>
    private static string Normalize(string text)
    {
        var builder = new StringBuilder();
        foreach (var c in text.Trim())
            if (!char.IsWhiteSpace(c) && !char.IsPunctuation(c))
                builder.Append(char.ToLowerInvariant(c));
        return builder.ToString();
    }

    /// <summary>字符二元组 Jaccard 相似度(0~1)。近似去重用,不引入 embedding 依赖。</summary>
    internal static double Similarity(string a, string b)
    {
        var x = Bigrams(a);
        var y = Bigrams(b);
        if (x.Count == 0 || y.Count == 0)
            return 0;
        var inter = x.Intersect(y).Count();
        var union = x.Count + y.Count - inter;
        return union == 0 ? 0 : (double)inter / union;
    }

    private static HashSet<string> Bigrams(string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i + 1 < text.Length; i++)
            set.Add(text.Substring(i, 2));
        return set;
    }

    public void Remove(string id)
    {
        Lessons.RemoveAll(l => l.Id == id);
        Save();
    }

    public void SetEnabled(string id, bool enabled) =>
        SetEnabledBySelector(id, enabled, FilePath);

    internal LessonUpdateResult SetEnabledBySelector(string selector, bool enabled, string path)
    {
        var key = selector?.Trim() ?? "";
        if (key.Length == 0)
            return LessonUpdateResult.NotFound;

        var lesson = Lessons.FirstOrDefault(l => l.Id.Equals(key, StringComparison.OrdinalIgnoreCase))
            ?? Lessons.FirstOrDefault(l => l.Text.Equals(key, StringComparison.Ordinal));
        if (lesson is null)
            return LessonUpdateResult.NotFound;
        if (lesson.Enabled == enabled)
            return LessonUpdateResult.Unchanged;

        lesson.Enabled = enabled;
        Save(path);
        return LessonUpdateResult.Updated;
    }

    /// <summary>注入系统提示词的那一段;没有启用守则时返回空串。</summary>
    public string BuildPromptSection()
    {
        var active = Lessons.Where(l => l.Enabled && l.Text.Trim().Length > 0).ToList();
        if (active.Count == 0)
            return string.Empty;

        var builder = new StringBuilder();
        builder.AppendLine();
        builder.AppendLine("你在以往使用中沉淀了以下守则(来自用户的纠正与验证有效的经验),后续一律遵守:");
        // 带上 id:某条守则误导模型时,模型能直接 manage_lessons disable 精准回滚,不必猜是哪一条。
        foreach (var lesson in active)
            builder.AppendLine($"- [{lesson.Id}] {lesson.Text}");
        return builder.ToString();
    }
}

