using System.Linq;
using System.Text;
using System.Windows.Controls;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端右键菜单与全选。SSH/Telnet/cmd/串口共用这一个控件,
/// 右键以前只在远端接管鼠标时有反应,本地是死的 —— 这里钉住菜单条目与禁用态。
/// 碰 WPF 元素,走 STA。
/// </summary>
public class TerminalContextMenuTests
{
    private static string[] HeadersOf(ContextMenu menu) =>
        menu.Items.OfType<MenuItem>().Select(i => (string)i.Header).ToArray();

    [Fact]
    public void RightClickMenuListsCoreActions()
    {
        Sta.Run(() =>
        {
            var terminal = new TerminalControl();
            var menu = terminal.BuildContextMenu();

            var headers = HeadersOf(menu);
            Assert.Contains("复制", headers);
            Assert.Contains("粘贴", headers);
            Assert.Contains("全选", headers);
            Assert.Contains("查找", headers);
            Assert.Contains("清屏", headers);

            // 没选区时复制置灰,不让用户点一个什么都不做的条目。
            var copy = menu.Items.OfType<MenuItem>().First(i => (string)i.Header == "复制");
            Assert.False(copy.IsEnabled);
        });
    }

    [Fact]
    public void SelectAllCoversHistoryAndEnablesCopy()
    {
        Sta.Run(() =>
        {
            var terminal = new TerminalControl();
            var feed = new StringBuilder();
            for (var i = 0; i < 60; i++)
                feed.Append($"line-{i}\r\n");
            terminal.Feed(Encoding.UTF8.GetBytes(feed.ToString()));

            terminal.SelectAll();
            var text = terminal.GetSelectedText();
            // 回滚里的第一行和当前屏的最后一行都要在选区里。
            Assert.Contains("line-0", text);
            Assert.Contains("line-59", text);

            var menu = terminal.BuildContextMenu();
            var copy = menu.Items.OfType<MenuItem>().First(i => (string)i.Header == "复制");
            Assert.True(copy.IsEnabled);
        });
    }

    [Fact]
    public void SelectAllOnFreshScreenDoesNotThrow()
    {
        Sta.Run(() =>
        {
            var terminal = new TerminalControl();
            terminal.SelectAll();
            _ = terminal.GetSelectedText();
            _ = terminal.BuildContextMenu();
        });
    }
}