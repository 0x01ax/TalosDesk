using System.IO;
using System.Text;
using System.Text.Json;
using TalosDesk.Ssh;

namespace TalosDesk.Agent;

/// <summary>模型发起的 SFTP 操作在审批和执行前必须变成同一种结构化意图。</summary>
public sealed record SftpToolIntent(
    string ToolName,
    string Session,
    string? Path,
    string? LocalPath,
    string? RemotePath,
    string? OldPath,
    string? NewPath,
    string? Content,
    int ContentByteLength,
    bool Directory,
    bool Overwrite)
{
    public bool IsWrite => ToolName is not ("sftp_list" or "sftp_read");

    /// <summary>审批卡只展示结构化摘要,不把完整文件内容塞进卡片。</summary>
    public string Summary => ToolName switch
    {
        "sftp_list" => $"SFTP 列目录\n会话: {Session}\n路径: {Path}",
        "sftp_read" => $"SFTP 读取文本\n会话: {Session}\n路径: {Path}",
        "sftp_write" => $"SFTP {(Overwrite ? "覆盖写入" : "新建文件")}\n会话: {Session}\n路径: {Path}\n内容: {ContentByteLength} 字节",
        "sftp_upload" => $"SFTP 上传\n会话: {Session}\n本机: {LocalPath}\n远端: {RemotePath}\n覆盖: {(Overwrite ? "是" : "否")}",
        "sftp_download" => $"SFTP 下载\n会话: {Session}\n远端: {RemotePath}\n本机: {LocalPath}\n覆盖: {(Overwrite ? "是" : "否")}",
        "sftp_mkdir" => $"SFTP 新建目录\n会话: {Session}\n路径: {Path}",
        "sftp_delete" => $"SFTP 删除{(Directory ? "目录" : "文件")}\n会话: {Session}\n路径: {Path}",
        "sftp_rename" => $"SFTP 重命名/移动\n会话: {Session}\n原路径: {OldPath}\n新路径: {NewPath}\n覆盖: {(Overwrite ? "是" : "否")}",
        _ => $"未知 SFTP 工具: {ToolName}",
    };

    public static SftpToolIntent Parse(string toolName, string? arguments)
    {
        if (toolName is not ("sftp_list" or "sftp_read" or "sftp_write" or "sftp_upload"
            or "sftp_download" or "sftp_mkdir" or "sftp_delete" or "sftp_rename"))
            throw new InvalidOperationException($"未知 SFTP 工具: {toolName}");

        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(arguments ?? "", new JsonDocumentOptions { MaxDepth = 16 });
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException("SFTP 参数不是有效 JSON", ex);
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new InvalidOperationException("SFTP 参数必须是 JSON 对象");

            var allowed = AllowedProperties(toolName);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in root.EnumerateObject())
            {
                if (!allowed.Contains(property.Name))
                    throw new InvalidOperationException($"SFTP 参数包含未知字段: {property.Name}");
                if (!seen.Add(property.Name))
                    throw new InvalidOperationException($"SFTP 参数包含重复字段: {property.Name}");
            }

            string RequiredString(string name)
            {
                if (!root.TryGetProperty(name, out var value) || value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException($"SFTP 参数 {name} 必须是字符串");
                var text = value.GetString()!;
                if (string.IsNullOrWhiteSpace(text) || text.Any(char.IsControl))
                    throw new InvalidOperationException($"SFTP 参数 {name} 不能为空或包含控制字符");
                return name == "session" ? text.Trim() : text;
            }

            bool OptionalBool(string name, bool fallback)
            {
                if (!root.TryGetProperty(name, out var value))
                    return fallback;
                if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidOperationException($"SFTP 参数 {name} 必须是布尔值");
                return value.GetBoolean();
            }

            var session = RequiredString("session");
            var path = toolName is "sftp_list" or "sftp_read" or "sftp_write" or "sftp_mkdir" or "sftp_delete"
                ? RequiredString("path") : null;
            var local = toolName is "sftp_upload" or "sftp_download" ? RequiredString("local_path") : null;
            var remote = toolName is "sftp_upload" or "sftp_download" ? RequiredString("remote_path") : null;
            var oldPath = toolName == "sftp_rename" ? RequiredString("old_path") : null;
            var newPath = toolName == "sftp_rename" ? RequiredString("new_path") : null;
            string? content = null;
            if (toolName == "sftp_write")
            {
                if (!root.TryGetProperty("content", out var value) || value.ValueKind != JsonValueKind.String)
                    throw new InvalidOperationException("SFTP 参数 content 必须是字符串");
                content = value.GetString()!;
            }

            return new SftpToolIntent(
                toolName, session, path, local, remote, oldPath, newPath, content,
                content is null ? 0 : Encoding.UTF8.GetByteCount(content),
                toolName == "sftp_delete" && OptionalBool("directory", false),
                toolName is "sftp_write" or "sftp_upload" or "sftp_download" or "sftp_rename"
                    ? OptionalBool("overwrite", true) : true);
        }
    }

    private static HashSet<string> AllowedProperties(string toolName) => toolName switch
    {
        "sftp_list" or "sftp_read" or "sftp_mkdir" => new(StringComparer.Ordinal) { "session", "path" },
        "sftp_write" => new(StringComparer.Ordinal) { "session", "path", "content", "overwrite" },
        "sftp_upload" or "sftp_download" => new(StringComparer.Ordinal)
            { "session", "local_path", "remote_path", "overwrite" },
        "sftp_delete" => new(StringComparer.Ordinal) { "session", "path", "directory" },
        "sftp_rename" => new(StringComparer.Ordinal) { "session", "old_path", "new_path", "overwrite" },
        _ => new(StringComparer.Ordinal),
    };
}

