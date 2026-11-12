using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace TalosDesk.Chrome;

/// <summary>
/// 布尔值转可见性。
///
/// WPF 自带的 <c>BooleanToVisibilityConverter</c> 也能用,但它是 <c>BooleanToVisibilityConverter</c>
/// 类型的资源,得写全名。这里包一层,顺便把「false → Hidden」和「false → Collapsed」分开:
/// 隐藏的按钮应该占位也不占,别在标题栏上留个空档。
/// </summary>
public sealed class BoolToVisibilityConverter : IValueConverter
{
    /// <summary>false 时是 Hidden(还占位)还是 Collapsed(不占位)。</summary>
    public bool UseHidden { get; set; }

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var flag = value is bool b && b;

        // 允许 "false" / "0" 这种字符串反转,省得再写一个。
        if (value is string s && bool.TryParse(s, out var parsed))
            flag = parsed;

        if (parameter is string p && bool.TryParse(p, out var invert))
            flag = invert ? !flag : flag;

        return flag ? Visibility.Visible
            : UseHidden ? Visibility.Hidden : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        return value is Visibility v && v == Visibility.Visible;
    }
}
