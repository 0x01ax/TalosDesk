using System.Text;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// VT 屏幕是纯逻辑(一个字符网格),不碰 WPF,最适合做回归。
/// 这里只钉住「以前真的出过错」的行为,不追求把每个控制序列都覆盖一遍。
/// </summary>
public class VtScreenTests
{
    private static VtScreen NewScreen(int cols = 20, int rows = 4) => new(cols, rows);

    private static void Feed(VtScreen screen, string text) =>
        screen.Feed(Encoding.UTF8.GetBytes(text));

    [Fact]
    public void PlainTextLandsOnFirstRow()
    {
        var screen = NewScreen();
        Feed(screen, "hello");

        Assert.Equal("hello", screen.RowText(0));
        Assert.Equal(5, screen.CursorX);
        Assert.Equal(0, screen.CursorY);
    }

    [Fact]
    public void CarriageReturnAndNewlineMoveCursor()
    {
        var screen = NewScreen();
        Feed(screen, "ab\r\ncd");

        Assert.Equal("ab", screen.RowText(0));
        Assert.Equal("cd", screen.RowText(1));
        Assert.Equal(1, screen.CursorY);
        Assert.Equal(2, screen.CursorX);
    }

    [Fact]
    public void CursorPositionSequenceIsRelativeToScreen()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[2;3H");

        // CSI 的行列是 1 基的
        Assert.Equal(1, screen.CursorY);
        Assert.Equal(2, screen.CursorX);
    }

    [Fact]
    public void ClearScreenWipesVisibleRows()
    {
        var screen = NewScreen();
        Feed(screen, "abc\u001b[2J");

        Assert.Equal("", screen.RowText(0));
    }

    [Fact]
    public void WritingPastBottomPushesRowsIntoHistory()
    {
        var screen = NewScreen(20, 4);
        for (var i = 0; i < 10; i++)
            Feed(screen, $"line{i}\r\n");

        Assert.True(screen.HistoryCount > 0, "滚出屏幕的行应该进历史");
        // 最早那几行被挤到历史里,绝对行号从历史开头算
        Assert.Equal("line0", screen.RowText(0));
    }

    [Fact]
    public void WideCharactersTakeTwoCellsAndCopyBackWhole()
    {
        var screen = NewScreen();
        Feed(screen, "中文");

        // 每个汉字占两格:第二格是 continuation,复制时跳过,但光标要走满四格
        Assert.Equal("中文", screen.RowText(0));
        Assert.Equal(4, screen.CursorX);
    }

    [Fact]
    public void MultiByteCharacterSplitAcrossFeedsStillDecodes()
    {
        var screen = NewScreen();
        var bytes = Encoding.UTF8.GetBytes("中");
        Assert.Equal(3, bytes.Length);

        // 读串口/网络时一个字符被切在两次读取之间是常态
        foreach (var b in bytes)
            screen.Feed(new[] { b });

        Assert.Equal("中", screen.RowText(0));
    }

    [Fact]
    public void RowTextTrimsTrailingBlanks()
    {
        var screen = NewScreen();
        Feed(screen, "ab   ");

        Assert.Equal("ab", screen.RowText(0));
    }

