using Avalonia.Input;

namespace TalosDesk.Remote;

/// <summary>
/// 一条可以整套发给远端的特殊按键组合。
///
/// 【为什么是 internal】两个壳各有一份同名的目录;公开出去会让同时引用两个壳的
/// 工程(测试)分不清该用哪一份。入口只有窗格与工具栏,都在本程序集里。
/// </summary>
internal sealed record RemoteKeyCommand(string Label, IReadOnlyList<int> Keysyms);

/// <summary>
/// 常用远程组合键目录(X11 keysym)。VNC 和 RDP 都走 keysym,到各自协议层再换算。
/// 菜单里只摆键名本身,不加「（安全序列）」这类解释尾巴 —— 菜单要一眼扫完,不要小字注脚。
///
/// 【为什么要有个目录】
/// Ctrl+Alt+Del 只是其中一条。Alt+Tab、Ctrl+Shift+Esc 这些组合键本机按下时
/// 会被操作系统先截走(切本地窗口、弹任务管理器),到不了远程窗格 —— 只能靠
/// 客户端主动按协议把键序列发给远端。把它们收进 <see cref="All"/>,工具栏、
/// 标签右键、窗格菜单共用一份,新增组合只改这里。
///
/// 【内置 + 自定义】
/// <see cref="Builtins"/> 是固定的几条;用户在「自定义…」里录的组合键落在
/// remote-keys.json,追加在内置后面。<see cref="All"/> 是三处入口(工具栏下拉 /
/// 标签右键 / 窗格菜单)共用的唯一来源,自定义改完发 <see cref="Changed"/> 让缓存的菜单重建。
/// </summary>
internal static class RemoteKeys
{
    private const int ControlL = 0xFFE3;
    private const int ShiftL = 0xFFE1;
    private const int AltL = 0xFFE9;
    private const int SuperL = 0xFFEB;
    private const int Delete = 0xFFFF;
    private const int Tab = 0xFF09;
    private const int Escape = 0xFF1B;
    private const int F4 = 0xFFC1;
    private const int F10 = 0xFFC7;
    private const int Print = 0xFF61;

    /// <summary>
    /// Windows 的安全注意序列(SAS)。服务端只认主键盘 Delete(0xFFFF),
    /// 用 0xFF9F(小键盘那个)组合齐了也不触发解锁。
    /// </summary>
    public static RemoteKeyCommand CtrlAltDel { get; } =
        new("Ctrl+Alt+Del", [ControlL, AltL, Delete]);

    /// <summary>任务管理器。</summary>
    public static RemoteKeyCommand CtrlShiftEsc { get; } =
        new("Ctrl+Shift+Esc", [ControlL, ShiftL, Escape]);

    /// <summary>切换窗口。</summary>
    public static RemoteKeyCommand AltTab { get; } =
        new("Alt+Tab", [AltL, Tab]);

    /// <summary>关闭当前窗口。</summary>
    public static RemoteKeyCommand AltF4 { get; } =
        new("Alt+F4", [AltL, F4]);

    /// <summary>开始菜单。</summary>
    public static RemoteKeyCommand Win { get; } =
        new("Win", [SuperL]);

    /// <summary>截屏键。</summary>
    public static RemoteKeyCommand PrintScreen { get; } =
        new("PrtSc", [Print]);

    /// <summary>叫出右键菜单(没有鼠标右键时用)。</summary>
    public static RemoteKeyCommand ShiftF10 { get; } =
        new("Shift+F10", [ShiftL, F10]);

    /// <summary>内置组合键。固定,不随配置变化,也不可在自定义页里删。</summary>
    public static IReadOnlyList<RemoteKeyCommand> Builtins { get; } =
        [CtrlAltDel, CtrlShiftEsc, AltTab, AltF4, Win, PrintScreen, ShiftF10];

    private static List<RemoteKeyCommand> _custom = [];

    private static IReadOnlyList<RemoteKeyCommand> _all = Builtins;

    /// <summary>按展示顺序排列的全部组合:内置在前,自定义按用户录入顺序在后。</summary>
    public static IReadOnlyList<RemoteKeyCommand> All => _all;

    /// <summary>用户自定义的那部分(编辑对话框用)。</summary>
    public static IReadOnlyList<RemoteKeyCommand> Custom => _custom;

    /// <summary>自定义组合键变过了:入口要重建菜单(窗格菜单是缓存的)。</summary>
    public static event Action? Changed;

    /// <summary>开窗时读一次 remote-keys.json。</summary>
    public static void Load()
    {
        _custom = RemoteKeyStore.Load()
            .Select(entry => new RemoteKeyCommand(entry.Label, entry.Keysyms))
            .ToList();
        Rebuild();
    }

    /// <summary>整组替换自定义组合键:先落盘(会做去重/截断),再让目录和菜单跟上。</summary>
    public static void SetCustom(IEnumerable<RemoteKeyCommand> commands)
    {
        var entries = commands
            .Select(c => new RemoteKeyEntry { Label = c.Label, Keysyms = [.. c.Keysyms] })
            .ToList();

        _custom = RemoteKeyStore.Save(entries)
            .Select(entry => new RemoteKeyCommand(entry.Label, entry.Keysyms))
            .ToList();
        Rebuild();
    }

