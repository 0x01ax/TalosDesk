using System.IO;
using System.Text;
using TalosDesk.Sessions;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 会话日志录制:录的是能直接读的明文 —— VT 序列不进文件;
/// 录制器本身钉住「开了就落盘、停了就关句柄、写失败不拖会话」。
/// </summary>
public class SessionLogTests
{
    private static string TempDir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-tests", $"sesslog-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        return dir;
    }

    [Fact]
    public void VtScreenCapturesPlainTextWithoutEscapes()
    {
        var screen = new VtScreen(80, 24);
        var captured = new StringBuilder();
        screen.TextWritten += s => captured.Append(s);

        // 真彩 SGR + 光标移动 + 中文 + 换行:序列全剥,可见字符与换行留下。
        screen.Feed(Encoding.UTF8.GetBytes("\x1b[31m你好\x1b[0m world\x1b[2J\r\n第二行\r\n"));

        Assert.Equal("你好 world\n第二行\n", captured.ToString());
    }

    [Fact]
    public void CaptureIsSilentWithoutSubscriber()
    {
        // 没人订阅时 Feed 照常工作,不采集也不炸。
        var screen = new VtScreen(80, 24);
        screen.Feed(Encoding.UTF8.GetBytes("\x1b[31m红字\x1b[0m\r\n"));
        Assert.Equal("红字", screen.RowText(0));
    }

    [Fact]
    public void RecorderRoundTripsAndStopsCleanly()
    {
        var dir = TempDir();
        using var recorder = new SessionRecorder();
        var path = recorder.Start("甲会话", dir);

        Assert.True(recorder.IsRecording);
        recorder.Write("第一行\n");
        recorder.Write("第二行\n");
        recorder.Stop();
        Assert.False(recorder.IsRecording);

        var text = File.ReadAllText(path);
        Assert.Contains("# Talos Desk 会话日志 · 甲会话", text);
        Assert.Contains("第一行\n第二行\n", text);
    }

    [Fact]
    public void WriteAfterStopIsNoop()
    {
        var dir = TempDir();
        using var recorder = new SessionRecorder();
        var path = recorder.Start("乙", dir);
        recorder.Stop();
        recorder.Write("不该出现");
        Assert.DoesNotContain("不该出现", File.ReadAllText(path));
    }

    [Fact]
    public void TitleWithInvalidFileNameCharsStillProducesFile()
    {
        var dir = TempDir();
        using var recorder = new SessionRecorder();
        var path = recorder.Start("admin@10.0.0.1:22 / 主会话", dir);
        recorder.Write("x");
        recorder.Stop();
        Assert.True(File.Exists(path));
        Assert.DoesNotContain(":", Path.GetFileName(path));
    }

    [Fact]
    public void SameSecondSameTitleGetsDistinctFiles()
    {
        var dir = TempDir();
        using var a = new SessionRecorder();
        using var b = new SessionRecorder();
        var pa = a.Start("丙", dir);
        var pb = b.Start("丙", dir);
        Assert.NotEqual(pa, pb);
        a.Write("甲的内容");
        b.Write("乙的内容");
        a.Stop();
        b.Stop();
        Assert.Contains("甲的内容", File.ReadAllText(pa));
        Assert.Contains("乙的内容", File.ReadAllText(pb));
    }

    [Fact]
    public void StartFileUsesExactPathAndCreatesParent()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "sub", "我的日志.log");
        using var recorder = new SessionRecorder();
        var got = recorder.StartFile(path, "丁");

        Assert.Equal(Path.GetFullPath(path), got);
        recorder.Write("指定文件\n");
        recorder.Stop();
        Assert.Contains("指定文件", File.ReadAllText(path));
    }

    [Fact]
    public void StartFileAppendsInsteadOfTruncating()
    {
        var dir = TempDir();
        var path = Path.Combine(dir, "旧.log");
        File.WriteAllText(path, "旧内容\n");

        using var recorder = new SessionRecorder();
        recorder.StartFile(path, "戊");
        recorder.Write("新内容\n");
        recorder.Stop();

        var text = File.ReadAllText(path);
        Assert.Contains("旧内容", text);
        Assert.Contains("新内容", text);
    }

    [Fact]
    public void DefaultFileNameIsSanitizedTitlePlusTimestamp()
    {
        var name = SessionRecorder.DefaultFileName("admin@host:22");
        Assert.StartsWith("admin@host_22-", name);
        Assert.Matches(@"-\d{8}-\d{6}\.log$", name);
    }

    [Fact]
    public void PruneOldestKeepsTheNewestFilesOnly()
    {
        var dir = TempDir();
        // 造 55 份、写入时间逐份加一秒:谁该被留是确定的,不靠文件名猜。
        var baseTime = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        for (var i = 0; i < 55; i++)
        {
            var path = Path.Combine(dir, $"old-{i:D2}.log");
            File.WriteAllText(path, "x");
            File.SetLastWriteTimeUtc(path, baseTime.AddSeconds(i));
        }

        SessionRecorder.PruneOldest(dir);

        var kept = new DirectoryInfo(dir).GetFiles("*.log").Select(f => f.Name).OrderBy(n => n).ToArray();
        Assert.Equal(50, kept.Length);
        Assert.DoesNotContain("old-00.log", kept);
        Assert.Contains("old-54.log", kept);
    }
}