using TalosDesk.TalosLink;

namespace TalosDesk.Remote;

/// <summary>桌面状态到界面文案；每个分支显式 Loc.T，便于本地化覆盖检查与语言切换。</summary>
internal static class TalosDesktopText
{
    public static string Describe(TalosDesktopState state) => state switch
    {
        TalosDesktopState.Ready => Loc.T("已连接"),
        TalosDesktopState.SessionDisconnected => Loc.T("会话已断开"),
        TalosDesktopState.NoMonitor => Loc.T("没有可用显示器"),
        TalosDesktopState.CaptureFailed => Loc.T("捕获失败"),
        TalosDesktopState.SignInRequired => Loc.T("需要登录"),
        _ => Loc.T("正在恢复桌面…"),
    };

    public static bool IsFailure(TalosDesktopState state) =>
        state is TalosDesktopState.SessionDisconnected or TalosDesktopState.NoMonitor or TalosDesktopState.CaptureFailed;
}
