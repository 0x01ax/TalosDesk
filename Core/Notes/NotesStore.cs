using System.IO;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Notes;

/// <summary>代码片段:一条可复用的命令、脚本或配置文本。</summary>
public sealed class SnippetRecord
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
    public string Note { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>独立笔记:标题 + 正文,与主机详情里的「备注」互不相干。</summary>
public sealed class NoteRecord
{
    public string Id { get; set; } = "";
    public string Title { get; set; } = "";
    public string Content { get; set; } = "";
    public DateTime UpdatedUtc { get; set; }
}

/// <summary>
/// 代码片段与独立笔记的本地库。
///
/// 存 %APPDATA%\TalosDesk\notes.json(片段与笔记同在一个文件,结构简单、便于备份)。
/// 写入先落临时文件再改名,避免写一半断电把整份内容写废。
/// </summary>
public sealed class NotesStore
{
    private sealed class FileModel
    {
        public List<SnippetRecord>? Snippets { get; set; } = new();
        public List<NoteRecord>? Notes { get; set; } = new();
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<SnippetRecord> _snippets = new();
    private readonly List<NoteRecord> _notes = new();
    private readonly string _filePath;

    public static string DefaultFilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "notes.json");

    public static NotesStore Instance { get; } = new(DefaultFilePath);

    public string FilePath => _filePath;

    public IReadOnlyList<SnippetRecord> Snippets => _snippets;
    public IReadOnlyList<NoteRecord> Notes => _notes;

    /// <summary>测试用:落到指定文件,不碰用户目录里的那份。</summary>
    internal NotesStore(string filePath)
    {
        _filePath = filePath;
        Load();
    }

    public void Load()
    {
        _snippets.Clear();
        _notes.Clear();
        try
        {
            if (!File.Exists(_filePath))
                return;

            var model = JsonSerializer.Deserialize<FileModel>(File.ReadAllText(_filePath), JsonOptions);
            if (model is null)
                return;

            if (model.Snippets is not null)
            {
                foreach (var item in model.Snippets)
                {
                    if (item is not null && !string.IsNullOrEmpty(item.Id))
                        _snippets.Add(item);
                }
            }

            if (model.Notes is not null)
            {
                foreach (var item in model.Notes)
                {
                    if (item is not null && !string.IsNullOrEmpty(item.Id))
                        _notes.Add(item);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取笔记失败: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(_filePath);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);

            var model = new FileModel { Snippets = _snippets, Notes = _notes };
            var temp = _filePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(model, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, _filePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存笔记失败: {ex.Message}");
        }
    }

    // ---- 代码片段 ----

    public SnippetRecord AddSnippet(string name, string command, string note = "")
    {
        var record = new SnippetRecord
        {
            Id = NewId(),
            Name = name.Trim(),
            Command = command.Trim(),
            Note = note.Trim(),
            UpdatedUtc = DateTime.UtcNow,
        };
        _snippets.Insert(0, record);
        Save();
        return record;
    }

    public bool UpdateSnippet(string id, string name, string command, string note = "")
    {
        var record = _snippets.FirstOrDefault(item => item.Id == id);
        if (record is null)
            return false;

        record.Name = name.Trim();
        record.Command = command.Trim();
        record.Note = note.Trim();
        record.UpdatedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool RemoveSnippet(string id)
    {
        var removed = _snippets.RemoveAll(item => item.Id == id) > 0;
        if (removed)
            Save();
        return removed;
    }

    // ---- 独立笔记 ----

    public NoteRecord AddNote(string title, string content)
    {
        var record = new NoteRecord
        {
            Id = NewId(),
            Title = title.Trim(),
            Content = content.Trim(),
            UpdatedUtc = DateTime.UtcNow,
        };
        _notes.Insert(0, record);
        Save();
        return record;
    }

    public bool UpdateNote(string id, string title, string content)
    {
        var record = _notes.FirstOrDefault(item => item.Id == id);
        if (record is null)
            return false;

        record.Title = title.Trim();
        record.Content = content.Trim();
        record.UpdatedUtc = DateTime.UtcNow;
        Save();
        return true;
    }

    public bool RemoveNote(string id)
    {
        var removed = _notes.RemoveAll(item => item.Id == id) > 0;
        if (removed)
            Save();
        return removed;
    }

    // ---- 筛选与发送 ----

    public static IEnumerable<SnippetRecord> FilterSnippets(IEnumerable<SnippetRecord> source, string? query)
    {
        var needle = query?.Trim() ?? "";
        if (needle.Length == 0)
            return source;

        return source.Where(item =>
            Contains(item.Name, needle) || Contains(item.Command, needle) || Contains(item.Note, needle));
    }

    public static IEnumerable<NoteRecord> FilterNotes(IEnumerable<NoteRecord> source, string? query)
    {
        var needle = query?.Trim() ?? "";
        if (needle.Length == 0)
            return source;

        return source.Where(item => Contains(item.Title, needle) || Contains(item.Content, needle));
    }

    /// <summary>
    /// 把片段或笔记正文转成终端输入:换行统一成回车(ConPTY 与 POSIX PTY 都认 \r),
    /// 去掉末尾空行,最后补一个回车执行。
    /// </summary>
    public static string ToTerminalInput(string text)
    {
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').TrimEnd('\n');
        if (normalized.Length == 0)
            return "";
        return normalized.Replace("\n", "\r") + "\r";
    }

    private static bool Contains(string text, string needle) =>
        text.Contains(needle, StringComparison.OrdinalIgnoreCase);

    private string NewId()
    {
        string id;
        do
        {
            id = Guid.NewGuid().ToString("N")[..12];
        }
        while (_snippets.Any(item => item.Id == id) || _notes.Any(item => item.Id == id));

        return id;
    }
}
