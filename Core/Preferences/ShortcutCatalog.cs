namespace TalosDesk;

/// <summary>
/// 一个可配置动作的元数据:动作 id、名字、分组、默认键位文本。
///
/// 【为什么键位是字符串】
/// 键位文本是落进 preferences.json 的格式,也是设置页显示的内容;
/// 翻成 WPF 的 KeyGesture 还是 Avalonia 的 KeyGesture 由各自的壳决定。
/// </summary>
public sealed record ShortcutDefinition(string Id, string Name, string Category, string DefaultGesture)
{
    /// <summary>这个动作能不能被禁用。没用的动作给个「无」键位就是禁用。</summary>
    public bool Enabled => !string.IsNullOrWhiteSpace(DefaultGesture);
}

/// <summary>
/// 可配置的动作清单。
///
/// 【★ 这里只列「名字、默认键位」,不含具体实现】
/// 真正的动作在各壳的主窗口里注册(它才知道怎么新建标签、怎么分屏)。
/// 这个清单是设置页看的:用户能改哪些键、默认是什么;两个壳展示同一套动作。
///
/// 【为什么终端自己的复制/粘贴也在这里】
/// 它们看起来是终端的行为,但键位是全局的,用户在设置里改「粘贴」时
/// 期望的是所有终端都跟着变。所以列在这里,实现挂在终端控件上。
/// </summary>
public static class ShortcutCatalog
{
    /// <summary>动作 id → (名字, 分组, 默认键位)。</summary>
    private static readonly ShortcutDefinition[] Definitions =
    {
        // ---- 会话 ----
        new("tab.new", "新建终端标签", "会话", "Ctrl+T"),
        new("tab.close", "关闭当前标签", "会话", "Ctrl+W"),
        new("tab.next", "下一个标签", "会话", "Ctrl+Tab"),
        new("tab.prev", "上一个标签", "会话", "Ctrl+Shift+Tab"),
        new("tab.detach", "分离到独立窗口", "会话", "Ctrl+Shift+D"),
        // 分屏不用 Ctrl+D/Ctrl+V 这类终端控制键:Ctrl+D 在 shell 里是 EOF,
        // 被窗口抢走的话用户连 exit 都敲不了。Alt+Shift 组合与终端字节流不冲突。
        new("pane.split", "左右分屏", "会话", "Alt+Shift+D"),
        new("pane.splitv", "上下分屏", "会话", "Alt+Shift+V"),
        new("pane.unsplit", "关闭分屏(标签并入邻组)", "会话", "Alt+Shift+W"),
        new("pane.search", "在回滚中查找", "会话", "Ctrl+F"),
        new("session.reconnect", "重新连接断开的会话", "会话", "Ctrl+Shift+R"),

        // ---- 终端 ----
        new("term.copy", "复制选中内容", "终端", "Ctrl+C"),
        new("term.paste", "粘贴", "终端", "Ctrl+V"),
        new("term.clear", "清屏", "终端", "Ctrl+L"),

        // ---- 视图 ----
        new("view.vault", "工作区", "视图", "Ctrl+1"),
        new("view.terminal", "终端", "视图", "Ctrl+2"),
        new("view.sftp", "SFTP", "视图", "Ctrl+3"),

        // ---- 连接 ----
        new("connect.quick", "快速连接", "连接", "Ctrl+K"),

        // ---- 其它 ----
        new("app.agent", "助手面板", "其它", "Ctrl+J"),
        new("app.settings", "设置", "其它", "Ctrl+,"),
    };

    /// <summary>全部可配置动作(按声明顺序)。</summary>
    public static IReadOnlyList<ShortcutDefinition> All { get; } = Definitions;

    /// <summary>按 id 找动作。</summary>
    public static ShortcutDefinition? Find(string id) =>
        Definitions.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal));
}
