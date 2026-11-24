using System.IO;
using System.Text;
using System.Text.Json;
using TalosDesk.Ssh;

namespace TalosDesk.Agent;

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
            "path": { "type": "string", "description": "远端文件绝对路径(整文件覆盖)" },
            "content": { "type": "string", "description": "要写入的完整文本内容" }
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
            "remote_path": { "type": "string", "description": "远端目标绝对路径" }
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
            "local_path": { "type": "string", "description": "本机保存绝对路径" }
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
            "new_path": { "type": "string", "description": "远端新绝对路径" }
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
        new ToolSpec("sftp_delete", "删除 SSH 主机上的文件或空目录。不可撤销,先跟用户确认。", DeleteSchema),
        new ToolSpec("sftp_rename", "重命名/移动 SSH 主机上的文件或目录。", RenameSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
            var session = HostSessions.Resolve(context.Sessions(), selector);
            if (session is null)
                return $"没有这个会话: {selector ?? "(未指定)"}";
            if (session.Ssh is null)
                return "该会话不是 SSH 连接,没有文件服务";
            if (!session.Alive)
                return "该会话已断开";

            var options = session.Ssh.ToConnectOptions();

            // SftpClient 是同步阻塞的,放到线程池,别卡住 UI。
            return await Task.Run(() => Run(call.Function.Name, args, options, ct), ct);
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"文件操作失败: {ex.Message}";
        }
    }

    private static string Run(string tool, JsonElement args, SshConnectOptions options, CancellationToken ct)
    {
        using var client = SftpClient.Open(options);

        switch (tool)
        {
            case "sftp_list":
            {
                var path = Require(args, "path");
                var entries = client.ListDirectory(path);
                if (entries.Count == 0)
                    return "(空目录)";
                var lines = entries.Select(e =>
                    $"{(e.IsDirectory ? "d" : "-")} {e.SizeText,10} {e.Modified:yyyy-MM-dd HH:mm} {e.Name}");
                return string.Join("\n", lines);
            }

            case "sftp_read":
            {
                var path = Require(args, "path");
                var temp = Path.GetTempFileName();
                try
                {
                    client.Download(path, temp, null, ct);
                    var text = File.ReadAllText(temp, Encoding.UTF8);
                    return text.Length <= 65536
                        ? text
                        : text[..65536] + "\n…(文件过大,已截断到 64KB)";
                }
                finally
                {
                    File.Delete(temp);
                }
            }

            case "sftp_write":
            {
                var path = Require(args, "path");
                var content = args.TryGetProperty("content", out var c) ? c.GetString() ?? "" : "";
                var temp = Path.GetTempFileName();
                try
                {
                    File.WriteAllText(temp, content, Encoding.UTF8);
                    client.Upload(temp, path, null, ct);
                    return $"已写入 {path}({Encoding.UTF8.GetByteCount(content)} 字节)";
                }
                finally
                {
                    File.Delete(temp);
                }
            }

            case "sftp_upload":
            {
                var local = Require(args, "local_path");
                var remote = Require(args, "remote_path");
                if (!File.Exists(local))
                    return $"本机文件不存在: {local}";
                client.Upload(local, remote, null, ct);
                return $"已上传 {local} → {remote}";
            }

            case "sftp_download":
            {
                var remote = Require(args, "remote_path");
                var local = Require(args, "local_path");
                client.Download(remote, local, null, ct);
                return $"已下载 {remote} → {local}";
            }

            case "sftp_mkdir":
            {
                var path = Require(args, "path");
                client.CreateDirectory(path);
                return $"已新建目录 {path}";
            }

            case "sftp_delete":
            {
                var path = Require(args, "path");
                var isDir = args.TryGetProperty("directory", out var dv) && dv.ValueKind == JsonValueKind.True;
                if (isDir)
                    client.DeleteDirectory(path);
                else
                    client.DeleteFile(path);
                return $"已删除 {(isDir ? "目录" : "文件")} {path}";
            }

            case "sftp_rename":
            {
                var old = Require(args, "old_path");
                var @new = Require(args, "new_path");
                client.Rename(old, @new);
                return $"已重命名 {old} → {@new}";
            }

            default:
                return $"没有这个工具: {tool}";
        }
    }

    private static string Require(JsonElement args, string name)
    {
        var value = args.TryGetProperty(name, out var v) ? v.GetString() : null;
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"{name} 不能为空");
        return value!;
    }
}