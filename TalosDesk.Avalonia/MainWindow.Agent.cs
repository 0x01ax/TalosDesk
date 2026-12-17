using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using TalosDesk.Agent;
using TalosDesk.Hosts;

namespace TalosDesk;

/// <summary>
/// 右栏大模型助手:面板构造、三个工具回调、开关与列宽。
/// 与 WPF 壳同一条接线:助手只认当前活动窗格,分离出去的会话不在清单里。
/// </summary>
public partial class MainWindow
{
    private AgentPanel? _agentPanel;
    private bool _agentOpen;

    /// <summary>
    /// 助手面板:构造一次就留着,关掉只是收列宽 —— 对话状态不该跟着开关丢。
    /// </summary>
    private void InitAgent()
    {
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

        AgentHost.Children.Add(panel);
        _agentPanel = panel;

        // 顶栏那个闪电键:与工具栏、菜单、快捷键同一个出口。
        AgentToggleButton.Click += (_, _) => ToggleAgent();

        ApplyAgentLayout();
    }

    /// <summary>开/关助手面板。菜单项、工具栏按钮与快捷键都走这里。</summary>
    private void ToggleAgent()
    {
        _agentOpen = !_agentOpen;
        ApplyAgentLayout();
        // 菜单里的勾选状态跟着变。
        BuildMenuBar();
    }

    /// <summary>助手面板在所有视图里都能开:开着就占右列(宽度由用户拖拽决定)。</summary>
    private void ApplyAgentLayout()
    {
        WorkArea.ColumnDefinitions[3].Width = _agentOpen
            ? new GridLength(AppPreferences.Instance.AgentPanelWidth)
            : new GridLength(0);
        AgentHost.IsVisible = _agentOpen;
        AgentToggleButton.Tag = _agentOpen ? "active" : null;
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
