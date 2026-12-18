using System.IO;
using System.Text.Json.Serialization;

namespace TalosDesk.Agent;

/// <summary>变更类型(与 git 简写一致)。</summary>
public static class FileChangeKind
{
    public const string Added = "A";
    public const string Modified = "M";
    public const string Deleted = "D";
    public const string Renamed = "R";
}

/// <summary>一次文件操作的审批/执行结果。</summary>
public static class FileChangeStatus
{
    public const string Accepted = "accepted";
    public const string Denied = "denied";
    public const string Failed = "failed";
}

/// <summary>
/// 助手一次文件操作的变更记录:面板顶部「变更文件」条用,随会话存档。
/// 同一文件多次操作合并为一条(类型与增删行数取最近一次,状态记该次审批结果)。
/// </summary>
public sealed class FileChange
{
    public string Path { get; set; } = "";
    public string? OldPath { get; set; }
    public string Session { get; set; } = "";
    public string Kind { get; set; } = FileChangeKind.Modified;
    public int Added { get; set; }
    public int Removed { get; set; }
    public string Status { get; set; } = FileChangeStatus.Accepted;

    [JsonIgnore] public bool IsAccepted => Status == FileChangeStatus.Accepted;
    [JsonIgnore] public bool IsDenied => Status == FileChangeStatus.Denied;
    [JsonIgnore] public bool IsFailed => Status == FileChangeStatus.Failed;
}

