using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.Agent;

/// <summary>一段对话的存档:标题、时间、完整消息(含工具调用与结果)。</summary>
public sealed class ChatSession
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public List<ChatMessage> Messages { get; set; } = new();

    /// <summary>会话当前的任务待办清单:跟着对话一起存档,恢复会话时底部待办条能接着看。</summary>
    public List<TodoItem>? Todos { get; set; }

    /// <summary>会话累计的变更文件(助手经 SFTP 等工具改动过的文件):随对话存档,重开能接着看审批结果。</summary>
    public List<FileChange>? Changes { get; set; }
}

/// <summary>存档列表里的一项(不加载全部消息,列表页只要轻的)。</summary>
public sealed record ChatSummary(string Id, string Title, DateTime UpdatedUtc, int MessageCount);

/// <summary>
/// 对话历史落盘:%APPDATA%\TalosDesk\chats\&lt;id&gt;.json,每轮自动保存。
/// 与模型配置同目录体系 —— 免安装版可能在只读路径,用户数据一律进用户目录。
/// </summary>
public static class ChatStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        // 存档是机器读的,每步都会全量重写一遍:缩进会让体积多三成,
        // 翻历史时也多一次解析开销。
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Directory => Path.Combine(Settings.Directory, "chats");

    public static string NewId() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..6];

    /// <summary>
    /// 摘要缓存:列表页只要标题/条数,不必每次开抽屉都把全部存档完整反序列化一遍。
    /// 按文件修改时间+长度认新鲜度;Save/Delete 主动失效,不依赖时间戳分辨率。
    /// </summary>
    private static readonly object CacheGate = new();
    private static readonly Dictionary<string, (DateTime Stamp, long Length, ChatSummary Summary)> SummaryCache = new();

    /// <summary>
    /// 正文索引:搜索框每敲一个字都要扫一遍全部存档,而完整反序列化 JSON 比扫字符串贵一个量级。
    /// 只收对话正文(用户/助手/摘要),跳过 tool 结果 —— 那里是日志与文件内容,
    /// 体积大且通常不是用户要找的东西。与摘要共用时间戳+长度认新鲜度。
    /// </summary>
    private static readonly Dictionary<string, (DateTime Stamp, long Length, string Text)> TextCache = new();

    /// <summary>单个存档的索引上限:正文再长也不必把几十万字全留内存。</summary>
    private const int MaxIndexChars = 400_000;

    /// <summary>全部存档摘要,按更新时间倒序。读坏的单个文件跳过,不拖垮整列表。</summary>
    public static IReadOnlyList<ChatSummary> List()
    {
        if (!System.IO.Directory.Exists(Directory))
            return Array.Empty<ChatSummary>();

        var summaries = new List<ChatSummary>();
        var seen = new HashSet<string>();
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            try
            {
                var info = new FileInfo(file);
                seen.Add(file);
                lock (CacheGate)
                {
                    if (SummaryCache.TryGetValue(file, out var hit)
                        && hit.Stamp == info.LastWriteTimeUtc && hit.Length == info.Length)
                    {
                        summaries.Add(hit.Summary);
                        continue;
                    }
                }

                var session = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(file), JsonOptions);
                if (session is null || string.IsNullOrEmpty(session.Id))
                    continue;
                var summary = new ChatSummary(session.Id, session.Title, session.UpdatedUtc, session.Messages.Count);
                var text = BuildSearchText(session);
                lock (CacheGate)
                {
                    SummaryCache[file] = (info.LastWriteTimeUtc, info.Length, summary);
                    TextCache[file] = (info.LastWriteTimeUtc, info.Length, text);
                }
                summaries.Add(summary);
            }
            catch (Exception ex)
            {
                AppLog.Write($"读取对话存档失败 {file}: {ex.Message}");
            }
        }

        // 文件已删的缓存条目顺手清掉,缓存不无限长。
        lock (CacheGate)
        {
            foreach (var key in SummaryCache.Keys.Where(k => !seen.Contains(k)).ToList())
                SummaryCache.Remove(key);
            foreach (var key in TextCache.Keys.Where(k => !seen.Contains(k)).ToList())
                TextCache.Remove(key);
        }

        return summaries.OrderByDescending(s => s.UpdatedUtc).ToList();
    }

    /// <summary>
    /// 按标题与正文索引过滤存档(调用方在后台线程跑)。
    /// 索引由 List() 顺手建立 —— 同一个文件只要没变过就不重复读盘。
    /// </summary>
    public static IReadOnlyList<ChatSummary> Search(string query)
    {
        var all = List();
        var needle = query.Trim();
        if (needle.Length == 0)
            return all;

        var lower = needle.ToLowerInvariant();
        var hits = new List<ChatSummary>();
        foreach (var summary in all)
        {
            if (summary.Title.Contains(needle, StringComparison.OrdinalIgnoreCase))
            {
                hits.Add(summary);
                continue;
            }

            lock (CacheGate)
            {
                if (TextCache.TryGetValue(PathOf(summary.Id), out var hit)
                    && hit.Text.Contains(lower, StringComparison.Ordinal))
                    hits.Add(summary);
            }
        }

        return hits;
    }

    /// <summary>索引只留对话正文:用户说的话、模型的结论、上下文摘要。</summary>
    private static string BuildSearchText(ChatSession session)
    {
        var text = new StringBuilder();
        foreach (var message in session.Messages)
        {
            if (message.Role == "tool")
                continue;
            if (!string.IsNullOrEmpty(message.Content))
                text.Append(message.Content).Append('\n');
            if (!string.IsNullOrEmpty(message.Display))
                text.Append(message.Display).Append('\n');
            if (text.Length >= MaxIndexChars)
                break;
        }

        return text.Length <= MaxIndexChars
            ? text.ToString().ToLowerInvariant()
            : text.ToString(0, MaxIndexChars).ToLowerInvariant();
    }

    public static ChatSession? Load(string id)
    {
        var path = PathOf(id);
        if (!File.Exists(path))
            return null;

        try
        {
            return JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(path), JsonOptions);
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取对话存档失败 {id}: {ex.Message}");
            return null;
        }
    }

    public static void Save(ChatSession session)
    {
        var path = PathOf(session.Id);
        var tmp = path + ".tmp";
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            session.UpdatedUtc = DateTime.UtcNow;
            // 先写临时文件再原子替换:写一半崩溃/断电不会损坏已有存档。
            File.WriteAllText(tmp, JsonSerializer.Serialize(session, JsonOptions));
            File.Move(tmp, path, overwrite: true);
            lock (CacheGate)
            {
                SummaryCache.Remove(path);
                TextCache.Remove(path);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存对话存档失败: {ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* 清不掉就算了 */ }
        }
    }

    public static void Delete(string id)
    {
        try
        {
            var path = PathOf(id);
            if (File.Exists(path))
                File.Delete(path);
            lock (CacheGate)
            {
                SummaryCache.Remove(path);
                TextCache.Remove(path);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"删除对话存档失败 {id}: {ex.Message}");
        }
    }

    /// <summary>标题取首条用户消息,截断到 30 字。</summary>
    public static string TitleFrom(IEnumerable<ChatMessage> messages)
    {
        var first = messages.FirstOrDefault(m => m.Role == "user" && !string.IsNullOrWhiteSpace(m.Content));
        var text = first?.Content?.ReplaceLineEndings(" ").Trim() ?? "新对话";
        return text.Length <= 30 ? text : text[..30] + "…";
    }

    // id 只允许字母数字与连字符,防路径穿越。
    private static string PathOf(string id)
    {
        var safe = new string(id.Where(c => char.IsLetterOrDigit(c) || c == '-').ToArray());
        return Path.Combine(Directory, safe + ".json");
    }
}