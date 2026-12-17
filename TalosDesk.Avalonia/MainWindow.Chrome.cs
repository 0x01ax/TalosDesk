using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using TalosDesk.PlatformSupport;
using TalosDesk.Views;

namespace TalosDesk;

/// <summary>
/// 窗口这层壳的收尾:关窗确认、状态栏图标、菜单栏/工具栏显隐。
/// 与 WPF 壳同一条接线:× 先问一句,收进托盘再点图标叫回来。
/// </summary>
public partial class MainWindow
{
    /// <summary>状态栏图标。平时不显示,收起到托盘之后才挂出来。</summary>
    private TrayIndicator? _tray;

    /// <summary>已经明确表态要退出(菜单退出、系统关机),关窗流程不再问。</summary>
    private bool _exiting;

    /// <summary>关闭确认框正开着:连点几下 × 也只问一次。</summary>
    private bool _askingClose;

    private bool _menuBarVisible = true;
    private bool _toolBarVisible = true;

    private void InitChrome()
    {
        _menuBarVisible = AppPreferences.Instance.ShowMenuBar;
        _toolBarVisible = AppPreferences.Instance.ShowToolBar;
        ApplyChromeVisibility();

        // 菜单栏收起之后,顶栏那个菜单键是一键叫回来的唯一出口。
        MenuFallbackButton.Click += (_, _) => SetMenuBarVisible(true);

        try
        {
            _tray = new TrayIndicator(RestoreFromTray);
        }
        catch (Exception ex)
        {
            // 没有托盘就少一条「收起到状态栏」的路,别的照旧能用。
            AppLog.Write($"托盘图标创建失败: {ex}");
        }

        Closing += OnClosing;
        Closed += (_, _) => _tray?.Dispose();

        // 关机、注销是系统来收摊,不是用户在想关窗 —— 别拿对话框卡住它。
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.ShutdownRequested += (_, _) => _exiting = true;
    }

    // ---- 菜单栏 / 工具栏显隐 ----

    private void ApplyChromeVisibility()
    {
        MenuBarHost.IsVisible = _menuBarVisible;
        MenuFallbackButton.IsVisible = !_menuBarVisible;
        ToolBarBorder.IsVisible = _toolBarVisible;
    }

    /// <summary>显示/隐藏菜单栏。只动菜单项本身,顶栏的窗口按钮与品牌位始终在。</summary>
    private void ToggleMenuBar() => SetMenuBarVisible(!_menuBarVisible);

    private void SetMenuBarVisible(bool visible)
    {
        _menuBarVisible = visible;
        AppPreferences.Instance.ShowMenuBar = visible;
        AppPreferences.Instance.Save();

        ApplyChromeVisibility();

        // 菜单里的勾选状态跟着变(它自己就在这条菜单里)。
        BuildMenuBar();
    }

    private void ToggleToolBar()
    {
        _toolBarVisible = !_toolBarVisible;
        AppPreferences.Instance.ShowToolBar = _toolBarVisible;
        AppPreferences.Instance.Save();

        ApplyChromeVisibility();
        BuildMenuBar();
    }

    // ---- 关窗与托盘 ----

    /// <summary>
    /// 关窗前的分岔口:退出,还是收进状态栏图标?
    ///
    /// 【为什么拦在 Closing 里】点 ×、Alt+F4、任务栏右键「关闭窗口」最后都走到这里,
    /// 三种关法得到同一个问题;写在按钮上,另外两种就会一声不响地把会话全关了。
    ///
    /// 【为什么先取消这次关闭,再弹框】关窗流程里直接开模态框等于嵌两层消息循环,
    /// 分离窗口、SFTP 探活、隧道回调都可能在这期间钻进来。先把这次关闭撤掉,
    /// 等消息走完再问,顺序清楚。
    /// </summary>
    private void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_exiting)
            return;

        e.Cancel = true;
        Dispatcher.UIThread.Post(AskCloseChoice);
    }

    /// <summary>弹一次「退出 / 收起到状态栏图标」,然后照选择去做。</summary>
    private async void AskCloseChoice()
    {
        if (_askingClose || _exiting)
            return;

        _askingClose = true;
        try
        {
            switch (await CloseDialog.AskAsync(this))
            {
                case CloseIntent.Exit:
                    Quit();
                    break;

                case CloseIntent.Tray:
                    HideToTray();
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"关闭确认失败: {ex}");
        }
        finally
        {
            _askingClose = false;
        }
    }

    /// <summary>
    /// 把主窗口收进状态栏图标。
    ///
    /// 【不是退出】隐藏的是窗口,不是进程:SSH 会话、隧道、终端缓冲全都还在跑。
    /// 唯一的入口是点 × 之后那个确认框 —— 收起是这个问题的答案,不再在菜单里摆第二遍。
    /// </summary>
    private void HideToTray()
    {
        _tray?.Show();
        Hide();
    }

    /// <summary>从状态栏图标把主窗口叫回来:摘掉图标、显示、带到前面。</summary>
    private void RestoreFromTray()
    {
        _tray?.Hide();

        Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        Activate();
    }
}
