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
}