/// <summary>
/// SFTP 文件工具。只对 SSH 会话开放,复用应用自己的 SftpClient。
///
/// 每次调用单开一条 SFTP 连接、用完即关 —— 不跟终端会话抢通道,
/// 也不用维护常驻连接的生命周期。读类走只读审批,写/传类走写审批。
/// </summary>
public static class SftpTools
{
    private const string ListSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "path": { "type": "string", "description": "远端目录绝对路径,如 /etc" }
          },
          "required": ["session", "path"]
        }
        """;

    private const string ReadSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "path": { "type": "string", "description": "远端文件绝对路径" }
          },
          "required": ["session", "path"]
        }
        """;

    private const string WriteSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "path": { "type": "string", "description": "远端文件绝对路径" },
            "content": { "type": "string", "description": "要写入的完整文本内容" },
            "overwrite": { "type": "boolean", "description": "目标已存在时是否覆盖,默认 true" }
          },
          "required": ["session", "path", "content"]
        }
        """;

    private const string UploadSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "local_path": { "type": "string", "description": "本机文件绝对路径" },
            "remote_path": { "type": "string", "description": "远端目标绝对路径" },
            "overwrite": { "type": "boolean", "description": "目标已存在时是否覆盖,默认 true" }
          },
          "required": ["session", "local_path", "remote_path"]
        }
        """;

    private const string DownloadSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "remote_path": { "type": "string", "description": "远端文件绝对路径" },
            "local_path": { "type": "string", "description": "本机保存绝对路径" },
            "overwrite": { "type": "boolean", "description": "目标已存在时是否覆盖,默认 true" }
          },
          "required": ["session", "remote_path", "local_path"]
        }
        """;

    private const string MkdirSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "path": { "type": "string", "description": "要新建的远端目录绝对路径" }
          },
          "required": ["session", "path"]
        }
        """;

    private const string DeleteSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "path": { "type": "string", "description": "要删除的远端文件/目录绝对路径" },
            "directory": { "type": "boolean", "description": "删的是目录时填 true(目录须为空),默认 false 删文件" }
          },
          "required": ["session", "path"]
        }
        """;

    private const string RenameSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "SSH 会话的 id 或标题" },
            "old_path": { "type": "string", "description": "远端原绝对路径" },
            "new_path": { "type": "string", "description": "远端新绝对路径" },
            "overwrite": { "type": "boolean", "description": "目标已存在时是否覆盖,默认 true" }
          },
          "required": ["session", "old_path", "new_path"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec("sftp_list", "列出 SSH 主机上指定目录的文件(名称/类型/大小/修改时间)。", ListSchema),
        new ToolSpec("sftp_read", "读取 SSH 主机上的文本文件,最多返回 64KB。", ReadSchema),
        new ToolSpec("sftp_write", "把文本内容整文件写入 SSH 主机(覆盖)。", WriteSchema),
        new ToolSpec("sftp_upload", "把本机文件上传到 SSH 主机。", UploadSchema),
        new ToolSpec("sftp_download", "把 SSH 主机上的文件下载到本机。", DownloadSchema),
        new ToolSpec("sftp_mkdir", "在 SSH 主机上新建目录。", MkdirSchema),
        new ToolSpec("sftp_delete", "删除 SSH 主机上的文件或空目录。不可撤销;直接调用,应用会弹审批卡让用户确认。", DeleteSchema),
        new ToolSpec("sftp_rename", "重命名/移动 SSH 主机上的文件或目录。", RenameSchema),
    };

    public static bool IsSftpTool(string? name) =>
        name?.StartsWith("sftp_", StringComparison.Ordinal) == true;

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        SftpToolIntent intent;
        try
        {
            intent = SftpToolIntent.Parse(call.Function.Name, call.Function.Arguments);
        }
        catch (Exception ex) when (ex is InvalidOperationException or JsonException)
        {
            return $"SFTP 参数无效,操作未执行: {ex.Message}";
        }

        try
        {
            var session = HostSessions.Resolve(context.Sessions(), intent.Session);
            if (session is null)
                return Fail(intent, context, $"没有这个会话: {intent.Session}");
            if (session.Ssh is null)
                return Fail(intent, context, "该会话不是 SSH 连接,没有文件服务");
            if (!session.Alive)
                return Fail(intent, context, "该会话已断开");

            // Agent 的文件操作不提供交互式指纹确认;未知或变化指纹一律失败关闭。
            var options = session.Ssh.ToConnectOptions(interactive: false);

            // SftpClient 是同步阻塞的,放到线程池,别卡住 UI。
            return await Task.Run(() => Run(intent, options, ct, context), ct);
        }
        catch (OperationCanceledException)
        {
            return Fail(intent, context, "已取消");
        }
        catch (Exception ex)
        {
            return Fail(intent, context, $"文件操作失败: {ex.Message}");
        }
    }

    /// <summary>写类工具失败时也落一条变更记录(状态失败、文件实际未改),再回错误文本。</summary>
    private static string Fail(SftpToolIntent intent, ToolContext? context, string message)
    {
        var change = FileChanges.FromIntent(intent, FileChangeStatus.Failed);
        if (change is not null)
            context?.FileChanged?.Invoke(change);
        return message;
    }

    /// <summary>写操作前尽量读旧文本给变更清单算增删行数;读不到/被截断/取消之外的错误都当无旧内容。</summary>
    private static string? TryReadText(SftpClient client, string path, CancellationToken ct)
    {
        try
        {
            var read = client.ReadText(path, ct);
            return read.Truncated ? null : read.Text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return null;
        }
    }

    private static string Run(SftpToolIntent intent, SshConnectOptions options, CancellationToken ct, ToolContext context)
    {
        using var client = SftpClient.Open(options, null, ct);

        switch (intent.ToolName)
        {
            case "sftp_list":
            {
                var entries = client.ListDirectory(intent.Path!, ct);
                if (entries.Count == 0)
                    return "(空目录)";
                var lines = entries.Select(e =>
                    $"{(e.IsDirectory ? "d" : "-")} {e.SizeText,10} {e.Modified:yyyy-MM-dd HH:mm} {e.Name}");
                return string.Join("\n", lines);
            }

            case "sftp_read":
            {
                var read = client.ReadText(intent.Path!, ct);
                return read.Truncated
                    ? read.Text + $"\n…(文件过大,已截断到前 {read.BytesRead} 字节)"
                    : read.Text;
            }

            case "sftp_write":
            {
                // 覆盖前尽量读旧内容,给变更清单算出真实增删行数;读不到(新文件/超限)就当新建。
                var oldText = TryReadText(client, intent.Path!, ct);
                var temp = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(temp, intent.Content ?? "", new UTF8Encoding(false));
                    client.Upload(temp, intent.Path!, null, ct, resume: false, overwrite: intent.Overwrite);
                    var (added, removed) = oldText is null
                        ? (FileChanges.CountLines(intent.Content), 0)
                        : FileChanges.DiffLines(oldText, intent.Content);
                    Notify(context, new FileChange
                    {
                        Path = intent.Path!,
                        Session = intent.Session,
                        Kind = oldText is null ? FileChangeKind.Added : FileChangeKind.Modified,
                        Added = added,
                        Removed = removed,
                    });
                    return $"已写入 {intent.Path}({intent.ContentByteLength} 字节)";
                }
                finally
                {
                    File.Delete(temp);
                }
            }

            case "sftp_upload":
            {
                if (!File.Exists(intent.LocalPath))
                    return Fail(intent, context, $"本机文件不存在: {intent.LocalPath}");
                client.Upload(intent.LocalPath!, intent.RemotePath!, null, ct,
                    resume: false, overwrite: intent.Overwrite);
                Notify(context, new FileChange
                {
                    Path = intent.RemotePath!,
                    Session = intent.Session,
                    Kind = intent.Overwrite ? FileChangeKind.Modified : FileChangeKind.Added,
                    Added = FileChanges.CountLines(FileChanges.ReadLocalText(intent.LocalPath)),
                });
                return $"已上传 {intent.LocalPath} → {intent.RemotePath}";
            }

            case "sftp_download":
            {
                var oldLocal = FileChanges.ReadLocalText(intent.LocalPath);
                client.Download(intent.RemotePath!, intent.LocalPath!, null, ct,
                    resume: false, overwrite: intent.Overwrite);
                var newLocal = FileChanges.ReadLocalText(intent.LocalPath);
                var (added, removed) = oldLocal is null
                    ? (FileChanges.CountLines(newLocal), 0)
                    : FileChanges.DiffLines(oldLocal, newLocal);
                Notify(context, new FileChange
                {
                    Path = intent.LocalPath!,
                    Session = intent.Session,
                    Kind = oldLocal is null ? FileChangeKind.Added : FileChangeKind.Modified,
                    Added = added,
                    Removed = removed,
                });
                return $"已下载 {intent.RemotePath} → {intent.LocalPath}";
            }

            case "sftp_mkdir":
                client.CreateDirectory(intent.Path!, ct);
                return $"已新建目录 {intent.Path}";

            case "sftp_delete":
            {
                var oldText = intent.Directory ? null : TryReadText(client, intent.Path!, ct);
                if (intent.Directory)
                    client.DeleteDirectory(intent.Path!, ct);
                else
                    client.DeleteFile(intent.Path!, ct);
                Notify(context, new FileChange
                {
                    Path = intent.Path!,
                    Session = intent.Session,
                    Kind = FileChangeKind.Deleted,
                    Removed = FileChanges.CountLines(oldText),
                });
                return $"已删除 {(intent.Directory ? "目录" : "文件")} {intent.Path}";
            }

            case "sftp_rename":
            {
                client.Rename(intent.OldPath!, intent.NewPath!, ct, overwrite: intent.Overwrite);
                Notify(context, new FileChange
                {
                    Path = intent.NewPath!,
                    OldPath = intent.OldPath,
                    Session = intent.Session,
                    Kind = FileChangeKind.Renamed,
                });
                return $"已重命名 {intent.OldPath} → {intent.NewPath}";
            }

            default:
                return $"没有这个工具: {intent.ToolName}";
        }
    }

    /// <summary>写操作成功后通知面板(在后台线程回调,面板自己切 UI 线程)。</summary>
    private static void Notify(ToolContext? context, FileChange change) =>
        context?.FileChanged?.Invoke(change);
}