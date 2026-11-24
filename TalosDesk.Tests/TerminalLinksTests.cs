using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// Ctrl+点击开链接的识别内核:给一行文本和鼠标列,判定压着的是不是链接。
/// 这里钉住边界形态 —— 行尾标点、括号包裹、大小写 scheme、裸域名不算。
/// </summary>
public class TerminalLinksTests
{
    [Theory]
    [InlineData("visit https://example.com/page now", 10, "https://example.com/page", 6, 29)]
    [InlineData("http://a.b", 3, "http://a.b", 0, 9)]
    [InlineData("HTTPS://EXAMPLE.COM", 2, "HTTPS://EXAMPLE.COM", 0, 18)]
    public void DetectsUrlUnderCursor(string text, int col, string url, int start, int end)
    {
        Assert.True(TerminalLinks.TryGetUrlAt(text, col, out var got, out var s, out var e));
        Assert.Equal(url, got);
        Assert.Equal(start, s);
        Assert.Equal(end, e);
    }

    [Theory]
    [InlineData("see http://x/y.", 14)]   // 句号不算链接
    [InlineData("see http://x/y,", 14)]   // 逗号不算
    [InlineData("(http://x/y)", 11)]      // 右括号不算
    public void TrailingPunctuationIsNotPartOfUrl(string text, int colOnPunct)
    {
        // 鼠标压在标点上:不算压着链接。
        Assert.False(TerminalLinks.TryGetUrlAt(text, colOnPunct, out _, out _, out _));
        // 压在链接本体上:识别出来且不带标点。
        Assert.True(TerminalLinks.TryGetUrlAt(text, 8, out var url, out _, out _));
        Assert.Equal("http://x/y", url);
    }

    [Fact]
    public void UrlWrappedInParenthesesIsDetected()
    {
        const string text = "(http://example.com)";
        Assert.True(TerminalLinks.TryGetUrlAt(text, 5, out var url, out var start, out var end));
        Assert.Equal("http://example.com", url);
        Assert.Equal(1, start);
        Assert.Equal(18, end);
    }

    [Theory]
    [InlineData("www.example.com", 3)]        // 裸域名不算:文件名/版本号歧义太大
    [InlineData("xhttp://example.com", 5)]    // scheme 不在词开头不算
    [InlineData("plain text here", 6)]
    [InlineData("", 0)]
    [InlineData("http://", 3)]                // 只有 scheme 没有主机
    public void RejectsNonLinks(string text, int col)
    {
        Assert.False(TerminalLinks.TryGetUrlAt(text, col, out _, out _, out _));
    }

    [Fact]
    public void CursorOnWhitespaceNextToUrlIsNotOnLink()
    {
        const string text = "go https://example.com end";
        Assert.False(TerminalLinks.TryGetUrlAt(text, 2, out _, out _, out _));
        Assert.False(TerminalLinks.TryGetUrlAt(text, 22, out _, out _, out _));
        Assert.True(TerminalLinks.TryGetUrlAt(text, 21, out _, out _, out _));
    }

    [Fact]
    public void QueryAndFragmentStayInUrl()
    {
        const string text = "https://host/path?q=1&r=2#frag done";
        Assert.True(TerminalLinks.TryGetUrlAt(text, 20, out var url, out _, out _));
        Assert.Equal("https://host/path?q=1&r=2#frag", url);
    }
}