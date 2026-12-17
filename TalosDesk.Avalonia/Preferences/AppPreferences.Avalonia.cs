using Avalonia.Input;

namespace TalosDesk;

/// <summary>
/// Avalonia 壳对共享偏好(<see cref="AppPreferences"/>)的键位解析补充:把「Ctrl+Shift+F」
/// 这样的键位文本翻成 Avalonia 的 <see cref="KeyGesture"/>。
///
/// 【为什么放在壳而不是 Core】KeyGesture / KeyModifiers 是 Avalonia 类型。
/// 【为什么有普通静态入口】测试工程同时引用 WPF 与 Avalonia 两个壳,
/// WPF 侧的扩展成员撞名时会歧义;测试直接用 <see cref="AppPreferencesAvalonia.Parse"/> 无歧义。
/// </summary>
public static class AppPreferencesAvalonia
{
    /// <summary>把「Ctrl+Shift+F」这样的文本翻成 Avalonia 的 KeyGesture。翻不了就返回 null。</summary>
    public static KeyGesture? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;

        try
        {
            return new KeyGesture(ParseKey(text), ParseModifiers(text));
        }
        catch (Exception)
        {
            // 用户手改配置文件写了个看不懂的键位 —— 当它没配,别让整个设置页起不来。
            return null;
        }
    }

    private static Key ParseKey(string text)
    {
        // 【★ 必须走 AvaloniaKeyNames 而不是 Enum.Parse】见那里的注释。
        if (!AvaloniaKeyNames.TryParse(text.Split('+').Last().Trim(), out var key))
            throw new FormatException("无法识别的键位: " + text);

        return key;
    }

    private static KeyModifiers ParseModifiers(string text)
    {
        var mods = KeyModifiers.None;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            switch (part.Trim().ToLowerInvariant())
            {
                case "ctrl" or "control":
                    mods |= KeyModifiers.Control;
                    break;
                case "shift":
                    mods |= KeyModifiers.Shift;
                    break;
                case "alt":
                    mods |= KeyModifiers.Alt;
                    break;
                case "win" or "windows" or "meta":
                    mods |= KeyModifiers.Meta;
                    break;
            }
        }

        return mods;
    }
}

/// <summary>
/// 与 WPF 壳的 AppPreferencesWpf 同形的扩展块:调用方写 <c>AppPreferences.ParseGesture(...)</c>。
/// </summary>
public static class AppPreferencesAvaloniaExtensions
{
    extension(AppPreferences)
    {
        /// <summary>把「Ctrl+Shift+F」这样的文本翻成 Avalonia 的 KeyGesture。翻不了就返回 null。</summary>
        public static KeyGesture? ParseGesture(string? text) => AppPreferencesAvalonia.Parse(text);
    }
}
