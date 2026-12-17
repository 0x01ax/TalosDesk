using System.Windows.Input;

namespace TalosDesk;

/// <summary>
/// WPF 壳对共享偏好(<see cref="AppPreferences"/>)的键位解析补充:把「Ctrl+Shift+F」
/// 这样的键位文本翻成 WPF 的 <see cref="KeyGesture"/>。
///
/// 【为什么放在 WPF 壳而不是 Core】
/// KeyGesture / ModifierKeys 是 WPF 类型,Core 不带 Windows 引用;
/// Avalonia 壳用自己的一份(AvaloniaKeyNames + Avalonia KeyGesture)解析同一套键位文本。
///
/// 【为什么用扩展块而不是第二份 partial】
/// partial 类型只能定义在同一个程序集里;AppPreferences 已归 Core 所有,
/// 壳侧只能用 C# 的静态扩展成员把 ParseGesture 挂在 AppPreferences 名下,
/// 调用方(含测试)写的 <c>AppPreferences.ParseGesture(...)</c> 一个字都不用改。
/// </summary>
public static class AppPreferencesWpf
{
    extension(AppPreferences)
    {
        /// <summary>把「Ctrl+Shift+F」这样的文本翻成 WPF 的 KeyGesture。翻不了就返回 null。</summary>
        public static KeyGesture? ParseGesture(string? text)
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
            // 【★ 必须走 KeyNames 而不是 Enum.Parse】
            // Enum.Parse(typeof(Key), "3") 不报错 —— 它按数值解析,而 3 正好是 Key.Tab。
            // 于是「Ctrl+3」会静悄悄变成「Ctrl+Tab」,按下去切标签页,谁也看不出来。
            if (!KeyNames.TryParse(text.Split('+').Last().Trim(), out var key))
                throw new FormatException("无法识别的键位: " + text);

            return key;
        }

        private static ModifierKeys ParseModifiers(string text)
        {
            var mods = ModifierKeys.None;
            foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries))
            {
                switch (part.Trim().ToLowerInvariant())
                {
                    case "ctrl" or "control":
                        mods |= ModifierKeys.Control;
                        break;
                    case "shift":
                        mods |= ModifierKeys.Shift;
                        break;
                    case "alt":
                        mods |= ModifierKeys.Alt;
                        break;
                    case "win" or "windows" or "meta":
                        mods |= ModifierKeys.Windows;
                        break;
                }
            }

            return mods;
        }
    }
}
