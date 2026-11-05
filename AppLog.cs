using System.IO;

namespace TalosDesk;

/// <summary>
/// 桌面版自己的运行日志。终端类软件出错时窗口往往正开着,
/// 弹窗会把用户挡在外面,所以失败一律先落盘再在状态栏提示。
/// </summary>
internal static class AppLog
{
    private static readonly object Gate = new();
    private static string _path = BuildPath();

    /// <summary>当前实际在写的文件。写不进本地目录时会变成临时目录下的那个。</summary>
    public static string FilePath => _path;

    private static string BuildPath()
    {
        var dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "TalosDesk");
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch
        {
            // 目录都建不出来就退回临时目录,日志本身不能成为新的失败点。
            return Path.Combine(Path.GetTempPath(), "talosdesk.log");
        }

        return Path.Combine(dir, "desktop.log");
    }

    public static void Write(string message)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}";
        lock (Gate)
        {
            // 常驻追加句柄:File.AppendAllText 每行都要开/写/关一次文件,
            // 画面刷新这类高频日志会把调用线程卡在磁盘 I/O 上。
            // AutoFlush 保证进程崩了日志也已经在盘上——日志不能为了省几次写而丢现场。
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    (_writer ??= Open(_path)).Write(line);
                    return;
                }
                catch
                {
                    // 本地目录写不进去(权限、磁盘、句柄)就退到临时目录。
                    // 出问题时日志就是唯一的现场,不能因为位置写不进去就整条丢掉 ——
                    // 而“写不进LOCALAPPDATA”和“进程在受限上下文里”往往是同一个原因。
                    try { _writer?.Dispose(); } catch { }
                    _writer = null;
                    var fallback = Path.Combine(Path.GetTempPath(), "talosdesk.log");
                    if (string.Equals(_path, fallback, StringComparison.OrdinalIgnoreCase))
                        return; // 临时目录也不行,只能放弃
                    _path = fallback;
                }
            }
        }
    }

    private static StreamWriter Open(string path) =>
        new(new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
        { AutoFlush = true };

    private static StreamWriter? _writer;
}
