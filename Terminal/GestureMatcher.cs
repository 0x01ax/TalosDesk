using System.Windows.Input;

namespace TalosDesk.Terminal;

/// <summary>
/// 键位匹配:把一次按键和一段键位文本(比如 "Ctrl+Shift+F")对上。
///
/// 【为什么终端要自己比】
/// 终端的 Ctrl+C / Ctrl+V / Ctrl+F 是在 <c>TerminalControl.OnKeyDown</c> 里处理的,
/// 一旦处理完就 <c>e.Handled = true</c> —— 窗口级的 <see cref="InputBinding"/>
/// 根本收不到这些键。所以终端相关的快捷键必须由终端自己判断。
///
/// 【为什么不用 <see cref="KeyGesture"/> 直接比】
/// <see cref="KeyGesture"/> 没有公开的比对方法,只能拿它的 <c>Key</c> 和
/// <c>Modifiers</c> 跟当前按键比 —— 这正是这里做的事。
/// </summary>
public static class GestureMatcher
{
    /// <summary>这次按键是不是这个键位。</summary>
    public static bool Matches(KeyEventArgs e, string? gesture)
    {
        if (string.IsNullOrWhiteSpace(gesture))
            return false;

        var parts = gesture.Split('+', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        // 最后一个是主键,前面是修饰键。
        if (!Enum.TryParse<Key>(parts[^1].Trim(), ignoreCase: true, out var key))
            return false;

        if (e.Key != key)
            return false;

        return Keyboard.Modifiers == ModifiersOf(parts[..^1]);
    }

    /// <summary>键位文本里的修饰键。</summary>
    public static ModifierKeys ModifiersOf(IEnumerable<string> parts)
    {
        var mods = ModifierKeys.None;
        foreach (var part in parts)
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

    /// <summary>把一次按键翻成键位文本(用于「录制快捷键」界面显示)。</summary>
    public static string Describe(Key key, ModifierKeys modifiers)
    {
        var parts = new List<string>(4);

        if ((modifiers & ModifierKeys.Control) != 0) parts.Add("Ctrl");
        if ((modifiers & ModifierKeys.Shift) != 0) parts.Add("Shift");
        if ((modifiers & ModifierKeys.Alt) != 0) parts.Add("Alt");
        if ((modifiers & ModifierKeys.Windows) != 0) parts.Add("Win");

        parts.Add(key.ToString());
        return string.Join('+', parts);
    }
}
