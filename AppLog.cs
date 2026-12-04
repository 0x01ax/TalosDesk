using System.IO;
using System.Text;

namespace TalosDesk;

/// <summary>
/// 桌面版自己的运行日志。终端类软件出错时窗口往往正开着,
/// 弹窗会把用户挡在外面,所以失败一律先落盘再在状态栏提示。
///
/// 【为什么是队列 + 后台线程】
/// 调用点遍布收帧线程、SSH 读线程、PTY 泵线程 —— 一次 <c>Write</c> 卡在磁盘 I/O 上,
/// 表现就是画面一点点爬着渲染、键盘半秒才回显。所以 <c>Write</c> 只入队,真正的写盘
/// 交给一条后台线程按批做:高频时一口气写一批(一次 syscall),低频时最多晚
/// <see cref="FlushInterval"/> 毫秒落盘。
///
/// 入队和写盘用两把锁分开:<c>Write</c> 只碰队列锁,永远不因为磁盘慢而被拖住。
///
/// 【会丢什么】
/// 进程被强杀时,队列里最多剩 <see cref="FlushInterval"/> 毫秒的内容没落盘。
/// 正常退出走 <see cref="Shutdown"/> 排空;真正的崩溃现场(未处理异常)由
/// <see cref="Flush"/> 在崩溃处理里补一次。
/// </summary>
internal static class AppLog
{
    /// <summary>队列攒这么久还没等到下一批就落盘。</summary>
    private const int FlushInterval = 250;

    /// <summary>队列上限。超过说明盘写不动了,丢新行比把内存吃光好 —— 但要记下丢了多少。</summary>
    private const int MaxPendingLines = 4096;

    /// <summary>
    /// 单个日志文件的上限。超过就归档成 .1,只保留最近一份。
    /// 以前只追加不轮转,本项目自己的 desktop.log 曾经长到 200MB ——
    /// 日志是排查现场用的,不该变成磁盘占用。
    /// </summary>
    private const long MaxLogBytes = 8L * 1024 * 1024;

    private static readonly object QueueLock = new();
    private static readonly object IoLock = new();
    private static readonly Queue<string> Pending = new();
    private static readonly AutoResetEvent Work = new(false);

    private static string _path = BuildPath();
    private static StreamWriter? _writer;
    private static Thread? _pump;
    private static int _dropped;

    /// <summary>当前文件已有多少字节(持 IoLock 写)。轮转判定只靠它,不再回查磁盘。</summary>
    private static long _written;

    /// <summary>Pump 已取走一批但还没落盘(QueueLock 保护)。
    /// Flush/Redirect 必须等它写完:不然「Flush 后一定落盘」不成立,
    /// Redirect 还会把上一批写进新文件 —— 并行测试里真踩过。</summary>
    private static bool _pumpBusy;

    /// <summary>当前实际在写的文件。写不进本地目录时会变成临时目录下的那个。</summary>
    public static string FilePath
    {
        get
        {
            lock (IoLock)
                return _path;
        }
    }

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
        lock (QueueLock)
        {
            if (_pump is null)
                StartPumpLocked();

            if (Pending.Count >= MaxPendingLines)
            {
                _dropped++;
                return;
            }

            Pending.Enqueue(line);
        }