/// <summary>
/// 变更文件规则:把 SFTP 写类工具调用/结果翻成 FileChange,
/// 并负责行数统计、合并与旧存档历史回放。纯逻辑,单独钉测试。
/// </summary>
public static class FileChanges
{
    /// <summary>文本行数:末尾换行不额外算一行,空文本 0 行。</summary>
    public static int CountLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;
        var lines = 0;
        foreach (var ch in text)
        {
            if (ch == '\n')
                lines++;
        }
        return text[^1] == '\n' ? lines : lines + 1;
    }

    /// <summary>
    /// 行级增删近似:去掉公共首尾行,中间旧行算删除、新行算新增。
    /// 不做完整 LCS —— 只求给出与编辑器 diff 同量级的 +/- 数,代价 O(n)。
    /// </summary>
    public static (int Added, int Removed) DiffLines(string? oldText, string? newText)
    {
        var before = SplitLines(oldText);
        var after = SplitLines(newText);
        var head = 0;
        while (head < before.Length && head < after.Length
            && string.Equals(before[head], after[head], StringComparison.Ordinal))
            head++;
        var tail = 0;
        while (tail < before.Length - head && tail < after.Length - head
            && string.Equals(before[before.Length - 1 - tail], after[after.Length - 1 - tail], StringComparison.Ordinal))
            tail++;
        return (after.Length - head - tail, before.Length - head - tail);
    }

    private static string[] SplitLines(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return Array.Empty<string>();
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (normalized.EndsWith('\n'))
            normalized = normalized[..^1];
        return normalized.Length == 0 ? Array.Empty<string>() : normalized.Split('\n');
    }

    /// <summary>从 SFTP 意图生成变更记录;非写类工具(读/列目录/建目录)返回 null。</summary>
    public static FileChange? FromIntent(SftpToolIntent intent, string status = FileChangeStatus.Accepted)
    {
        switch (intent.ToolName)
        {
            case "sftp_write":
                return new FileChange
                {
                    Path = intent.Path ?? "",
                    Session = intent.Session,
                    Kind = intent.Overwrite ? FileChangeKind.Modified : FileChangeKind.Added,
                    Added = CountLines(intent.Content),
                    Status = status,
                };
            case "sftp_upload":
                return new FileChange
                {
                    Path = intent.RemotePath ?? "",
                    Session = intent.Session,
                    Kind = intent.Overwrite ? FileChangeKind.Modified : FileChangeKind.Added,
                    Added = CountLines(ReadLocalText(intent.LocalPath)),
                    Status = status,
                };
            case "sftp_download":
                return new FileChange
                {
                    Path = intent.LocalPath ?? "",
                    Session = intent.Session,
                    Kind = intent.Overwrite ? FileChangeKind.Modified : FileChangeKind.Added,
                    Status = status,
                };
            case "sftp_delete":
                return new FileChange
                {
                    Path = intent.Path ?? "",
                    Session = intent.Session,
                    Kind = FileChangeKind.Deleted,
                    Status = status,
                };
            case "sftp_rename":
                return new FileChange
                {
                    Path = intent.NewPath ?? "",
                    OldPath = intent.OldPath,
                    Session = intent.Session,
                    Kind = FileChangeKind.Renamed,
                    Status = status,
                };
            default:
                return null;
        }
    }

    /// <summary>从工具调用参数生成变更记录(解析失败或非写类返回 null)。</summary>
    public static FileChange? FromToolCall(ToolCall call, string status = FileChangeStatus.Accepted)
    {
        if (!SftpTools.IsSftpTool(call.Function.Name))
            return null;
        try
        {
            return FromIntent(SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments), status);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>把一条变更并入会话清单:同会话同路径(重命名连旧路径)原地覆盖,否则追加。</summary>
    public static void Merge(IList<FileChange> list, FileChange change)
    {
        for (var i = 0; i < list.Count; i++)
        {
            var existing = list[i];
            if (!string.Equals(existing.Session, change.Session, StringComparison.Ordinal))
                continue;
            var hit = string.Equals(existing.Path, change.Path, StringComparison.Ordinal)
                || (change.Kind == FileChangeKind.Renamed
                    && string.Equals(existing.Path, change.OldPath, StringComparison.Ordinal));
            if (!hit)
                continue;
            list[i] = change;
            return;
        }
        list.Add(change);
    }

    /// <summary>
    /// 旧存档没存变更清单时,从历史里的写类工具调用与结果重建:
    /// 结果写明「拒绝/未执行」记为已拒绝,失败记为失败,其余记为已接受。
    /// </summary>
    public static List<FileChange> FromHistory(IReadOnlyList<ChatMessage> messages)
    {
        var results = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var message in messages)
        {
            if (message.Role == "tool" && !string.IsNullOrEmpty(message.ToolCallId) && message.Content is not null)
                results[message.ToolCallId] = message.Content;
        }

        var changes = new List<FileChange>();
        foreach (var message in messages)
        {
            if (message.Role != "assistant" || message.ToolCalls is not { Count: > 0 })
                continue;
            foreach (var call in message.ToolCalls)
            {
                var status = results.TryGetValue(call.Id, out var result)
                    ? StatusFromResult(result)
                    : FileChangeStatus.Accepted;
                var change = FromToolCall(call, status);
                if (change is not null)
                    Merge(changes, change);
            }
        }
        return changes;
    }

    private static string StatusFromResult(string result)
    {
        if (result.Contains("拒绝", StringComparison.Ordinal) || result.Contains("未执行", StringComparison.Ordinal))
            return FileChangeStatus.Denied;
        if (result.Contains("参数无效", StringComparison.Ordinal)
            || result.Contains("失败", StringComparison.Ordinal)
            || result.Contains("没有这个会话", StringComparison.Ordinal)
            || result.Contains("已断开", StringComparison.Ordinal)
            || result.Contains("不是 SSH", StringComparison.Ordinal)
            || result == "已取消")
            return FileChangeStatus.Failed;
        return FileChangeStatus.Accepted;
    }

    /// <summary>文件名(路径最后一段),给变更清单行用。</summary>
    public static string FileNameOf(string path)
    {
        var trimmed = (path ?? "").TrimEnd('/', '\\');
        var cut = trimmed.LastIndexOfAny(new[] { '/', '\\' });
        return cut >= 0 && cut < trimmed.Length - 1 ? trimmed[(cut + 1)..] : trimmed;
    }

    /// <summary>尽量读本地文本(限 2MB,读不到/非文本返回 null),给上传/下载统计行数。</summary>
    public static string? ReadLocalText(string? path)
    {
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return null;
            var info = new FileInfo(path);
            if (info.Length > 2 * 1024 * 1024)
                return null;
            return File.ReadAllText(path);
        }
        catch
        {
            return null;
        }
    }
}
