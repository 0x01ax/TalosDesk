using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// 状态栏图标(托盘)。主窗口收起来之后,桌面上只剩它和分离出去的会话窗口。
///
/// 【为什么用 Avalonia 自带的 TrayIcon】壳已经是 Avalonia 了,
/// 图标挂载、DPR 缩放、explorer 重启后的重新登记都由平台层管,
/// 不必再自己写一遍 Shell_NotifyIcon 的窗口过程。
///
/// 【平时不显示】只有「收起到状态栏图标」之后才挂出来,
/// 主窗口回到桌面就摘掉 —— 一个进程同时占着任务栏和托盘只会让人困惑。
///
/// 【交互只有一条:点图标把主窗口叫回来】不挂右键菜单 ——
/// 隐藏期间唯一需要的动作就是「回来」,退出回主窗口里做。
/// </summary>
internal sealed class TrayIndicator : IDisposable
{
    private const string IconUri = "avares://TalosDesk.Avalonia/Assets/TalosDesk.ico";

    /// <summary>托盘提示文字。与 WPF 壳同一个名字。</summary>
    private const string Tip = "Talos Desk";

    private readonly TrayIcon _icon;

    /// <param name="open">用户点了图标:把窗口叫回来。</param>
    public TrayIndicator(Action open)
    {
        _icon = new TrayIcon
        {
            ToolTipText = Tip,
            IsVisible = false,
        };

        try
        {
            using var stream = AssetLoader.Open(new Uri(IconUri));
            _icon.Icon = new WindowIcon(stream);
        }
        catch (Exception ex)
        {
            // 图标取不到也得挂得上:托盘上没有图,总比窗口叫不回来强。
            AppLog.Write($"托盘图标载入失败: {ex.Message}");
        }

        _icon.Clicked += (_, _) => open();

        // 图标要挂在应用上才会被平台注册;之后只靠 IsVisible 出入场。
        // Linux 上没有 StatusNotifier 宿主(裸窗口管理器/精简桌面)时这里会抛,
        // 托盘挂不上不应该拦着主窗口启动,只记日志。
        if (Application.Current is { } app)
        {
            try
            {
                TrayIcon.SetIcons(app, new TrayIcons { _icon });
            }
            catch (Exception ex)
            {
                AppLog.Write($"托盘图标注册失败: {ex.Message}");
            }
        }
    }

    /// <summary>挂上图标(收起到托盘时调)。</summary>
    public void Show()
    {
        try
        {
            _icon.IsVisible = true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"托盘图标显示失败: {ex.Message}");
        }
    }

    /// <summary>摘掉图标(主窗口回到桌面之后调)。</summary>
    public void Hide()
    {
        try
        {
            _icon.IsVisible = false;
        }
        catch (Exception ex)
        {
            AppLog.Write($"托盘图标隐藏失败: {ex.Message}");
        }
    }

    public void Dispose()
    {
        try
        {
            _icon.IsVisible = false;
            _icon.Dispose();
        }
        catch (Exception ex)
        {
            AppLog.Write($"托盘图标释放失败: {ex.Message}");
        }
    }
}
