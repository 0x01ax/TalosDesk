namespace TalosDesk;

/// <summary>
/// WPF 壳的可配置动作清单:从 Core 的 <see cref="ShortcutCatalog"/> 定义构造 WPF 的
/// <see cref="ShortcutAction"/> 对象。
///
/// 【为什么壳里还要包一层】
/// 动作清单(名字、分组、默认键位文本)在两个壳之间必须一致,所以定义归 Core;
/// WPF 的设置页和快捷键登记处要的是带触发回调的 <see cref="ShortcutAction"/>,
/// 这一层只是把 Core 定义转成那个形状 —— 空实现即可,真正触发走各处自己注册的绑定。
/// </summary>
public static class WpfShortcutCatalog
{
    private static readonly List<ShortcutAction> _all = ShortcutCatalog.All
        .Select(d => new ShortcutAction(d.Id, d.Name, d.Category, d.DefaultGesture, () => { }))
        .ToList();

    /// <summary>全部可配置动作。</summary>
    public static IReadOnlyList<ShortcutAction> All => _all;

    /// <summary>按 id 找动作。</summary>
    public static ShortcutAction? Find(string id) => _all.FirstOrDefault(a => a.Id == id);
}
