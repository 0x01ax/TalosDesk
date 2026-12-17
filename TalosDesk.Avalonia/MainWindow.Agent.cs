using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using TalosDesk.Agent;
using TalosDesk.Hosts;

namespace TalosDesk;

/// <summary>
/// 右栏小塔:面板构造、三个工具回调、开关与列宽。
/// 与 WPF 壳同一条接线:助手只认当前活动窗格,分离出去的会话不在清单里。
/// </summary>
public partial class MainWindow
{
    private AgentPanel? _agentPanel;
    private bool _agentOpen;

    /// <summary>脱离到独立窗口的助手窗口;null 表示没脱离。</summary>
    private AgentWindow? _agentWindow;

    /// <summary>工具栏里的小塔按钮:开关状态跟顶栏按钮一起点亮。</summary>
    private Button? _agentToolButton;

    /// <summary>
    /// 助手面板懒创建:首次打开才建,建一次就留着。
    /// 关掉只是收列宽 —— 对话状态不该跟着开关丢;启动时不显示就不必先铺一套隐藏控件。
    /// </summary>
    private AgentPanel EnsureAgentPanel()
    {
        if (_agentPanel is { } existing)
            return existing;

        var panel = new AgentPanel();

        // 智能体只认当前活动的窗格:切标签、分屏之后不用再通知它。
        panel.PaneProvider = () => _active?.ActivePane;

        // 助手发起新连接(connect_session 工具)也走这条管线:
        // 存过的密码/私钥/代理原样复用,没存的弹应用自己的密码框。
        panel.ConnectProvider = record =>
        {
            _ = ConnectDeviceAsync(record);
            return true;
        };

        // 助手断开会话交回窗口关标签:一个标签一格画面,关标签就是断会话。
        panel.DisconnectProvider = CloseAgentSession;

        // 助手切会话到前台:激活所属标签,与用户点标签条同一条路。
        panel.FocusProvider = FocusAgentSession;

        // 会话清单只列还在主窗口里的:分离出去的会话在独立窗口上,这边碰不到它。
        panel.HostSessionProvider = () =>
        {
            var list = new List<HostSession>();
            var n = 0;
            foreach (var tab in _tabs.Where(t => !_detached.ContainsKey(t)))
            {
                foreach (var pane in tab.Panes)
                {
                    n++;
                    list.Add(new HostSession($"s{n}", pane.Title, pane.Kind, pane.IsAlive, pane, null, pane.SshOptions));
                }

                if (tab.Remote is { } remote)
                {
                    n++;
                    list.Add(new HostSession($"s{n}", remote.Title, remote.Protocol, remote.IsAlive, null, remote, null));
                }
            }
            return list;
        };

        // 面板里的「模型设置」入口:开设置窗口,直接落在模型页。
        panel.SettingsRequested = modelPage => OpenSettingsDialog(modelPage ? 2 : 0);

        // 左缘拖宽:面板自己算目标宽度,列宽归窗口改。
        panel.WidthRequested = width =>
            WorkArea.ColumnDefinitions[3].Width = new GridLength(width);

        // 面板头上的脱离键:搬进独立窗口,右列让位。
        panel.DetachRequested = DetachAgent;

        AgentHost.Children.Add(panel);
        _agentPanel = panel;
        return panel;
    }

    /// <summary>构造时只接好开关,面板本体等首次打开再建。</summary>
    private void InitAgent()
    {
        // 顶栏那个小塔键:与工具栏、菜单、快捷键同一个出口。
        AgentToggleButton.Click += (_, _) => ToggleAgent();

        ApplyAgentLayout();
    }

    /// <summary>开/关助手面板。菜单项、工具栏按钮与快捷键都走这里。</summary>
    private void ToggleAgent()
    {
        // 独立窗口开着时这颗键收起浮窗(对话不丢),再点会落回右列。
        if (_agentWindow is not null)
        {
            _agentWindow.Close();
            return;
        }

        _agentOpen = !_agentOpen;
        if (_agentOpen)
        {
            EnsureAgentPanel();
            EnsureAgentPanelHosted();
        }

        ApplyAgentLayout();
        // 菜单里的勾选状态跟着变。
        BuildMenuBar();
    }

    /// <summary>
    /// 把面板实例挂回主窗口右列。脱离窗关掉后内容已从窗口摘走,
    /// 面板不在任何父节点下 —— 再点小塔键时必须先挂回来,否则右列只是一块空白。
    /// </summary>
    private void EnsureAgentPanelHosted()
    {
        if (_agentPanel is not { } panel)
            return;
        if (ReferenceEquals(panel.Parent, AgentHost))
            return;

        if (panel.Parent is Panel old)
            old.Children.Remove(panel);
        AgentHost.Children.Add(panel);
    }

