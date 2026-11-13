using System.Windows;
using System.Windows.Media;

namespace TalosDesk.Sessions;

/// <summary>
/// 主题资源查找的薄包装。
///
/// 【为什么要有它】
/// 主题资源挂在 Application 上(见 ThemeController)。但单元测试里
/// 没有 Application —— 找不到资源就会抛异常,把「测布局」变成「测资源」。
///
/// 所以这里统一走一层:找不到就返回 null,让调用方决定兜底成什么。
/// 生产环境一定有资源,返回 null 只发生在测试里。
/// </summary>
internal static class ThemeLookup
{
    /// <summary>按名字找一个画刷。找不到返回 null。</summary>
    public static Brush? Brush(string key)
    {
        var app = Application.Current;
        if (app is null)
            return null;

        try
        {
            return app.TryFindResource(key) as Brush;
        }
        catch
        {
            // 资源字典还没装好的时候(应用刚起来)也会走到这里。
            return null;
        }
    }
}
