using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TalosDesk.Hosts;

namespace TalosDesk.Chrome;

/// <summary>
/// 快捷连接条:一个输入框 + 连接按钮 + 最近连接的下拉。
///
/// 【它做什么】
/// 用户在上面输一个地址(或者清单里的主机名),回车即连。
/// 输入先经过 <see cref="QuickConnectParser"/> 解析,再决定:
///   · 命中已保存的主机 → 用它的全部配置(代理档、私钥、指纹校验)连
///   · 没命中           → 当成新机器,弹口令框再连
///
/// 【历史】
/// 最近连过的 10 条存在 <see cref="AppPreferences"/>,跟着人走。
/// </summary>
public partial class QuickConnect : UserControl
{
    /// <summary>用户提交了一行输入。参数是解析好的目标。</summary>
    public event Action<QuickTarget>? ConnectRequested;

    /// <summary>用户点了历史里的某一条。参数是那一行原文。</summary>
    public event Action<string>? HistoryPicked;

    private const int MaxHistory = 10;

    public QuickConnect()
    {
        InitializeComponent();
    }

    /// <summary>把最近连过的地址填进下拉。</summary>
    public void SetHistory(IReadOnlyList<string> history)
    {
        if (history.Count == 0)
        {
            HistoryButton.Visibility = Visibility.Hidden;
            return;
        }

        HistoryButton.Visibility = Visibility.Visible;
    }

    /// <summary>当前输入框里的字(给窗口读,比如菜单里「用当前输入连接」)。</summary>
    public string Text => Input.Text;

    /// <summary>把焦点交给输入框。</summary>
    public void FocusInput() => Input.Focus();

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        Submit();
    }

    private void OnGo(object sender, RoutedEventArgs e) => Submit();

    private void Submit()
    {
        if (!QuickConnectParser.TryParse(Input.Text, out var target, out var error))
        {
            Status(error);
            return;
        }

        Status("");
        ConnectRequested?.Invoke(target);
    }

    /// <summary>在输入框下面挂一条短提示(比如「端口得是数字」)。</summary>
    private void Status(string message)
    {
        ToolTip = message;
        Input.ToolTip = message;
    }

    private void OnShowHistory(object sender, RoutedEventArgs e)
    {
        var history = AppPreferences.Instance.QuickHistory;
        if (history.Count == 0)
            return;

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = HistoryButton };

        foreach (var entry in history)
        {
            var item = new MenuItem
            {
                Header = entry,
                Style = (Style)FindResource("MenuItemDark"),
            };
            item.Click += (_, _) =>
            {
                Input.Text = entry;
                HistoryPicked?.Invoke(entry);
                Input.Focus();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }
}
