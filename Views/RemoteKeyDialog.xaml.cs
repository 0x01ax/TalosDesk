using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Chrome;
using TalosDesk.Remote;

namespace TalosDesk.Views;

/// <summary>
/// 自定义远程组合键。上面是内置几条(只读),下面是自己录的(可删)。
///
/// 录入不弹二级输入框:点「添加组合键」后按钮进入等待按键状态,直接按下想要的
/// 组合就收下,Esc 退出等待。改动即时生效 —— 关掉窗口不用再点「保存」。
/// </summary>
public partial class RemoteKeyDialog : Window
{
    /// <summary>本地草稿。每次改动都立刻交给 <see cref="RemoteKeys.SetCustom"/> 落盘。</summary>
    private List<RemoteKeyCommand> _custom = [];

    /// <summary>按钮正等着收按键。</summary>
    private bool _capturing;

    // internal 是给测试留的缝:外部入口只有 Edit()。
    internal RemoteKeyDialog()
    {
        InitializeComponent();

        ChromeHost.Apply(this);

        _custom = [.. RemoteKeys.Custom];
        Render();

        PreviewKeyDown += OnPreviewKeyDown;

        // 按键事件走窗口的隧道,但焦点得先落进来;给按钮焦点最自然。
        Loaded += (_, _) => AddButton.Focus();
    }

    /// <summary>打开编辑窗口。改动是即时的,关掉就算数,所以没有返回值。</summary>
    public static void Edit(Window? owner)
    {
        var dialog = new RemoteKeyDialog { Owner = owner };
        dialog.ShowDialog();
    }

    /// <summary>按草稿重画列表。内置用浅色,自定义用正常色并带删除按钮。</summary>
    private void Render(bool scrollToEnd = false)
    {
        RowHost.Children.Clear();

        foreach (var command in RemoteKeys.Builtins)
            RowHost.Children.Add(BuildRow(command.Label, null));

        if (_custom.Count > 0)
        {
            RowHost.Children.Add(new Border
            {
                BorderBrush = (Brush)FindResource("LineBrush"),
                BorderThickness = new Thickness(0, 1, 0, 0),
                Margin = new Thickness(0, 4, 0, 4),
            });

            foreach (var command in _custom)
            {
                var captured = command;
                RowHost.Children.Add(BuildRow(command.Label, () => Remove(captured)));
            }
        }
        else
        {
            RowHost.Children.Add(new TextBlock
            {
                Text = "还没有自定义组合键",
                FontSize = 11.5,
                Margin = new Thickness(2, 4, 0, 4),
                Foreground = (Brush)FindResource("TextFaintBrush"),
            });
        }

        // 到上限就不再让点「添加」,免得点了没反应。
        AddButton.IsEnabled = _custom.Count < RemoteKeyStore.MaxEntries;

        if (scrollToEnd)
        {
            ListScroll.UpdateLayout();
            ListScroll.ScrollToEnd();
        }
    }

    private FrameworkElement BuildRow(string label, Action? remove)
    {
        var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new TextBlock
        {
            Text = label,
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = (Brush)FindResource(remove is null ? "TextFaintBrush" : "TextBrush"),
        };
        AutomationProperties.SetName(text, label);
        row.Children.Add(text);

        if (remove is not null)
        {
            var button = new Button
            {
                Style = (Style)FindResource("RowActionButton"),
                Content = "×",
                FontSize = 13,
                Width = 22,
                Height = 22,
            };
            AutomationProperties.SetName(button, "删除 " + label);
            button.Click += (_, _) => remove();
            Grid.SetColumn(button, 1);
            row.Children.Add(button);
        }

        return row;
    }

    private void Remove(RemoteKeyCommand command)
    {
        if (_capturing)
            CancelCapture();

        // record 里的 Keysyms 是集合,按引用认人最稳(行里捕获的就是这一条)。
        _custom.RemoveAll(c => ReferenceEquals(c, command));
        Commit();
    }

    /// <summary>整组落盘并刷界面。落盘时会去重/截断,拿回真正生效的清单。</summary>
    private void Commit(bool scrollToEnd = false)
    {
        RemoteKeys.SetCustom(_custom);
        _custom = [.. RemoteKeys.Custom];
        Render(scrollToEnd);
    }

    private void OnAddClick(object sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            CancelCapture();
            return;
        }

        _capturing = true;
        AddButton.Content = "按下组合键，Esc 取消";
        AddButton.Foreground = (Brush)FindResource("AccentBrush");
        AddButton.Focus();
    }

    private void CancelCapture()
    {
        _capturing = false;
        AddButton.Content = "添加组合键";
        // 清掉本地值,前景色回到 FlatButton 样式给的 TextBrush。
        AddButton.ClearValue(Control.ForegroundProperty);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (!_capturing)
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close();
            }

            return;
        }

        e.Handled = true;

        if (e.IsRepeat)
            return;

        // Alt+键 在 WPF 里走系统键,主键在 SystemKey 上。
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None)
        {
            CancelCapture();
            return;
        }

        // 纯修饰键只是在攒组合,还没到主键 —— 继续等,不要把它当一条录下来。
        // (单按 Win 这条内置目录里已经有了,不需要在这里绕一遍。)
        if (IsModifier(key))
            return;

        var command = RemoteKeys.FromKey(key, Keyboard.Modifiers);
        if (command is null)
            return;

        CancelCapture();

        // 已经有一条一模一样的(内置或自定义),不重复添加。
        if (RemoteKeys.All.Any(c => SameKeys(c.Keysyms, command.Keysyms)))
            return;

        _custom.Add(command);
        Commit(scrollToEnd: true);
    }

    private void OnDoneClick(object sender, RoutedEventArgs e) => Close();

    private static bool IsModifier(Key key) => key is
        Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
        or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

    private static bool SameKeys(IReadOnlyList<int> a, IReadOnlyList<int> b) =>
        a.Count == b.Count && a.SequenceEqual(b);
}