    [Fact]
    public void ResizeKeepsTopLeftContent()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "abc");

        screen.Resize(10, 2);

        Assert.Equal("abc", screen.RowText(0));
        Assert.Equal(10, screen.Cols);
        Assert.Equal(2, screen.Rows);
    }

    [Fact]
    public void ResizeClampsCursorIntoNewBounds()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "\u001b[4;18H");
        Assert.Equal(3, screen.CursorY);

        screen.Resize(8, 2);

        Assert.InRange(screen.CursorX, 0, 7);
        Assert.InRange(screen.CursorY, 0, 1);
    }

    // ---- 私有模式(vim 这类全屏 TUI 的命脉)----

    [Fact]
    public void AltScreenHidesMainContentAndLeavingRestoresIt()
    {
        var screen = NewScreen();
        Feed(screen, "shell");
        Feed(screen, "\u001b[?1049h"); // vim 进场

        Assert.True(screen.AltScreen);
        Assert.Equal("", screen.RowText(0)); // 备用屏是独立空白网格
        Feed(screen, "vim");
        Assert.Equal("vim", screen.RowText(0));

        Feed(screen, "\u001b[?1049l"); // :q 退场
        Assert.False(screen.AltScreen);
        Assert.Equal("shell", screen.RowText(0));
        Assert.Equal(5, screen.CursorX); // 1049 带存/恢光标
    }

    [Fact]
    public void AltScreenScrollingDoesNotEnterHistory()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "\u001b[?1049h");
        for (var i = 0; i < 10; i++)
            Feed(screen, $"line{i}\r\n");

        Assert.Equal(0, screen.HistoryCount);
        Assert.Equal(4, screen.TotalRows);
    }

    [Fact]
    public void CursorVisibilityFollowsPrivateMode25()
    {
        var screen = NewScreen();
        Assert.True(screen.CursorVisible);

        Feed(screen, "\u001b[?25l");
        Assert.False(screen.CursorVisible);

        Feed(screen, "\u001b[?25h");
        Assert.True(screen.CursorVisible);
    }

    [Fact]
    public void BracketedPasteFollowsPrivateMode2004()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[?2004h");
        Assert.True(screen.BracketedPaste);

        Feed(screen, "\u001b[?2004l");
        Assert.False(screen.BracketedPaste);
    }

    [Fact]
    public void DecckmTogglesApplicationCursorKeys()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[?1h");
        Assert.True(screen.ApplicationCursorKeys);

        Feed(screen, "\u001b[?1l");
        Assert.False(screen.ApplicationCursorKeys);
    }

    [Fact]
    public void ResetRestoresMainScreenAndDefaultModes()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[?1049h\u001b[?25l\u001b[?1h\u001b[?2004h");

        screen.Reset();

        Assert.False(screen.AltScreen);
        Assert.True(screen.CursorVisible);
        Assert.False(screen.ApplicationCursorKeys);
        Assert.False(screen.BracketedPaste);
    }

    // ---- 对端查询应答(vim 启动会连发,不应答就是「进 vim 卡一下」)----

    private static string CollectReplies(VtScreen screen, string input)
    {
        var sb = new System.Text.StringBuilder();
        screen.Reply += seq => sb.Append(seq);
        Feed(screen, input);
        return sb.ToString();
    }

    [Fact]
    public void CursorPositionReportAnswersWithCursorCell()
    {
        var screen = NewScreen(20, 5);
        Feed(screen, "\u001b[3;7H"); // 光标摆到 (3,7)

        var reply = CollectReplies(screen, "\u001b[6n");

        Assert.Equal("\u001b[3;7R", reply);
    }

    [Fact]
    public void DeviceAttributesQueriesGetAnswers()
    {
        var screen = NewScreen();

        Assert.Equal("\u001b[?62;1;2;6;9c", CollectReplies(screen, "\u001b[c"));
        Assert.Equal("\u001b[>1;95;0c", CollectReplies(screen, "\u001b[>c"));
    }

    [Fact]
    public void OscColorQueryAnswersWithThemeColors()
    {
        var screen = NewScreen();
        screen.DefaultBackground = 0x112233;

        var reply = CollectReplies(screen, "\u001b]11;?\a");

        Assert.Equal("\u001b]11;rgb:0011/0022/0033\a", reply);
    }

    [Fact]
    public void OscTitleIsSwallowedWithoutReply()
    {
        var screen = NewScreen();

        Assert.Equal("", CollectReplies(screen, "\u001b]0;some title\a"));
    }

    [Fact]
    public void DecrqssCursorShapeGetsValidReply()
    {
        var screen = NewScreen();

        // ␛P$q q␛\ 问 DECSCUSR:应答要带 1$r 前缀表示「请求有效」。
        Assert.Equal("\u001bP1$r0 q\u001b\\", CollectReplies(screen, "\u001bP$q q\u001b\\"));
        Assert.Equal("\u001bP0$r\u001b\\", CollectReplies(screen, "\u001bP$q z\u001b\\"));
    }

    [Fact]
    public void DecscusrSetsCursorShape()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[5 q"); // vim 插入模式:竖条
        Assert.Equal(5, screen.CursorShape);

        Feed(screen, "\u001b[2 q");
        Assert.Equal(2, screen.CursorShape);
    }

    [Fact]
    public void MouseReportingModesToggle()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[?1002h\u001b[?1006h");
        Assert.True(screen.MouseDrag);
        Assert.True(screen.MouseSgr);
        Assert.False(screen.MouseAnyMove);

        Feed(screen, "\u001b[?1002l\u001b[?1006l");
        Assert.False(screen.MouseDrag);
        Assert.False(screen.MouseSgr);
    }

    // ---- SGR:颜色不能因为一条认不出的参数就整条丢掉 ----

    /// <summary>取第 0 行第 0 格的前景色。</summary>
    private static uint Fg(VtScreen screen) => screen.RowAt(0)[0].Fg;

    [Fact]
    public void UnknownSgrParameterLeavesCurrentAttributesAlone()
    {
        var screen = NewScreen();
        // 先上红色,再来一条我们不认识的参数(53 上划线),最后写字。
        Feed(screen, "\u001b[31m\u001b[53mX");

        Assert.True(VtScreen.IsAnsiColor(Fg(screen)));
        Assert.Equal(1, VtScreen.AnsiIndex(Fg(screen)));
    }

    [Fact]
    public void NonNumericSgrParameterIsIgnoredInsteadOfResetting()
    {
        var screen = NewScreen();
        // 垃圾参数(有些设备/中间件会拼出这种)不能让前面的颜色归零。
        // 「3>」不是数字,按 ECMA-48 属于未知参数,只跳过。
        Feed(screen, "\u001b[32m\u001b[3>mY");

        Assert.Equal(2, VtScreen.AnsiIndex(Fg(screen)));
    }

    [Fact]
    public void ColonSubParameter256ColorIsUnderstood()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[38:5:196mX");

        Assert.False(VtScreen.IsAnsiColor(Fg(screen)));
        Assert.Equal(0xFF0000u, Fg(screen));
    }

    [Fact]
    public void ColonSubParameterTrueColorWithColorSpaceIsUnderstood()
    {
        var screen = NewScreen();
        // kitty/wezterm 发的写法:38:2::r:g:b,冒号之间空一格是色彩空间占位。
        Feed(screen, "\u001b[38:2::18:52:86mX");

        Assert.Equal(0x123456u, Fg(screen));
    }

    [Fact]
    public void ColonUnderlineStyleStillTurnsUnderlineOn()
    {
        var screen = NewScreen();
        Feed(screen, "\u001b[4:3mX");

        Assert.True(screen.RowAt(0)[0].Flags.HasFlag(CellFlags.Underline));
    }

    // ---- OSC 7(当前目录):文件面板靠它跟随 shell ----

    /// <summary>收一次 OSC 7 报出来的目录。</summary>
    private static string CollectDirectory(VtScreen screen, string input)
    {
        var last = "";
        void Handler(string path) => last = path;

        screen.WorkingDirectory += Handler;
        Feed(screen, input);
        screen.WorkingDirectory -= Handler;
        return last;
    }

    [Fact]
    public void Osc7ReportsWorkingDirectory()
    {
        var screen = NewScreen();

        Assert.Equal("/home/dev", CollectDirectory(screen, "\u001b]7;file://host/home/dev\a"));
    }

    [Fact]
    public void Osc7AcceptsEmptyHostAndStringTerminator()
    {
        var screen = NewScreen();

        // 空主机名(本机)和 ST 结尾都是规范里合法的写法,两种都得认。
        Assert.Equal("/etc", CollectDirectory(screen, "\u001b]7;file:///etc\u001b\\"));
    }

    [Fact]
    public void Osc7DecodesPercentEscapes()
    {
        var screen = NewScreen();

        // shell 报的是 URI:中文、空格都会转义,还原出来才是真目录名。
        Assert.Equal("/tmp/a b/项目", CollectDirectory(screen, "\u001b]7;file://h/tmp/a%20b/%E9%A1%B9%E7%9B%AE\a"));
    }

    [Fact]
    public void Osc7NormalizesTrailingSlash()
    {
        var screen = NewScreen();

        // 尾斜杠要去掉:面板拿它和当前路径比字符串,不然同一个目录会被当成新目录反复刷新。
        Assert.Equal("/var/log", CollectDirectory(screen, "\u001b]7;file://h/var/log/\a"));
        Assert.Equal("/", CollectDirectory(screen, "\u001b]7;file://h/\a"));
    }

    [Fact]
    public void Osc7IgnoresNonFileSchemes()
    {
        var screen = NewScreen();

        // 别的 scheme 不是文件路径,拿来列目录只会失败 —— 当作没收到。
        Assert.Equal("", CollectDirectory(screen, "\u001b]7;http://host/etc\a"));
    }

    [Fact]
    public void Osc7KeepsLongPathsIntact()
    {
        var screen = NewScreen();

        // 以前 OSC 缓冲封在 256 字符:长路径会被截断,截断后的路径必然列不出来。
        var deep = "/" + string.Join("/", Enumerable.Repeat("segment", 60));

        Assert.Equal(deep, CollectDirectory(screen, $"\u001b]7;file://h{deep}\a"));
    }

    [Fact]
    public void Osc7DoesNotDisturbTheScreen()
    {
        var screen = NewScreen();
        screen.WorkingDirectory += _ => { };
        Feed(screen, "\u001b]7;file://h/tmp\aok");

        // 目录是给外面看的信息,屏幕上不该留下任何痕迹。
        Assert.Equal("ok", screen.RowText(0));
    }

    // ---- 字符集:借 ASCII 画线 ----

    [Fact]
    public void DecGraphicsCharsetDrawsBoxDrawingLines()
    {
        var screen = NewScreen();

        // 这是 ncurses 在 TERM=xterm-256color 下画边框的方式:
        // ␛(0 切到 DEC 特殊图形集,lqqk 就是 ┌──┐;␛(B 切回普通 ASCII,后面的 lq 还是字母。
        Feed(screen, "\u001b(0lqqk\u001b(Blq");

        Assert.Equal("┌──┐lq", screen.RowText(0));
    }

    [Fact]
    public void DecGraphicsCharsetOnG1FollowsShiftInAndOut()
    {
        var screen = NewScreen();

        // ␛) 0 装的是 G1;SO(\x0e) 才切过去,SI(\x0f) 切回 G0。
        Feed(screen, "\u001b)0\u000eq\u000fq");

        Assert.Equal("─q", screen.RowText(0));
    }

    // ---- 滚动区(DECSTBM)----

    [Fact]
    public void ScrollRegionLeavesRowsOutsideItAlone()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "L0\r\nL1\r\nL2\r\nL3");

        // 只让第 1-2 行成滚动区,再在区底换行:只有区内上滚,状态栏(L2/L3)不动。
        Feed(screen, "\u001b[1;2r\u001b[2;1H\n");

        Assert.Equal("L1", screen.RowText(0));
        Assert.Equal("", screen.RowText(1));
        Assert.Equal("L2", screen.RowText(2));
        Assert.Equal("L3", screen.RowText(3));

        // 局部滚动区里滚的是 TUI 的半屏,不该往回滚历史里塞。
        Assert.Equal(0, screen.HistoryCount);
    }

    [Fact]
    public void InvertedScrollRegionIsClampedInsteadOfCrashing()
    {
        var screen = NewScreen(10, 4);

        // ␛[4;2r:下边界比上边界小。按「下边界至少比上边界大一行」收敛,不能直接除零/越界。
        Feed(screen, "\u001b[4;2rab");

        Assert.Equal(2, screen.CursorY);
        Assert.Equal("ab", screen.RowText(2));
    }

    [Fact]
    public void ResetScrollRegionRestoresWholeScreen()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "L0\r\nL1\r\nL2\r\nL3");

        Feed(screen, "\u001b[1;2r\u001b[r\u001b[4;1H\n");

        // 边界恢复整屏后,在最后一行换行就要把首行挤进历史 —— 跟没设过边界时一样。
        Assert.True(screen.HistoryCount > 0);
        Assert.Equal("L0", screen.RowText(0));
    }

    // ---- 自动换行开关(?7)----

    [Fact]
    public void AutowrapOffKeepsCursorOnLastColumn()
    {
        var screen = NewScreen(5, 2);
        Feed(screen, "\u001b[?7l");
        Feed(screen, "abcdef");

        // 关掉自动换行:写到最后一列后停在原格覆盖,不能凭空多出一行。
        Assert.Equal("abcdf", screen.RowText(0));
        Assert.Equal(0, screen.CursorY);
        Assert.Equal(4, screen.CursorX);
    }

    [Fact]
    public void AutowrapOnByDefaultWrapsToNextRow()
    {
        var screen = NewScreen(5, 2);
        Feed(screen, "abcdef");

        Assert.Equal("abcde", screen.RowText(0));
        Assert.Equal("f", screen.RowText(1));
    }

    // ---- 其余几条常见的 CSI ----

    [Fact]
    public void CsiSaveAndRestoreCursorRoundTrips()
    {
        var screen = NewScreen(20, 6);

        // ␛[s / ␛[u 跟 ␛7 / ␛8 是同一个存位,两套写法都得认。
        Feed(screen, "\u001b[2;3H\u001b[s\u001b[5;1H\u001b[u");

        Assert.Equal(1, screen.CursorY);
        Assert.Equal(2, screen.CursorX);
    }

    [Fact]
    public void RepeatLastCharacterFillsForward()
    {
        var screen = NewScreen(20, 4);
        Feed(screen, "x\u001b[3b");

        Assert.Equal("xxxx", screen.RowText(0));
    }
}
