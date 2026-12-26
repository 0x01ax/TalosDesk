using Avalonia.Controls;
using TalosDesk.Views;

namespace TalosDesk;

/// <summary>
/// 工具页接线:左栏「工具」「传输」两格的内容与 VaultView 工作区。
/// 对齐 WPF 壳 MainWindow.xaml.cs 的 ShowTool / RefreshToolBarState 部分。
/// </summary>
public partial class MainWindow
{
    private VaultView? _vaultView;
    private SftpView? _sftpView;
    private ToolsPanel? _toolsPanel;
    private TransfersPanel? _transfersPanel;
    private ToolKind? _tool;
    private Button? _sftpButton;

    /// <summary>构造时只挂工具清单与传输流水;工作区视图 / 文件传输视图首次打开时再建。</summary>
    private void InitTools()
    {
        _toolsPanel = new ToolsPanel();
        _toolsPanel.SetItems(ToolCatalog.All
            .Select(e => new ToolsPanel.ToolItem(e.Label, e.IconKey, e.Kind))
            .ToList());
        _toolsPanel.Selected += item => ShowTool((ToolKind)item.Tag);
        ToolsPaneHost.Children.Add(_toolsPanel);

        _transfersPanel = new TransfersPanel();
        TransfersPaneHost.Children.Add(_transfersPanel);
    }

    /// <summary>
    /// 工作区视图懒创建。构造即渲染监控页并在后台读本机信息,启动时不显示就白占一堆控件与内存。
    /// </summary>
    private VaultView EnsureVaultView()
    {
        if (_vaultView is null)
        {
            _vaultView = new VaultView();
            _vaultView.CloseRequested += ClosePage;
            _vaultView.HostsChanged += RefreshHosts;
            _vaultView.SendToTerminalRequested += SendSnippetToTerminal;
            _vaultView.SharingChanged += sharing =>
            {
                StatusVersion.Text = "v" + AppInfo.Version + (sharing ? " · " + Loc.T("共享已开启") : "");
                Title = sharing ? "Talos Desk · " + Loc.T("共享已开启") : "Talos Desk";
            };
            VaultViewHost.Children.Add(_vaultView);
        }

        return _vaultView;
    }

    /// <summary>文件传输视图懒创建。构造即枚举本机用户目录生成列表,首次打开才值当。</summary>
    private SftpView EnsureSftpView()
    {
        if (_sftpView is null)
        {
            _sftpView = new SftpView();
            SftpViewHost.Children.Add(_sftpView);
        }

        return _sftpView;
    }

    /// <summary>切到某个工具页面:左栏跟着内容走 —— 工具页 → 工具清单,文件传输 → 传输清单。</summary>
    private void ShowTool(ToolKind kind)
    {
        _tool = kind;

        _leftPane = kind == ToolKind.Sftp ? LeftPane.Transfers : LeftPane.Tools;
        _leftCollapsed = false;
        ApplyLeftLayout();
        _toolsPanel?.SetActive(kind);

        if (kind == ToolKind.Sftp)
        {
            EnsureSftpView();
            ShowView(AppViewKind.Sftp);
            return;
        }

        EnsureVaultView().ShowSection(ToolCatalog.ToVaultSection(kind));
        ShowView(AppViewKind.Vault);
    }

    /// <summary>工具栏「文件传输」按钮按当前视图点亮。</summary>
    private void RefreshToolBarState()
    {
        if (_sftpButton is not null)
            _sftpButton.Tag = _tool == ToolKind.Sftp ? "active" : null;
    }

    /// <summary>换主题后重建按快照着色的工具页小件。</summary>
    private void RefreshToolsTheme()
    {
        _vaultView?.RefreshTheme();
        _sftpView?.RefreshTheme();
        _toolsPanel?.Refresh();
        _transfersPanel?.Refresh();
        _tree?.RefreshTheme();
    }
}
