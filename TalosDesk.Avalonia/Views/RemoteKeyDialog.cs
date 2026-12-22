using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Remote;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 自定义远程组合键。上面是内置几条(只读),下面是自己录的(可删)。
///
/// 录入不弹二级输入框:点「添加组合键」后按钮进入等待按键状态,直接按下想要的
/// 组合就收下,Esc 退出等待。改动即时生效 —— 关掉窗口不用再点「保存」。
///
/// 【为什么整窗代码构筑】Avalonia 壳里的小对话框一律不写 axaml(见 ValueDialog):
/// 一个窗、几行控件,代码比 XAML + 后台文件更好读,也少一个命名空间里的重名类型。
/// 【为什么是 internal】两个壳各有一份同名窗口;公开出去会让同时引用两壳的测试工程
/// 分不清该用哪一份。
/// </summary>
internal static class RemoteKeyDialog
{
    /// <summary>打开编辑窗口。改动是即时的,关掉就算数,所以没有返回值。</summary>
    public static void Edit(Window? owner)
    {
        if (owner is null)
            return;

        _ = ShowAsync(owner);
    }

    private static async Task ShowAsync(Window owner)
    {
        var (window, _) = BuildDialog();
        await window.ShowDialog(owner);
    }

    /// <summary>测试用:造好窗口与行容器,不弹模态。</summary>
    internal static (Window Window, StackPanel RowHost) CreateForTest()
    {
        var (window, state) = BuildDialog();
        return (window, state.RowHost);
    }

    private static (Window Window, DialogState State) BuildDialog()
    {
        var window = new Window
        {
            Title = Loc.T("远程按键"),
            Width = 420,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeLookup.Brush("BgBrush"),
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = 40,
            WindowDecorations = WindowDecorations.BorderOnly,
        };

        var state = new DialogState(window);

        window.Content = state.Build();
        state.Render();

        window.Opened += (_, _) => state.FocusAddButton();

        // 录入按键走窗口的隧道:焦点在按钮上,主键也得先到这儿。
        window.AddHandler(InputElement.KeyDownEvent, state.OnKeyDown, RoutingStrategies.Tunnel);

        return (window, state);
    }

