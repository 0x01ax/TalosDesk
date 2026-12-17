using TalosDesk.Chrome;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Sessions;

namespace TalosDesk;

/// <summary>
/// 左栏「会话」树接线:会话/主机树的事件分发、设备增删改与状态栏搜索回显。
/// 对齐 WPF 壳 MainWindow.xaml.cs 的树接线部分;分离/收回入口见 MainWindow.Detach.cs。
/// </summary>
public partial class MainWindow
{
    private SessionTree? _tree;

    /// <summary>构造时挂好左栏的树,并把它的全部动作接到窗口上来。</summary>
    private void InitTree()
    {
        _tree = new SessionTree();
        _tree.SessionActivated += OnTreeSessionActivated;
        _tree.HostActivated += device => _ = ConnectDeviceAsync(device);
        _tree.NewSessionRequested += () => NewTab("powershell");
        _tree.HostCreateRequested += () => _ = EditDeviceAsync(null);
        _tree.HostCreateInGroupRequested += group => NewDeviceFrom(new DeviceRecord { Group = group });
        _tree.HostEditRequested += device => _ = EditDeviceAsync(device);
        _tree.HostDeleteRequested += device => _ = DeleteDeviceAsync(device);

        // 会话行上的那两个动作:分离到独立窗口 / 收回主窗口。
        _tree.DetachRequested += DetachTab;
        _tree.ReattachRequested += ReattachFromTree;
        _tree.CloseRequested += CloseTab;
        _tree.FilterChanged += OnTreeFilterChanged;
        SessionsPaneHost.Children.Add(_tree);

        if (_vaultView is not null)
            _vaultView.HostsChanged += RefreshHosts;
    }

    /// <summary>会话或设备清单变了:重画左树。</summary>
    private void RebuildTree() => _tree?.Rebuild(_tabs, _detached.Keys.ToList(), _active);

    /// <summary>
    /// 只是会话这边变了(切标签 / 开关会话 / 分离):只刷会话行。
    /// 主机清单不受影响,不跟着重画 —— 否则每切一次标签主机区就闪一下。
    /// </summary>
    private void RebuildSessionTree() => _tree?.SyncSessions(_tabs, _detached.Keys.ToList(), _active);

    /// <summary>
    /// 树上点了一个会话:已分离到独立窗口的就把它收回来一起看
    /// (对齐 WPF 壳 OnTreeSelectionChanged 的 TreeSelection.Session 分支)。
    /// </summary>
    private void OnTreeSessionActivated(SessionTab tab)
    {
        if (_detached.ContainsKey(tab))
        {
            ReattachFromTree(tab);
            return;
        }

        ActivateTab(tab);
    }

    /// <summary>设备清单变了(新建/编辑/删除):重画左树。</summary>
    private void RefreshHosts() => RebuildTree();

    /// <summary>
    /// 导入本机其它客户端里的会话。
    /// 导进来的主机和手填的一样:连上之后照样会被识别、归组。
    /// </summary>
    private async void ImportHosts()
    {
        var (accepted, imported) = await ImportHostsDialog.AskAsync(this);
        if (!accepted || imported == 0)
            return;

        RefreshHosts();
        AppLog.Write($"[导入] 新增 {imported} 台主机");
    }

    private void NewDeviceFrom(DeviceRecord prefill) => _ = EditDeviceAsync(prefill, asNew: true);

    private async Task DeleteDeviceAsync(DeviceRecord device)
    {
        var name = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;
        if (!await ConfirmDialog.AskAsync(this, "删除主机", $"删除主机「{name}」?"))
            return;

        DeviceStore.Instance.Remove(device);
        RefreshHosts();
    }

    /// <summary>树上的搜索框过滤完:状态栏回显「匹配到几台」。</summary>
    private void OnTreeFilterChanged(string keyword)
    {
        var count = _tree?.ApplyFilter(keyword) ?? 0;
        if (keyword.Length == 0)
        {
            StatusFilter.Text = "";
            StatusFilter.IsVisible = false;
            return;
        }

        StatusFilter.Text = count == 0 ? "没有匹配的主机" : $"匹配到 {count} 台";
        StatusFilter.IsVisible = true;
    }
}
