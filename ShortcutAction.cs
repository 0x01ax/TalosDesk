using System.Windows;
using System.Windows.Input;

namespace TalosDesk;

/// <summary>
/// 一个可绑定的动作:名字、默认键位、能做��事。
///
/// 【为什么动作和键位要分开】
/// 键位是「用户怎么按」,动作是「程序做什么」。两者的对应关系会变 ——
/// 用户想把「复制」改成 Ctrl+Shift+C,动作本身一点没变。
/// 把它们拆开,设置页要改的只是键位,代码里引用的永远是动作 id。
///
/// 【★ 一个动作可以有多套键位】
/// 比如「查找」既有 Ctrl+F 也有 Ctrl+Shift+F。
/// 所以存的是「动作 id → 键位」的表(见 <see cref="AppPreferences.Shortcuts"/>),
/// 而不是「键位 → 动作」的反向表 —— 反过来就没法表达「一个动作两个键」。
/// </summary>
public sealed class ShortcutAction
{
    public string Id { get; }
    public string Name { get; }

    /// <summary>分组。设置页按它分区。</summary>
    public string Category { get; }

    /// <summary>默认键位(没被用户改过的时候用这个)。</summary>
    public string DefaultGesture { get; }

    /// <summary>触发动作的回调。</summary>
    public Action Invoke { get; }

    public ShortcutAction(string id, string name, string category, string defaultGesture, Action invoke)
    {
        Id = id;
        Name = name;
        Category = category;
        DefaultGesture = defaultGesture;
        Invoke = invoke;
    }

    /// <summary>这个动作能不能被禁用。没用的动作给个「无」键位就是禁用。</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(DefaultGesture);
}

/// <summary>
/// 快捷键的登记处:哪些动作存在、当前键位是什么、怎么挂到窗口上。
///
/// 【为什么用 <see cref="KeyBinding"/> 而不是自己处理按键事件】
/// WPF 的 InputBinding 走的是命令/路由机制,焦点在终端里、在文本框里、在列表里,
/// 行为是一致的。自己 hook KeyDown 的话,焦点一变就得重新判断一遍,容易漏。
///
/// 【★ 但有个坑:焦点在终端里时,按键会被 <c>TerminalControl</c> 先吃掉】
/// 终端要自己处理 Ctrl+C / Ctrl+V / Ctrl+F 这些。
/// 所以绑定在窗口级会**先于**终端的 OnKeyDown 触发吗?不会 —— 路由事件是从焦点往上走,
/// 终端自己处理完就 <c>e.Handled = true</c> 了,窗口级的 InputBinding 收不到。
/// 因此终端相关的动作(复制/粘贴/查找)不走 InputBinding,
/// 而是让 <c>TerminalControl</c> 自己问「这个组合键被绑成什么动作」。
/// </summary>
public sealed class ShortcutRegistry
{
    private readonly Dictionary<string, ShortcutAction> _actions = new();

    /// <summary>按登记顺序排(设置页就按这个顺序显示)。</summary>
    public List<ShortcutAction> Ordered { get; } = new();

    public ShortcutRegistry()
    {
    }

    /// <summary>登记一个动作。</summary>
    public ShortcutAction Register(string id, string name, string category, string defaultGesture, Action invoke)
    {
        var action = new ShortcutAction(id, name, category, defaultGesture, invoke);
        _actions[id] = action;
        Ordered.Add(action);
        return action;
    }

    public ShortcutAction? Find(string id) => _actions.GetValueOrDefault(id);

    /// <summary>取动作当前的键位文本:用户改过的用用户的,否则用默认。</summary>
    public string GestureOf(ShortcutAction action, AppPreferences? prefs = null)
    {
        prefs ??= AppPreferences.Instance;
        return prefs.GetShortcut(action.Id, action.DefaultGesture);
    }

    /// <summary>
    /// 解析某个动作当前的键位。解析不了(用户写了乱码)返回 null。
    /// </summary>
    public KeyGesture? GestureFor(ShortcutAction action, AppPreferences? prefs = null) =>
        AppPreferences.ParseGesture(GestureOf(action, prefs));

    /// <summary>
    /// 按当前偏好,把动作绑到窗口上。
    ///
    /// 走 <see cref="InputBinding"/> 的动作。终端自己的快捷键(复制/粘贴/查找)
    /// 不在这里 —— 它们由 <c>TerminalControl</c> 自己处理,见类型注释。
    /// </summary>
    public void BindTo(Window window, IEnumerable<ShortcutAction> actions, AppPreferences? prefs = null)
    {
        window.InputBindings.Clear();

        foreach (var action in actions)
        {
            var gesture = GestureFor(action, prefs);
            if (gesture is null)
                continue;

            window.InputBindings.Add(new KeyBinding(
                new RelayCommand(action.Invoke),
                gesture.Key,
                gesture.Modifiers));
        }
    }

    /// <summary>供 KeyBinding 用的命令包装。</summary>
    private sealed class RelayCommand : ICommand
    {
        private readonly Action _action;

        public RelayCommand(Action action) => _action = action;

        public event EventHandler? CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object? parameter) => true;

        public void Execute(object? parameter) => _action();
    }
}
