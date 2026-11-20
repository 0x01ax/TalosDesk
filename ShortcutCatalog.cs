namespace TalosDesk;

/// <summary>
/// 可配置的动作清单。
///
/// 【★ 这里只列「名字、默认键位」,不含具体实现】
/// 真正的动作在 <see cref="MainWindow"/> 里注册(它才知道怎么新建标签、怎么分屏)。
/// 这个清单是设置页看的:用户能改哪些键、默认是什么。
///
/// 【为什么终端自己的复制/粘贴也在这里】
/// 它们看起来是终端的行为,但键位是全局的,用户在设置里改「粘贴」时
/// 期望的是所有终端都跟着变。所以列在这里,实现挂在 <see cref="TerminalControl"/> 上。
/// </summary>
public static class ShortcutCatalog
{
    /// <summary>动作 id → (名字, 分组, 默认键位)。</summary>
    private static readonly (string Id, string Name, string Category, string Gesture)[] Definitions =
    {
        // ---- 会话 ----
        ("tab.new", "新建终端标签", "会话", "Ctrl+T"),
        ("tab.close", "关闭当前标签", "会话", "Ctrl+W"),
        ("tab.next", "下一个标签", "会话", "Ctrl+Tab"),
        ("tab.prev", "上一个标签", "会话", "Ctrl+Shift+Tab"),
        ("tab.detach", "分离到独立窗口", "会话", "Ctrl+Shift+D"),
        // 分屏不用 Ctrl+D/Ctrl+V 这类终端控制键:Ctrl+D 在 shell 里是 EOF,
        // 被窗口抢走的话用户连 exit 都敲不了。Alt+Shift 组合与终端字节流不冲突。
        ("pane.split", "左右分屏", "会话", "Alt+Shift+D"),
        ("pane.splitv", "上下分屏", "会话", "Alt+Shift+V"),
        ("pane.unsplit", "关闭分屏(标签并入邻组)", "会话", "Alt+Shift+W"),
        ("pane.search", "在回滚中查找", "会话", "Ctrl+F"),
        ("session.reconnect", "重新连接断开的会话", "会话", "Ctrl+Shift+R"),

        // ---- 终端 ----
        ("term.copy", "复制选中内容", "终端", "Ctrl+C"),
        ("term.paste", "粘贴", "终端", "Ctrl+V"),
        ("term.clear", "清屏", "终端", "Ctrl+L"),

        // ---- 视图 ----
        ("view.vault", "工作区", "视图", "Ctrl+1"),
        ("view.terminal", "终端", "视图", "Ctrl+2"),
        ("view.sftp", "SFTP", "视图", "Ctrl+3"),

        // ---- 连接 ----
        ("connect.quick", "聚焦快速连接栏", "连接", "Ctrl+K"),

        // ---- 其它 ----
        ("app.agent", "助手面板", "其它", "Ctrl+J"),
        ("app.settings", "设置", "其它", "Ctrl+,"),
    };

    private static readonly List<ShortcutAction> _all = Build();

    /// <summary>全部可配置动作。</summary>
    public static IReadOnlyList<ShortcutAction> All => _all;

    /// <summary>按 id 找动作。</summary>
    public static ShortcutAction? Find(string id) => _all.FirstOrDefault(a => a.Id == id);

    /// <summary>
    /// 造一个空实现的动作清单。
    ///
    /// 设置页只需要名字和默认键位 —— 真正触发时走的是各处自己注册的绑定。
    /// </summary>
    private static List<ShortcutAction> Build() => Definitions
        .Select(d => new ShortcutAction(d.Id, d.Name, d.Category, d.Gesture, () => { }))
        .ToList();
}