    /// <summary>
    /// 一次编辑的窗口状态。拆成类是为了让渲染/录入/落盘三件事共用一份草稿,
    /// 而不是把这些都塞进一长串闭包。
    /// </summary>
    private sealed class DialogState
    {
        private readonly Window _window;
        private readonly StackPanel _rowHost = new();
        private readonly ScrollViewer _scroll = new()
        {
            MaxHeight = 262,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        private readonly Button _addButton = new()
        {
            Classes = { "dialog" },
            Content = Loc.T("添加组合键"),
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        /// <summary>本地草稿。每次改动都立刻交给 RemoteKeys.SetCustom 落盘。</summary>
        private List<RemoteKeyCommand> _custom = [];

        /// <summary>按钮正等着收按键。</summary>
        private bool _capturing;

        public DialogState(Window window) => _window = window;

        public StackPanel RowHost => _rowHost;

        public Control Build()
        {
            var root = new Grid();
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

            var bar = new ChromeBar { ShowMaximize = false };
            root.Children.Add(bar);

            var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
            Grid.SetRow(body, 1);
            root.Children.Add(body);

            _scroll.Content = _rowHost;

            body.Children.Add(new Border
            {
                Background = ThemeLookup.Brush("BgInsetBrush"),
                BorderBrush = ThemeLookup.Brush("LineBrush"),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 6, 10, 6),
                Child = _scroll,
            });

            var buttons = new Grid { Margin = new Thickness(0, 14, 0, 0) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            _addButton.Click += (_, _) => ToggleCapture();
            buttons.Children.Add(_addButton);

            var done = new Button
            {
                Classes = { "primary" },
                Content = Loc.T("完成"),
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            AutomationProperties.SetName(done, Loc.T("完成"));
            done.Click += (_, _) => _window.Close();
            Grid.SetColumn(done, 1);
            buttons.Children.Add(done);

            body.Children.Add(buttons);
            return root;
        }

        public void FocusAddButton() => _addButton.Focus();

        /// <summary>按草稿重画列表。内置用浅色,自定义用正常色并带删除按钮。</summary>
        public void Render(bool scrollToEnd = false)
        {
            _custom = [.. RemoteKeys.Custom];

            _rowHost.Children.Clear();

            foreach (var command in RemoteKeys.Builtins)
                _rowHost.Children.Add(BuildRow(command.Label, null));

            if (_custom.Count > 0)
            {
                _rowHost.Children.Add(new Border
                {
                    BorderBrush = ThemeLookup.Brush("LineBrush"),
                    BorderThickness = new Thickness(0, 1, 0, 0),
                    Margin = new Thickness(0, 4, 0, 4),
                });

                foreach (var command in _custom)
                {
                    var captured = command;
                    _rowHost.Children.Add(BuildRow(command.Label, () => Remove(captured)));
                }
            }
            else
            {
                var empty = ViewText.Plain(Loc.T("还没有自定义组合键"), 11.5, "TextFaintBrush");
                empty.Margin = new Thickness(2, 4, 0, 4);
                _rowHost.Children.Add(empty);
            }

            // 到上限就不再让点「添加」,免得点了没反应。
            _addButton.IsEnabled = _custom.Count < RemoteKeyStore.MaxEntries;

            if (scrollToEnd)
            {
                // 版面还没量出来,等这一轮布局过了再滚到底。
                Dispatcher.UIThread.Post(
                    () => _scroll.Offset = new Vector(0, _scroll.Extent.Height),
                    DispatcherPriority.Background);
            }
        }

        private Control BuildRow(string label, Action? remove)
        {
            var row = new Grid { Margin = new Thickness(0, 1, 0, 1) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var text = ViewText.Plain(label, 12, remove is null ? "TextFaintBrush" : "TextBrush");
            text.VerticalAlignment = VerticalAlignment.Center;
            AutomationProperties.SetName(text, label);
            row.Children.Add(text);

            if (remove is not null)
            {
                var button = new Button
                {
                    Classes = { "rowAction" },
                    Content = "×",
                    FontSize = 11,
                    Width = 22,
                    Height = 22,
                    Padding = new Thickness(0),
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center,
                };
                AutomationProperties.SetName(button, Loc.T("删除 ") + label);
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
            Render(scrollToEnd);
        }

        private void ToggleCapture()
        {
            if (_capturing)
            {
                CancelCapture();
                return;
            }

            _capturing = true;
            _addButton.Content = Loc.T("按下组合键，Esc 取消");
            _addButton.Foreground = ThemeLookup.Brush("AccentBrush");
            _addButton.Focus();
        }

        private void CancelCapture()
        {
            _capturing = false;
            _addButton.Content = Loc.T("添加组合键");
            // 清掉本地值,前景色回到 dialog 样式给的 TextBrush。
            _addButton.ClearValue(TemplatedControl.ForegroundProperty);
        }

        public void OnKeyDown(object? sender, KeyEventArgs e)
        {
            if (!_capturing)
            {
                if (e.Key == Key.Escape)
                {
                    e.Handled = true;
                    _window.Close();
                }

                return;
            }

            e.Handled = true;

            if (e.Key == Key.Escape && e.KeyModifiers == KeyModifiers.None)
            {
                CancelCapture();
                return;
            }

            // 纯修饰键只是在攒组合,还没到主键 —— 继续等,不要把它当一条录下来。
            // (单按 Win 这条内置目录里已经有了,不需要在这里绕一遍。)
            if (IsModifier(e.Key))
                return;

            var command = RemoteKeys.FromKey(e.Key, e.KeyModifiers);
            if (command is null)
                return;

            CancelCapture();

            // 已经有一条一模一样的(内置或自定义),不重复添加。
            if (RemoteKeys.All.Any(c => SameKeys(c.Keysyms, command.Keysyms)))
                return;

            _custom.Add(command);
            Commit(scrollToEnd: true);
        }

        private static bool IsModifier(Key key) => key is
            Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin;

        private static bool SameKeys(IReadOnlyList<int> a, IReadOnlyList<int> b) =>
            a.Count == b.Count && a.SequenceEqual(b);
    }
}
