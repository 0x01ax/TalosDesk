using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端右键菜单与全选。SSH/Telnet/cmd/串口共用这一个控件,
/// 右键以前只在远端接管鼠标时有反应,本地是死的 —— 这里钉住菜单条目与禁用态。
/// </summary>
public class TerminalContextMenuTests
{
    private static void Pump() => Dispatcher.UIThread.RunJobs(null);

    private static StackPanel MenuStack(Popup popup) =>
        (StackPanel)((Border)((Border)popup.Child!).Child!).Child!;

    private static string[] HeadersOf(Popup popup) =>
        MenuStack(popup).Children.OfType<Button>()
            .Select(b => ((TextBlock)b.Content!).Text ?? "")
            .ToArray();

    private static Button CopyButton(Popup popup) =>
        MenuStack(popup).Children.OfType<Button>()
            .First(b => ((TextBlock)b.Content!).Text == "复制");

    private static Popup? OpenMenu(TerminalView terminal)
    {
        typeof(TerminalView)
            .GetMethod("ShowContextMenu", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(terminal, null);

        Popup? popup = null;
        for (var i = 0; i < 100 && popup is null; i++)
        {
            Pump();
            popup = (Popup?)typeof(TerminalView)
                .GetField("_contextPopup", BindingFlags.NonPublic | BindingFlags.Instance)!
                .GetValue(terminal);
            if (popup is null)
                Thread.Sleep(10);
        }

        return popup;
    }

    private static (Window Window, TerminalView Terminal) Host()
    {
        var terminal = new TerminalView();
        var grid = new Grid();
        grid.Children.Add(terminal);
        var window = new Window { Width = 400, Height = 300, Content = grid };
        window.Show();
        Pump();
        return (window, terminal);
    }

    [Fact]
    public void RightClickMenuListsCoreActions() => AvaloniaUi.Run(() =>
    {
        var (window, terminal) = Host();
        try
        {
            var popup = OpenMenu(terminal);
            Assert.NotNull(popup);

            var headers = HeadersOf(popup!);
            Assert.Contains("复制", headers);
            Assert.Contains("粘贴", headers);
            Assert.Contains("全选", headers);
            Assert.Contains("查找", headers);
            Assert.Contains("清屏", headers);

            // 没选区时复制置灰,不让用户点一个什么都不做的条目。
            Assert.False(CopyButton(popup!).IsEnabled);
        }
        finally
        {
            window.Close();
            Pump();
        }
    });

    [Fact]
    public void SelectAllCoversHistoryAndEnablesCopy() => AvaloniaUi.Run(() =>
    {
        var (window, terminal) = Host();
        try
        {
            var feed = new StringBuilder();
            for (var i = 0; i < 60; i++)
                feed.Append($"line-{i}\r\n");
            terminal.Feed(Encoding.UTF8.GetBytes(feed.ToString()));

            terminal.SelectAll();
            var text = terminal.GetSelectedText();
            // 回滚里的第一行和当前屏的最后一行都要在选区里。
            Assert.Contains("line-0", text);
            Assert.Contains("line-59", text);

            var popup = OpenMenu(terminal);
            Assert.NotNull(popup);
            Assert.True(CopyButton(popup!).IsEnabled);
        }
        finally
        {
            window.Close();
            Pump();
        }
    });

    [Fact]
    public void SelectAllOnFreshScreenDoesNotThrow() => AvaloniaUi.Run(() =>
    {
        var (window, terminal) = Host();
        try
        {
            terminal.SelectAll();
            _ = terminal.GetSelectedText();
            Assert.NotNull(OpenMenu(terminal));
        }
        finally
        {
            window.Close();
            Pump();
        }
    });
}