        Work.Set();
    }

    /// <summary>把队列里剩下的行写下去。退出前、以及崩溃处理里调用。</summary>
    public static void Flush()
    {
        string text;
        lock (QueueLock)
            text = DrainLocked();

        lock (IoLock)
            EmitLocked(text);

        WaitPumpIdle();
    }

    /// <summary>退出前收尾:排空队列并关掉句柄。</summary>
    internal static void Shutdown()
    {
        Flush();
        lock (IoLock)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }

    /// <summary>测试专用:把日志改到指定文件。必须在写之前调用。</summary>
    internal static void Redirect(string path)
    {
        // 上一批还在 Pump 手里就先等它落进旧文件,再换路径。
        WaitPumpIdle();
        lock (IoLock)
        {
            try { _writer?.Dispose(); } catch { }
            _writer = null;
            _path = path;
        }
    }

    /// <summary>等 Pump 把手里那批写完。有界等待:日志路径绝不能把调用方挂死。</summary>
    private static void WaitPumpIdle()
    {
        for (var i = 0; i < 2000; i++)
        {
            lock (QueueLock)
            {
                if (!_pumpBusy)
                    return;
            }

            Thread.Sleep(1);
        }
    }

    private static void StartPumpLocked()
    {
        _pump = new Thread(Pump)
        {
            IsBackground = true,
            Name = "talosdesk-log",
        };
        _pump.Start();
    }

    private static void Pump()
    {
        while (true)
        {
            // 有活就立刻醒,没活等够一个间隔再兜底落盘。
            Work.WaitOne(FlushInterval);

            string text;
            lock (QueueLock)
            {
                text = DrainLocked();
                _pumpBusy = text.Length > 0;
            }

            if (text.Length == 0)
                continue;

            lock (IoLock)
                EmitLocked(text);

            lock (QueueLock)
                _pumpBusy = false;
        }
    }

    /// <summary>把队列拼成一段文本(调用方持 QueueLock)。</summary>
    private static string DrainLocked()
    {
        if (Pending.Count == 0 && _dropped == 0)
            return "";

        var builder = new StringBuilder(Pending.Count * 80);
        if (_dropped > 0)
        {
            builder.Append($"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} 日志队列溢出,丢弃 {_dropped} 行{Environment.NewLine}");
            _dropped = 0;
        }

        while (Pending.Count > 0)
            builder.Append(Pending.Dequeue());

        return builder.ToString();
    }

    /// <summary>真正写盘(调用方持 IoLock)。</summary>
    private static void EmitLocked(string text)
    {
        if (text.Length == 0)
            return;

        // 常驻追加句柄:每行开/写/关一次文件会让一次日志变成三次 syscall。
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                // 先轮转再写:启动后的第一行(版本/进程号)是排查入口,
                // 不能因为顺带触发了轮转就被丢在要丢弃的旧文件里。
                var writer = _writer ??= Open(_path);
                if (_written >= MaxLogBytes)
                {
                    RotateLocked();
                    writer = _writer = Open(_path);
                }

                writer.Write(text);
                writer.Flush();
                _written = writer.BaseStream.Position;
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

    /// <summary>把当前文件挪成 .1 并准备新建(调用方持 IoLock)。
    /// 挪不动就保持原文件继续追加,下一批再试:日志不能因为归档失败而断掉。</summary>
    private static void RotateLocked()
    {
        var size = _written;
        try { _writer?.Dispose(); } catch { }
        _writer = null;
        _written = 0;

        // 旧版遗留的巨型文件直接丢掉:挪成 .1 只是让那份磁盘占用换个名字继续堆着。
        if (size > MaxLogBytes * 4)
        {
            try { File.Delete(_path); } catch { }
            return;
        }

        var archive = _path + ".1";
        try
        {
            if (File.Exists(archive))
                File.Delete(archive);
            File.Move(_path, archive);
        }
        catch
        {
            // 挪不动(句柄被占、磁盘满):保持原样继续写。
        }
    }

    private static StreamWriter Open(string path)
    {
        // FileMode.Append 打开时就停在末尾,Position 直接就是现有长度 —— 不用再查一次文件。
        var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        _written = stream.Position;
        return new StreamWriter(stream);
    }

    /// <summary>
    /// 以读写共享读日志。追加句柄是常驻的,而 File.ReadLines/ReadAllText 默认
    /// FileShare.Read —— 读方的共享模式不容纳已存在的写句柄,会报「文件被占用」。
    /// 面板与助手工具读日志统一走这里,别再各写各的打开方式。
    /// </summary>
    internal static IEnumerable<string> ReadLines() => ReadLines(FilePath);

    /// <summary>路径重载是给测试留的缝:不碰全局状态,并行测试互不干扰。</summary>
    internal static IEnumerable<string> ReadLines(string path)
    {
        if (!File.Exists(path))
            yield break;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(fs, Encoding.UTF8);
        string? line;
        while ((line = reader.ReadLine()) is not null)
            yield return line;
    }
}
