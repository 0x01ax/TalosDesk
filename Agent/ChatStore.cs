using System.IO;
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
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Directory => Path.Combine(Settings.Directory, "chats");

    public static string NewId() => DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-") + Guid.NewGuid().ToString("N")[..6];

    /// <summary>全部存档摘要,按更新时间倒序。读坏的单个文件跳过,不拖垮整列表。</summary>
    public static IReadOnlyList<ChatSummary> List()
    {
        if (!System.IO.Directory.Exists(Directory))
            return Array.Empty<ChatSummary>();

        var summaries = new List<ChatSummary>();
        foreach (var file in System.IO.Directory.EnumerateFiles(Directory, "*.json"))
        {
            try
            {
                var session = JsonSerializer.Deserialize<ChatSession>(File.ReadAllText(file), JsonOptions);
                if (session is null || string.IsNullOrEmpty(session.Id))
                    continue;
                summaries.Add(new ChatSummary(session.Id, session.Title, session.UpdatedUtc, session.Messages.Count));
            }
            catch (Exception ex)
            {
                AppLog.Write($"读取对话存档失败 {file}: {ex.Message}");
            }
        }

        return summaries.OrderByDescending(s => s.UpdatedUtc).ToList();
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
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            session.UpdatedUtc = DateTime.UtcNow;
            File.WriteAllText(PathOf(session.Id), JsonSerializer.Serialize(session, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存对话存档失败: {ex.Message}");
        }
    }

    public static void Delete(string id)
    {
        try
        {
            var path = PathOf(id);
            if (File.Exists(path))
                File.Delete(path);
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