    /// <summary>助手面板在所有视图里都能开:开着就占右列(宽度由用户拖拽决定)。</summary>
    private void ApplyAgentLayout()
    {
        WorkArea.ColumnDefinitions[3].Width = _agentOpen
            ? new GridLength(AppPreferences.Instance.AgentPanelWidth)
            : new GridLength(0);
        AgentHost.IsVisible = _agentOpen;
        var active = _agentOpen || _agentWindow is not null ? "active" : null;
        AgentToggleButton.Tag = active;
        if (_agentToolButton is not null)
            _agentToolButton.Tag = active;
    }

    /// <summary>
    /// 把助手面板脱离主窗口,做成独立窗口(与标签页分离同一手感)。
    /// 搬的是同一个面板实例,对话/流式/排队状态都不重建;右列让位不再挤占画面。
    /// </summary>
    private void DetachAgent()
    {
        if (_agentPanel is not { } panel || _agentWindow is not null)
            return;

        // 一个 UI 元素同时只能有一个父节点:先从右列摘掉,再交给独立窗口。
        if (ReferenceEquals(panel.Parent, AgentHost))
            AgentHost.Children.Remove(panel);

        _agentOpen = false;
        ApplyAgentLayout();
        panel.SetDetached(true);

        var window = new AgentWindow();
        window.ReattachRequested += ReattachAgent;
        window.Closed += (_, _) =>
        {
            // 收回路径先清登记再关窗,这里只处理用户直接关窗(× / Alt+F4):
            // 收起助手,对话仍在面板实例里,下次点亮小塔键会落回右列。
            if (!ReferenceEquals(_agentWindow, window))
                return;

            _agentWindow = null;
            window.DetachContent();
            panel.SetDetached(false);
            ApplyAgentLayout();
            BuildMenuBar();
        };

        _agentWindow = window;
        window.Attach(panel);
        window.Show();
        window.Activate();

        BuildMenuBar();
    }

    /// <summary>把独立窗口里的助手收回主窗口右列。</summary>
    private void ReattachAgent()
    {
        if (_agentWindow is not { } window)
            return;

        // 先清登记再关窗:关窗回调看到没登记就不会当作用户关窗再收一遍。
        _agentWindow = null;
        window.DetachContent();
        window.Close();

        if (_agentPanel is not { } panel)
            return;

        EnsureAgentPanelHosted();
        panel.SetDetached(false);
        _agentOpen = true;
        ApplyAgentLayout();
        BuildMenuBar();
        Activate();
    }

    /// <summary>退出主窗口时连独立助手窗口一并收掉,否则进程会因它还在而留在后台。</summary>
    private void CloseAgentOnExit()
    {
        if (_agentWindow is not { } window)
            return;

        _agentWindow = null;
        window.DetachContent();
        window.Close();
    }

    /// <summary>
    /// 知识库管理窗口。模型配置拿助手面板那一份 —— 别处再 Load 一份就成了两份。
    /// 助手没建好时退回新读一份,窗口照样能用。
    /// </summary>
    private void OpenKnowledgeWindow()
    {
        var settings = _agentPanel?.ModelSettings ?? Settings.Load();
        var window = new KnowledgeWindow(settings);
        _ = window.ShowDialog(this);
    }

    /// <summary>
    /// 助手 disconnect_session 的出口:按会话的窗格找到所属标签关掉。
    /// 分离到独立窗口的会话不在清单里,找不到就回 false 让工具转告模型。
    /// </summary>
    private bool CloseAgentSession(HostSession session)
    {
        var tab = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t)
            && (session.Terminal is Sessions.TerminalPane terminal && t.Panes.Contains(terminal)
                || session.Remote is not null && ReferenceEquals(t.Remote, session.Remote)));
        if (tab is null)
            return false;

        CloseTab(tab);
        return true;
    }

    /// <summary>
    /// 助手 focus_session 的出口:按会话的窗格找到所属标签激活。
    /// 工具在后台线程跑,激活是界面操作,切回 UI 线程再做。
    /// </summary>
    private bool FocusAgentSession(HostSession session)
    {
        var tab = _tabs.FirstOrDefault(t => !_detached.ContainsKey(t)
            && (session.Terminal is Sessions.TerminalPane terminal && t.Panes.Contains(terminal)
                || session.Remote is not null && ReferenceEquals(t.Remote, session.Remote)));
        if (tab is null)
            return false;

        Dispatcher.UIThread.Post(() => ActivateTab(tab));
        return true;
    }
}
