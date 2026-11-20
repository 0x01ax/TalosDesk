using System.Windows;
using System.Windows.Shell;

namespace TalosDesk.Chrome;

/// <summary>
/// 把窗口改成「只有一层标题栏」的外壳。
///
/// 为什么要这一步:
/// Windows 自带的标题栏和应用自己画的标题栏是两回事,叠起来就是两层。
/// 要去掉系统那条,得同时做两件事:
///   · <c>WindowStyle=None</c> —— 去掉系统画的非客户区;
///   · 挂一个 <see cref="WindowChrome"/> —— 把拖动、双击最大化、贴边分屏这些
///     系统行为**接管过来**。不然用户就没法拖窗口、没法最大化了。
///
/// <see cref="WindowChrome.CaptionHeight"/> 覆盖顶部那一行,那一行里没标
/// <c>IsHitTestVisibleInChrome</c> 的地方都能拖窗口。
/// </summary>
internal static class ChromeHost
{
    /// <summary>标题栏高度。跟 <c>ChromeBar</c> 的 Height 一致,两边必须对上。</summary>
    public const double CaptionHeight = 32;

    /// <summary>给窗口装上单层外壳。</summary>
    /// <param name="window">要改的窗口。</param>
    /// <param name="resizable">能不能拉大小。假的就不给拉边框。</param>
    public static void Apply(Window window, bool resizable = false)
    {
        window.WindowStyle = WindowStyle.None;

        // WindowChrome 是附加属性,必须用 SetWindowChrome 设 ——
        // 往 Resources 里塞一个同名键是不管用的(那是资源查找,不是附加属性赋值)。
        WindowChrome.SetWindowChrome(window, new WindowChrome
        {
            CaptionHeight = CaptionHeight,
            ResizeBorderThickness = resizable ? new Thickness(6) : new Thickness(0),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });
    }
}
