using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>工具结果入历史前的统一限长:短的不动,长的留头留尾标注省略。</summary>
public class ToolResultCapTests
{
    [Fact]
    public void ShortResultPassesThrough()
    {
        Assert.Equal("ok", ToolResultCap.Apply("ok"));
        Assert.Equal("", ToolResultCap.Apply(null));
        Assert.Equal("", ToolResultCap.Apply(""));

        var exact = new string('x', ToolResultCap.MaxChars);
        Assert.Equal(exact, ToolResultCap.Apply(exact));
    }

    [Fact]
    public void LongResultKeepsHeadAndTailWithMarker()
    {
        var head = new string('H', ToolResultCap.HeadChars + 1000);
        var middle = new string('M', 20000);
        var tail = new string('T', ToolResultCap.TailChars + 500);
        var result = ToolResultCap.Apply(head + middle + tail);

        Assert.True(result.Length < ToolResultCap.MaxChars + 200);
        Assert.StartsWith(head[..ToolResultCap.HeadChars], result);
        Assert.EndsWith(tail[^ToolResultCap.TailChars..], result);
        Assert.Contains("中间省略", result);
        // 省略量与总长都要报给模型,它才知道还有多少没看到。
        Assert.Contains((head.Length + middle.Length + tail.Length).ToString(), result);
        Assert.DoesNotContain("MMMMMMMMMM", result);
    }
}