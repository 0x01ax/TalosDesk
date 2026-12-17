using Avalonia.Controls;
using TalosDesk.Sessions;

namespace TalosDesk;

/// <summary>
/// 会话分离到独立窗口 / 收回主窗口。
/// 对齐 WPF 壳 MainWindow.xaml.cs 的独立窗口部分(DetachTab / ReattachTab / ReattachFromTree)。
/// </summary>
public partial class MainWindow
{
    /// <summary>被剥离到独立窗口的会话:标签 → 窗口。</summary>
    private readonly Dictionary<SessionTab, DetachedSessionWindow> _detached = new();

    /// <summary>
    /// 把会话分离到独立窗口:只搬 <see cref="SessionTab.Root"/> 这个 UI 元素,
    /// 底层连接、终端缓冲区、远端会话都不重建。
    /// </summary>
    private void DetachTab(SessionTab tab)
    {
        if (_detached.ContainsKey(tab))
            return;

        var group = _workspace.GroupOf(tab);

        // 主窗口这边先把画面摘掉 —— 一个 UI 元素不能同时挂在两个父节点下。
        //
        // 【顺序很重要】必须在 new DetachedSessionWindow(...) 之前摘:
        // 那个构造函数会把 tab.Root 挂进新窗口,而一个 UI 元素同时只能有一个父节点。
        // 只摘这一块画面,不去动整个 PaneHost —— 分屏之后 PaneHost 里还摆着别的组。
        if (tab.Root.Parent is Panel old)
            old.Children.Remove(tab.Root);

        var window = new DetachedSessionWindow(tab);

        // 标题栏「收回主窗口」按钮:不关会话,搬回主窗口(和树上收回同一条路)。
        window.ReattachRequested += () => ReattachFromTree(tab);

        // 【关独立窗口 = 连会话一起关】
        //
        // 独立窗口就是一个正常的会话窗口:点 × 就是结束这个会话,
        // 不再自动收回主窗口(用户明确要的语义)。
        // 登记还在 = 用户自己关的窗;收回/关会话/退出这些主动路径
        // 都是先摘登记再关窗,回调里看到没登记就什么也不做,不会重复关。
        window.Closed += (_, _) =>
        {
            if (_detached.Remove(tab, out var closed))
            {
                closed.DetachContent();
                CloseSession(tab);
            }
        };

        _detached[tab] = window;

        // 组里的「当前」也得让位:分离走的画面归独立窗口,
        // 不让位的话下一次 ShowContent 会把它从独立窗口偷回主窗口。
        if (group is not null && ReferenceEquals(group.Active, tab))
        {
            var next = group.Tabs.FirstOrDefault(t => !ReferenceEquals(t, tab) && !_detached.ContainsKey(t));
            if (next is not null)
                group.Activate(next);
            else
                group.Active = null;
        }

        window.Show();

        // 【主窗口这边把位置腾出来】
        //
        // 被分离走的正好是当前会话时,主窗口不能就这么空着 —— 落到还留在主窗口的那个上。
        // 一个都不剩就显示空状态(「没有会话」)。
        if (ReferenceEquals(_active, tab))
        {
            var visible = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t));
            if (visible is not null)
            {
                ActivateTab(visible);
                return;
            }

            _active = null;
            PaneHost.Children.Clear();
            PaneEmpty.IsVisible = true;
            UpdateStatus();
            RebuildTabStrip();
            return;
        }

        UpdateStatus();
        RebuildTabStrip();
    }

    /// <summary>把当前会话分离到独立窗口(菜单入口)。</summary>
    private void DetachActiveTab()
    {
        if (_active is { } tab)
            DetachTab(tab);
    }

    /// <summary>把会话收回主窗口(菜单入口)。</summary>
    private void ReattachActiveTab()
    {
        // 当前会话就在独立窗口里 → 收它。
        if (_active is { } tab && _detached.ContainsKey(tab))
        {
            ReattachFromTree(tab);
            return;
        }

        // 主窗口的「当前」永远不会是已分离的会话(分离时让位了),
        // 所以这句菜单实际收的是独立窗口里的会话 ——
        // 只有一台在外头时毫无歧义,直接收;多台时不猜,入口在树上/小窗标题栏。
        if (_detached.Count == 1)
        {
            ReattachFromTree(_detached.Keys.First());
            return;
        }

        if (_detached.Count == 0 && _active is { } current)
            Notify(Loc.T("这个会话还在主窗口里"), current.Title, ToastKind.Info);
    }

    /// <summary>
    /// 快捷键:分离 / 收回当前会话。
    /// 已经是分离状态的就收回,不然就分离出去。
    /// </summary>
    private void ToggleDetachActive()
    {
        if (_active is not { } tab)
            return;

        if (_detached.ContainsKey(tab))
            ReattachTab(tab);
        else
            DetachTab(tab);
    }

    /// <summary>把独立窗口里的会话收回主窗口(主动收回:快捷键 / 树上入口)。</summary>
    private void ReattachTab(SessionTab tab)
    {
        // 找不到登记 = 这个会话已经被彻底关掉了,不能再把画面塞回主窗口。
        if (!_detached.Remove(tab, out var window))
            return;

        window.DetachContent();
        window.Close();

        // 会话已经被主窗口关掉了的话,就别往回捞。
        if (!_tabs.Contains(tab))
            return;

        // 收回来的会话直接切过去 —— 分离期间它不在标签条上,
        // 收回时是新出现的标签,不切过去就是「标签多了一个但画面没变」。
        ActivateTab(tab);
    }

    /// <summary>
    /// 从树上 / 小窗标题栏把一个独立窗口里的会话收回主窗口。
    ///
    /// 【先摘登记再关窗】
    /// 关窗回调看到没登记,就不会走「关窗=关会话」那条路,否则同一块画面会
    /// 一边被塞回主窗口、一边被会话关闭流程拆掉连接。
    /// </summary>
    private void ReattachFromTree(SessionTab tab)
    {
        if (!_detached.Remove(tab, out var window))
        {
            // 已经不在独立窗口里了(可能刚被关掉),走普通收回路径。
            ReattachTab(tab);
            return;
        }

        window.DetachContent();
        window.Close();

        if (!_tabs.Contains(tab))
            return;

        ActivateTab(tab);

        // 用户往往是从独立窗口点的收回:小窗没了,主窗口可能还压在别的窗口后面 ——
        // 带到前面,让收回来的会话直接落在眼前(不弹提示,窗口本身就是反馈)。
        Activate();
    }
}