    private static void Rebuild()
    {
        _all = [.. Builtins, .. _custom];
        Changed?.Invoke();
    }

    /// <summary>
    /// 把一次按键翻成「显示名 + keysym 序列」。翻不出来(没有对应 keysym)返回 null。
    ///
    /// 【单按修饰键也算一条】Win、Ctrl 单独按下去本身就是要发给远端的一次击键
    /// (远端弹开始菜单)。Avalonia 这时给出的 Key 就是修饰键,修饰键集合里也已经有了它,
    /// 所以只发那一个修饰键,名字也不重复成「Win+Win」。
    /// </summary>
    internal static RemoteKeyCommand? FromKey(Key key, KeyModifiers modifiers)
    {
        var keysyms = new List<int>(MaxKeys);
        var names = new List<string>(MaxKeys);

        if ((modifiers & KeyModifiers.Control) != 0) { keysyms.Add(ControlL); names.Add("Ctrl"); }
        if ((modifiers & KeyModifiers.Shift) != 0) { keysyms.Add(ShiftL); names.Add("Shift"); }
        if ((modifiers & KeyModifiers.Alt) != 0) { keysyms.Add(AltL); names.Add("Alt"); }
        if ((modifiers & KeyModifiers.Meta) != 0) { keysyms.Add(SuperL); names.Add("Win"); }

        if (ModifierName(key) is { } modifierName)
        {
            if (keysyms.Count > 0)
                return new RemoteKeyCommand(string.Join('+', names), keysyms);

            var single = KeyMap.ToKeysym(key);
            return single == 0 ? null : new RemoteKeyCommand(modifierName, [single]);
        }

        var keysym = KeyMap.ToKeysym(key);
        var name = KeyName(key);
        if (keysym == 0 || name is null)
            return null;

        keysyms.Add(keysym);
        names.Add(name);
        return new RemoteKeyCommand(string.Join('+', names), keysyms);
    }

    /// <summary>
    /// 没有名字的老配置项按 keysym 现拼一个名字,免得菜单里出现空行。
    /// 拼名字的口径在存储层(<see cref="RemoteKeyStore.DescribeKeysyms"/>),
    /// 两个壳的目录都从那里取,不各写一份。
    /// </summary>
    internal static string DescribeKeysyms(IReadOnlyList<int> keysyms) =>
        RemoteKeyStore.DescribeKeysyms(keysyms);

    private const int MaxKeys = 5;

    /// <summary>修饰键的名字。不是修饰键返回 null。</summary>
    private static string? ModifierName(Key key) => key switch
    {
        Key.LeftCtrl or Key.RightCtrl => "Ctrl",
        Key.LeftShift or Key.RightShift => "Shift",
        Key.LeftAlt or Key.RightAlt => "Alt",
        Key.LWin or Key.RWin => "Win",
        _ => null,
    };

    /// <summary>按键的显示名。没有对应 keysym 的键返回 null。</summary>
    private static string? KeyName(Key key)
    {
        // 和 KeyMap.ToKeysym 同理:字母/数字/小键盘/F 键按成员名认,不靠枚举数值。
        var name = key.ToString();
        if (name.Length == 1 && name[0] is >= 'A' and <= 'Z')
            return name;
        if (name.Length == 2 && name[0] == 'D' && char.IsAsciiDigit(name[1]))
            return name[1].ToString();
        if (name.StartsWith("NumPad", StringComparison.Ordinal) && name.Length == 7)
            return "Num" + name[6];
        if (name.Length <= 3 && name[0] == 'F' && char.IsAsciiDigit(name[1])
            && int.TryParse(name.AsSpan(1), out var fn) && fn is >= 1 and <= 12)
            return name;

        return key switch
        {
            Key.Escape => "Esc",
            Key.Tab => "Tab",
            Key.Enter => "Enter",
            Key.Back => "Backspace",
            Key.Space => "Space",
            Key.Delete => "Del",
            Key.Insert => "Ins",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PgUp",
            Key.PageDown => "PgDn",
            Key.Left => "Left",
            Key.Up => "Up",
            Key.Right => "Right",
            Key.Down => "Down",
            Key.PrintScreen => "PrtSc",
            Key.Pause => "Pause",
            Key.Apps => "Menu",
            Key.CapsLock => "CapsLock",
            Key.NumLock => "NumLock",
            Key.Scroll => "ScrollLock",
            Key.OemSemicolon => ";",
            Key.OemPlus => "+",
            Key.OemComma => ",",
            Key.OemMinus => "-",
            Key.OemPeriod => ".",
            Key.OemQuestion => "/",
            Key.OemTilde => "`",
            Key.OemOpenBrackets => "[",
            Key.OemPipe or Key.OemBackslash => "\\",
            Key.OemCloseBrackets => "]",
            Key.OemQuotes => "'",
            _ => null,
        };
    }
}
