using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace TalosDesk.Sys;

/// <summary>
/// 状态栏图标(托盘)。主窗口收起来之后,桌面上只剩它和分离出去的会话窗口。
///
/// 【为什么自己调 Shell_NotifyIcon】
/// 这是纯 WPF 工程,为一个图标把整个 WinForms 引进来不值得;
/// 托盘协议只有三件事:挂图标、摘图标、收鼠标消息。
///
/// 【消息挂在主窗口的窗口过程上】
/// 主窗口只是 Hide() 了,窗口句柄还在 —— 不用另建一个隐藏的消息窗口。
///
/// 【explorer.exe 重启】
/// 资源管理器重启会广播 TaskbarCreated,所有托盘图标一起消失,
/// 收到就重新登记;不然用户会碰上「窗口收起来了、图标也没了」。
///
/// 【交互只有一条:点图标把主窗口叫回来】
/// 不挂右键菜单 —— 隐藏期间唯一需要的动作就是「回来」,
/// 退出这类动作回主窗口里做(文件 → 退出),不另开一份入口。
/// </summary>
internal sealed class TrayIcon : IDisposable
{
    /// <summary>托盘回调消息。WM_APP 之后自取一个,避开窗口自己的消息。</summary>
    private const int CallbackMessage = 0x8000 + 0x31;

    private const int WmLButtonUp = 0x0202;
    private const int WmLButtonDoubleClk = 0x0203;
    /// <summary>NIN_SELECT / NIN_KEYSELECT:键盘选中托盘图标时发的是这两个。</summary>
    private const int NinSelect = 0x0400;
    private const int NinKeySelect = 0x0401;

    private const uint IconId = 1;

    private const string Tip = "Talos Desk";

    private readonly Action _open;
    private readonly nint _hwnd;
    private readonly HwndSource? _source;
    private readonly uint _taskbarCreated;
    private readonly HICON _icon;

    private bool _added;
    private bool _disposed;

    /// <param name="window">宿主窗口。必须在窗口句柄建好之后构造(OnSourceInitialized)。</param>
    /// <param name="open">用户点了图标:把窗口叫回来。</param>
    public TrayIcon(Window window, Action open)
    {
        _open = open;

        _hwnd = new WindowInteropHelper(window).Handle;
        _source = _hwnd != 0 ? HwndSource.FromHwnd(_hwnd) : null;
        _source?.AddHook(OnMessage);

        _taskbarCreated = RegisterTaskbarCreated();
        _icon = LoadAppIcon();
    }

    /// <summary>挂上图标(收起到托盘时调)。</summary>
    public void Show()
    {
        if (_added || _disposed || _hwnd == 0)
            return;

        if (!PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, CreateData()))
        {
            AppLog.Write($"托盘图标登记失败 err={Marshal.GetLastWin32Error()}");
            return;
        }

        _added = true;
    }

    /// <summary>摘掉图标(主窗口回到桌面之后调)。</summary>
    public void Hide()
    {
        if (!_added)
            return;

        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, CreateData());
        _added = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Hide();
        _source?.RemoveHook(OnMessage);

        if (!_icon.IsNull)
            PInvoke.DestroyIcon(_icon);
    }

    /// <summary>
    /// 托盘回调。lParam 的低位是鼠标消息 —— 左键单击(双击的第一下也会先报单击)、
    /// 键盘选中都算「把窗口叫回来」。
    /// </summary>
    private nint OnMessage(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (_taskbarCreated != 0 && (uint)msg == _taskbarCreated)
        {
            // explorer 重启后图标全丢:重新登记一次,不然窗口再也叫不回来。
            if (_added)
            {
                _added = false;
                Show();
            }
            return 0;
        }

        if (msg != CallbackMessage)
            return 0;

        switch ((int)(lParam.ToInt64() & 0xFFFF))
        {
            case WmLButtonUp:
            case WmLButtonDoubleClk:
            case NinSelect:
            case NinKeySelect:
                handled = true;
                _open();
                break;
        }

        return 0;
    }

    private unsafe NOTIFYICONDATAW CreateData()
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = new HWND(_hwnd),
            uID = IconId,
            uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_TIP,
            uCallbackMessage = CallbackMessage,
        };

        if (!_icon.IsNull)
        {
            data.hIcon = _icon;
            data.uFlags |= NOTIFY_ICON_DATA_FLAGS.NIF_ICON;
        }

        // szTip 是定长缓冲:多一位留给结尾的 0。
        for (var i = 0; i < Tip.Length && i < 127; i++)
            data.szTip[i] = Tip[i];

        return data;
    }

    /// <summary>
    /// 取 exe 自己那枚图标(ApplicationIcon 在打包时嵌进去了)。
    /// 用大图标:托盘按系统 DPI 缩,32px 缩到 16/20/24px 都比 16px 放大清楚。
    /// </summary>
    private static HICON LoadAppIcon()
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return default;

        var icons = new HICON[1];
        if (PInvoke.ExtractIconEx(exe, 0, icons) == 0)
            return default;

        return icons[0];
    }

    /// <summary>explorer 广播的「任务栏重建」消息 id(每次开机都不同,只能运行时问系统)。</summary>
    private static unsafe uint RegisterTaskbarCreated()
    {
        fixed (char* name = "TaskbarCreated")
            return PInvoke.RegisterWindowMessage(name);
    }
}
