using System.IO;
using System.Text;

namespace TalosDesk.Sessions;

/// <summary>
/// 会话日志录制:把终端可打印文本原样写进文件。
/// 默认一次录制一个文件,「标题-时间戳.log」,落在用户目录的 session-logs 下;
/// 也可以录到用户指定的文件(<see cref="StartFile"/>,已存在就追加,不截断旧内容)。
/// 每写必刷 —— 日志量不大,要紧的是崩溃/断线后文件还在、内容齐。
/// 写失败(盘满/权限)就停录并告状,不拖着会话陪葬。
/// </summary>
public sealed class SessionRecorder : IDisposable
{
    private StreamWriter? _writer;

    /// <summary>正在录的文件路径;没在录是 null。</summary>
    public string? FilePath { get; private set; }

    public bool IsRecording => _writer is not null;

    /// <summary>默认落盘目录:用户目录下的 session-logs。</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TalosDesk", "session-logs");

    /// <summary>默认目录最多留这么多份会话日志,再多的按最后写入时间淘汰最旧的。</summary>
    private const int MaxDefaultFiles = 50;

    /// <summary>默认文件名:「标题-时间.log」。外壳的保存对话框拿它预填。</summary>
    public static string DefaultFileName(string title) =>
        $"{Sanitize(title)}-{DateTime.Now:yyyyMMdd-HHmmss}.log";

    /// <summary>开录到默认目录,返回文件路径。dir 重载是给测试留的缝,不碰用户目录。</summary>
    public string Start(string title, string? dir = null)
    {
        Stop();
        var useDefaultDir = dir is null;
        dir ??= DefaultDirectory;
        Directory.CreateDirectory(dir);
        if (useDefaultDir)
            PruneOldest(dir);

        // 同一秒内同名标题再开录:后缀让路,不截断上一份。
        var name = DefaultFileName(title);
        var stem = Path.GetFileNameWithoutExtension(name);
        var path = Path.Combine(dir, name);
        for (var n = 2; File.Exists(path); n++)
            path = Path.Combine(dir, $"{stem}-{n}.log");

        return Open(path, title, append: false);
    }

    /// <summary>
    /// 开录到用户指定的文件,返回实际路径。父目录不在就建;
    /// 文件已存在就追加 —— 日志语义,旧内容不毁,新段落自带时间戳头。
    /// </summary>
    public string StartFile(string path, string title)
    {
        Stop();
        path = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        return Open(path, title, append: true);
    }

    private string Open(string path, string title, bool append)
    {
        _writer = new StreamWriter(path, append, Encoding.UTF8) { AutoFlush = true };
        _writer.WriteLine($"# Talos Desk 会话日志 · {title} · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        FilePath = path;
        return path;
    }

    /// <summary>追加一段可打印文本。没在录时调了也无副作用。</summary>
    public void Write(string text)
    {
        if (_writer is null)
            return;
        try
        {
            _writer.Write(text);
        }
        catch (Exception ex)
        {
            AppLog.Write($"会话日志写失败,已停录: {ex.Message}");
            Stop();
        }
    }

    public void Stop()
    {
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        FilePath = null;
    }

    /// <summary>
    /// 淘汰默认目录里最旧的会话日志。只清理默认目录 ——
    /// 用户自己指定目录去录的,那是他的归档,不能替他删。
    /// internal 是给测试留的缝,让它能在临时目录上验证。
    /// </summary>
    internal static void PruneOldest(string dir)
    {
        try
        {
            var files = new DirectoryInfo(dir).GetFiles("*.log");
            if (files.Length <= MaxDefaultFiles)
                return;

            foreach (var file in files.OrderByDescending(f => f.LastWriteTimeUtc).Skip(MaxDefaultFiles))
            {
                try { file.Delete(); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex)
        {
            // 清理失败不能拖累录制,记一笔就走。
            AppLog.Write($"会话日志清理失败: {ex.Message}");
        }
    }

    public void Dispose() => Stop();

    /// <summary>标题可能带文件名禁字(路径分隔符/冒号之类),统一换下划线。</summary>
    private static string Sanitize(string title)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(title.Length);
        foreach (var c in title)
            sb.Append(c < ' ' || "<>:\"/\\|?*".Contains(c) || Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        var name = sb.ToString().Trim();
        return name.Length == 0 ? "session" : name;
    }
}