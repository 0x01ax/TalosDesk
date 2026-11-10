using System.Text;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端查找。重点是列号:高亮是按屏幕格画的,查到的位置一旦按字符串下标算,
/// 行里出现过中文之后每一处都会偏。
/// </summary>
public class TerminalSearchTests
{
    private static VtScreen Screen(string text, int cols = 40, int rows = 6)
    {
        var screen = new VtScreen(cols, rows);
        screen.Feed(Encoding.UTF8.GetBytes(text));
        return screen;
    }

    [Fact]
    public void FindsPlainTextAndReportsColumns()
    {
        var hits = TerminalSearch.Find(Screen("hello world"), "world");

        var hit = Assert.Single(hits);
        Assert.Equal(0, hit.Row);
        Assert.Equal(6, hit.StartCol);
        Assert.Equal(10, hit.EndCol);
        Assert.Equal(5, hit.Width);
    }

    [Fact]
    public void MatchingIsCaseInsensitive()
    {
        var hits = TerminalSearch.Find(Screen("Error: NOTFOUND"), "notfound");

        var hit = Assert.Single(hits);
        Assert.Equal(7, hit.StartCol);
    }

    [Fact]
    public void EveryOccurrenceOnTheLineIsListed()
    {
        var hits = TerminalSearch.Find(Screen("foo foo foo"), "foo");

        Assert.Equal(3, hits.Count);
        Assert.Equal([0, 4, 8], hits.Select(h => h.StartCol));
    }

    [Fact]
    public void OverlappingMatchesAreNotCountedTwice()
    {
        // "aaaa" 里查 "aa":算两处就能一路翻完,算三处会原地打转
        var hits = TerminalSearch.Find(Screen("aaaa"), "aa");

        Assert.Equal(2, hits.Count);
    }

    [Fact]
    public void WideCharactersOccupyTwoColumns()
    {
        // 中(0,1) 文(2,3) 字(4,5) 符(6,7) 空格(8) a(9) b(10) c(11)
        var screen = Screen("中文字符 abc");

        var abc = Assert.Single(TerminalSearch.Find(screen, "abc"));
        Assert.Equal(9, abc.StartCol);

        // 命中的末尾是宽字符,后半格要一起高亮,否则只剩半个字亮着
        var wide = Assert.Single(TerminalSearch.Find(screen, "中文"));
        Assert.Equal(0, wide.StartCol);
        Assert.Equal(3, wide.EndCol);
    }

    [Fact]
    public void ColumnsStayAlignedAfterAWideCharacter()
    {
        // 这一条是宽字符映射的意义所在:中(0,1) 文(2,3) 空格(4) x(5)。
        // 按字符串下标算 x 会在第 3 位,按屏幕格算才是第 5 列。
        var hits = TerminalSearch.Find(Screen("中文 x"), "x");

        var hit = Assert.Single(hits);
        Assert.Equal(5, hit.StartCol);
        Assert.Equal(5, hit.EndCol);
    }

    [Fact]
    public void HistoryRowsAreSearchedToo()
    {
        // 3 行屏写 4 行:第一行被挤进历史,但它仍然要能被搜到
        var screen = Screen("first\r\nsecond\r\nthird\r\nfourth\r\n", cols: 20, rows: 3);

        var hits = TerminalSearch.Find(screen, "first");

        var hit = Assert.Single(hits);
        Assert.Equal(0, hit.Row);
    }

    [Fact]
    public void RowsBelowTheViewportAreFound()
    {
        var screen = Screen("first\r\nsecond\r\nthird\r\nfourth\r\n", cols: 20, rows: 3);

        var hit = Assert.Single(TerminalSearch.Find(screen, "fourth"));

        // 历史多出 1 行,第四行走在屏幕第 3 格 —— 绝对行号是 3
        Assert.Equal(3, hit.Row);
        Assert.Equal(0, hit.StartCol);
    }

    [Fact]
    public void QueryDoesNotSpanTwoLines()
    {
        Assert.Empty(TerminalSearch.Find(Screen("abc\r\ndef"), "abcdef"));
    }

    [Fact]
    public void TrailingBlanksDoNotCount()
    {
        // 行尾空白不参与匹配:否则查一个空格会在每个空行上命中一大片
        var hits = TerminalSearch.Find(Screen("a b"), " ");

        var hit = Assert.Single(hits);
        Assert.Equal(1, hit.StartCol);
    }

    [Fact]
    public void EmptyQueryFindsNothing()
    {
        var screen = Screen("anything");

        Assert.Empty(TerminalSearch.Find(screen, ""));
        Assert.Empty(TerminalSearch.Find(screen, null!));
    }

    [Fact]
    public void LongerQueryThanAnyLineFindsNothing()
    {
        Assert.Empty(TerminalSearch.Find(Screen("short"), "a much longer phrase"));
    }
}
