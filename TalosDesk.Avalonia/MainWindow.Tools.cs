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

    /// <summary>构造时挂好三块宿主:工作区视图 / 工具清单 / 传输流水。</summary>
    private void InitTools()
    {
        _vaultView = new VaultView();
        _vaultView.CloseRequested += ClosePage;
        VaultViewHost.Children.Add(_vaultView);

        _sftpView = new SftpView();
        SftpViewHost.Children.Add(_sftpView);

        _toolsPanel = new ToolsPanel();
        _toolsPanel.SetItems(ToolCatalog.All
            .Select(e => new ToolsPanel.ToolItem(e.Label, e.IconKey, e.Kind))
            .ToList());
        _toolsPanel.Selected += item => ShowTool((ToolKind)item.Tag);
        ToolsPaneHost.Children.Add(_toolsPanel);

        _transfersPanel = new TransfersPanel();
        TransfersPaneHost.Children.Add(_transfersPanel);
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
            ShowView(AppViewKind.Sftp);
            return;
        }

        _vaultView?.ShowSection(ToolCatalog.ToVaultSection(kind));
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
