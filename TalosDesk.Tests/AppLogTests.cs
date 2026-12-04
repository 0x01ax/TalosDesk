using System.IO;
using TalosDesk;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// AppLog 是进程级静态句柄,Redirect 改的是全局状态。并行跑时兄弟测试写的日志
/// 会混进被测文件(实测抓到过「解密模型密钥失败」的行抢在第一行),
/// 所以这个集合必须与其他集合并行隔离。
/// </summary>
[CollectionDefinition("AppLog 全局重定向", DisableParallelization = true)]
public sealed class AppLogCollection
{
}

/// <summary>
/// <see cref="AppLog"/> 是队列 + 后台批量写:调用线程只入队,落盘由后台线程按批做。
/// 批量写最怕的是省了几次 syscall 却把日志丢了 —— 下面钉住「写了就一定落盘」。
///
/// 每个用例都把日志重定向到自己的临时文件,不碰用户目录里那份。
/// 注意:断言首行时间戳时要求文件里只有本用例写的行,所以本类必须独占运行。
/// </summary>
[Collection("AppLog 全局重定向")]
public class AppLogTests
{
    private static string TempLogPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-tests");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, $"applog-{Guid.NewGuid():N}.log");
    }

    /// <summary>
    /// 读日志必须用 <c>FileShare.ReadWrite</c>:AppLog 的追加句柄是常驻的(测试里 <c>Flush</c>
    /// 只刷盘不关句柄),而 <c>File.ReadAllText</c> 默认只共享读,碰上仍在写的句柄就报“文件被占用”。
    /// 真实场景里读日志的编辑器也大多是共享读写的。
    /// </summary>
    private static string ReadLog(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    [Fact]
    public void FlushWritesQueuedLinesToDisk()
    {
        var path = TempLogPath();
        AppLog.Redirect(path);

        AppLog.Write("第一条");
        AppLog.Write("第二条");
        AppLog.Flush();

        var text = ReadLog(path);
        Assert.Contains("第一条", text);
        Assert.Contains("第二条", text);
        // 时间戳是写进文件的一部分,排查时要靠它对齐现场。
        Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2}\.\d{3} 第一条", text);
    }

    [Fact]
    public void FlushIsIdempotent()
    {
        var path = TempLogPath();
        AppLog.Redirect(path);

        AppLog.Write("只此一行");
        AppLog.Flush();
        AppLog.Flush();

        var lines = ReadLog(path).Split('\n').Where(l => l.Contains("只此一行")).ToArray();
        Assert.Single(lines);
    }

    [Fact]
    public void OversizedLogIsRotatedToArchive()
    {
        var path = TempLogPath();
        AppLog.Redirect(path);

        // 先撑过上限,再写下一批 —— 轮转发生在「写入之前」,
        // 所以撑大文件的那批留在 .1 里,后面这行留在新文件里(不能反过来)。
        AppLog.Write(new string('x', 9 * 1024 * 1024));
        AppLog.Flush();
        AppLog.Write("触发轮转");
        AppLog.Flush();

        Assert.True(File.Exists(path + ".1"), "超过上限的日志应归档成 .1");
        Assert.True(new FileInfo(path + ".1").Length >= 8L * 1024 * 1024);
        Assert.DoesNotContain("触发轮转", ReadLog(path + ".1"));
        Assert.Contains("触发轮转", ReadLog(path));
    }

    [Fact]
    public void ConcurrentWritesLoseNothing()
    {
        var path = TempLogPath();
        AppLog.Redirect(path);

        const int Count = 200;
        Parallel.For(0, Count, i => AppLog.Write($"并发 {i}"));
        AppLog.Flush();

        var text = ReadLog(path);
        for (var i = 0; i < Count; i++)
            Assert.Contains($"并发 {i}", text);
    }

    [Fact]
    public void BackgroundPumpLandsWithoutExplicitFlush()
    {
        var path = TempLogPath();
        AppLog.Redirect(path);

        AppLog.Write("后台自己落盘");

        // 轮询到 2 秒:正常一批只要 250 毫秒,这里给足余量防 CI 抖动。
        var deadline = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < deadline)
        {
            if (File.Exists(path) && ReadLog(path).Contains("后台自己落盘"))
                return;

            Thread.Sleep(50);
        }

        Assert.Fail("后台线程没有在 2 秒内把日志落盘");
    }

    [Fact]
    public void RedirectSwitchesToTheNewFile()
    {
        var first = TempLogPath();
        AppLog.Redirect(first);
        AppLog.Write("写到第一个文件");
        AppLog.Flush();

        var second = TempLogPath();
        AppLog.Redirect(second);
        AppLog.Write("写到第二个文件");
        AppLog.Flush();

        Assert.Equal(second, AppLog.FilePath);
        Assert.Contains("写到第一个文件", ReadLog(first));
        Assert.Contains("写到第二个文件", ReadLog(second));
        Assert.DoesNotContain("写到第二个文件", ReadLog(first));
    }

    [Fact]
    public void ReadLinesWorksWhileAppendHandleIsOpen()
    {
        // 面板报过「文件被占用」:Flush 只刷盘不关句柄,等价于真实常驻追加;
        // 读方若用 File.ReadLines(默认 FileShare.Read)在这里必炸。
        // 别的测试类会并行往全局 AppLog 写,行数不可精确断言,认标记行。
        var path = TempLogPath();
        AppLog.Redirect(path);
        AppLog.Write("甲行");
        AppLog.Write("乙行");
        AppLog.Flush();

        var lines = AppLog.ReadLines(path).ToArray();
        Assert.Contains(lines, l => l.Contains("甲行"));
        Assert.Contains(lines, l => l.Contains("乙行"));
    }

    [Fact]
    public void ReadLinesOnMissingFileIsEmpty()
    {
        // 走路径重载:不依赖全局 Redirect,免得并行测试把文件建出来。
        Assert.Empty(AppLog.ReadLines(TempLogPath()).ToArray());
    }
}
