using System.Text;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端的中文输入出口。
///
/// IME 的组字本身要窗口过程和真输入法才走得到(ImeComposition),这里钉的是
/// 「选完字之后」那一段:整串一次性下发、按 UTF-8 上线路,和粘贴同一条路。
/// 自绘控件以前只收得到键盘直出的 ASCII,中文一个字节都发不出去。
/// </summary>
public class TerminalImeTests
{
    [Fact]
    public void ImeCommitSendsWholeStringAtOnce()
    {
        Sta.Run(() =>
        {
            var terminal = new TerminalControl();
            var sent = new List<string>();
            terminal.Input += seq => sent.Add(seq);

            terminal.OnImeCommit("你好");

            // 两字一串下发:拆开发会让远端把半个词当一次输入处理。
            Assert.Equal(new[] { "你好" }, sent);
        });
    }

    [Fact]
    public void ImeCommitSurvivesUtf8RoundTrip()
    {
        Sta.Run(() =>
        {
            var terminal = new TerminalControl();
            var sent = new StringBuilder();
            terminal.Input += seq => sent.Append(seq);

            // 线路那侧就是 Encoding.UTF8.GetBytes,这里按同样的口径验一遍不会被截断。
            var wire = new List<byte>();
            terminal.Input += seq => wire.AddRange(Encoding.UTF8.GetBytes(seq));

            terminal.OnImeCommit("端口转发失败");

            Assert.Equal("端口转发失败", sent.ToString());
            Assert.Equal(Encoding.UTF8.GetBytes("端口转发失败"), wire.ToArray());
        });
    }

    [Fact]
    public void CaretPointUsableBeforeLayout()
    {
        Sta.Run(() =>
        {
            // 还没上屏(没有 PresentationSource)时输入法也可能来问坐标:不许抛。
            var terminal = new TerminalControl();
            var (x, y) = terminal.CaretPointInWindow();
            Assert.True(x >= 0);
            Assert.True(y >= 0);
        });
    }
}
