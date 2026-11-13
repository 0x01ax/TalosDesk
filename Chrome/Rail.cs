using System.Windows;
using System.Windows.Controls;

namespace TalosDesk.Chrome;

/// <summary>
/// 左边的竖排图标条。点一下换左边那一栏显示什么。
///
/// 【只有三格】
/// 会话(会话 + 主机树)、工具(十个工作区页面)、传输(文件传输记录)。
/// 再多就成了一条窄窄的抽屉 —— 每格都得配图标和提示,用户还得记住哪格在哪。
///
/// 【当前格要看得见】
/// 窄条只有 32px,没有文字说明。所以当前格必须有明确的选中态
/// (底色 + 强调色的图标),否则用户点了不知道自己在哪一栏。
/// </summary>
public partial class Rail : UserControl
{
    /// <summary>左边那一栏现在显示什么。</summary>
    public enum Pane
    {
        /// <summary>会话 + 主机树。</summary>
        Sessions,

        /// <summary>十个工作区页面。</summary>
        Tools,

        /// <summary>文件传输。</summary>
        Transfers,
    }

    /// <summary>用户点了某一格。</summary>
    public event Action<Pane>? PaneRequested;

    private Pane _current = Pane.Sessions;

    public Rail()
    {
        InitializeComponent();
        ApplyCurrent();
    }

    /// <summary>当前选中的那一格。</summary>
    public Pane Current => _current;

    /// <summary>切换到某一格(代码驱动,比如菜单栏里选了「工具」)。</summary>
    public void Select(Pane pane)
    {
        _current = pane;
        ApplyCurrent();
    }

    private void ApplyCurrent()
    {
        SessionsButton.Tag = _current == Pane.Sessions ? "active" : null;
        ToolsButton.Tag = _current == Pane.Tools ? "active" : null;
        TransfersButton.Tag = _current == Pane.Transfers ? "active" : null;
    }

    private void OnSelectSessions(object sender, RoutedEventArgs e) => Request(Pane.Sessions);

    private void OnSelectTools(object sender, RoutedEventArgs e) => Request(Pane.Tools);

    private void OnSelectTransfers(object sender, RoutedEventArgs e) => Request(Pane.Transfers);

    private void Request(Pane pane)
    {
        if (_current == pane)
        {
            // 再点一次当前格:把左边那一栏彻底收起来,给内容区腾地方。
            // 呼应 Xshell —— 左边是可以整体隐藏的。
            PaneRequested?.Invoke(pane);
            return;
        }

        _current = pane;
        ApplyCurrent();
        PaneRequested?.Invoke(pane);
    }
}
