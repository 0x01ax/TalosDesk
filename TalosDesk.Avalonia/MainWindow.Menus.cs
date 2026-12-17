using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Sessions;
using TalosDesk.Theming;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk;

public partial class MainWindow
{
    private sealed record MenuEntry(
        string Header,
        Action? Action = null,
        bool IsCheckable = false,
        bool IsChecked = false,
        string? Hint = null,
        bool IsEnabled = true);

    private sealed record TopMenu(string Header, IReadOnlyList<MenuEntry> Entries);

    private Popup? _menuPopup;
    private Button? _menuOpenButton;
    private Button? _menuClosedButton;
    private DateTime _menuClosedAt;

    /// <summary>
    /// 造出整条菜单栏。菜单内容会变(主题切换/助手开关),所以每次全量重建。
    /// 尚未迁移的入口一律禁用,不留点了没反应的菜单项。
    /// </summary>
    private void BuildMenuBar()
    {
        CloseMenu();

        var currentTheme = ThemeController.Current?.Id ?? AppPreferences.Instance.Theme;
        var themeEntries = ThemePalette.All
            .Select(p => new MenuEntry(Loc.T("主题: ") + Loc.T(p.Name), IsCheckable: true, IsChecked: p.Id == currentTheme,
                Action: () => SwitchTheme(p.Id)))
            .ToArray();

        var menus = new List<TopMenu>
        {
            new(Loc.T("文件"), new MenuEntry[]
            {
                new(Loc.T("新建主机…"), Action: NewHost),
                new(Loc.T("导入主机…"), Action: ImportHosts),
                new(""),
                new(Loc.T("分离当前会话到独立窗口"), Action: DetachActiveTab),
                new(Loc.T("关闭当前标签"), Action: CloseActiveTab),
                new(""),
                new(Loc.T("退出"), Action: Quit),
            }),
            new(Loc.T("编辑"), new MenuEntry[]
            {
                new(Loc.T("复制"), Hint: "Ctrl+Shift+C", Action: CopyFromTerminal),
                new(Loc.T("粘贴"), Hint: "Ctrl+Shift+V", Action: PasteToTerminal),
                new(""),
                new(Loc.T("在终端里查找"), Hint: "Ctrl+F", Action: FindInTerminal),
            }),
            new(Loc.T("查看"), new MenuEntry[]
            {
                new(Loc.T("收起/展开左栏"), Action: ToggleLeftColumn),
                new(""),
                new(Loc.T("显示菜单栏"), IsCheckable: true, IsChecked: _menuBarVisible, Action: ToggleMenuBar),
                new(Loc.T("显示工具栏"), IsCheckable: true, IsChecked: _toolBarVisible, Action: ToggleToolBar),
                new(""),
            }.Concat(themeEntries).ToArray()),
            new(Loc.T("工具"), ToolCatalog.All
                .Select(t => new MenuEntry(t.DisplayLabel, Action: () => ShowTool(t.Kind)))
                .Append(new MenuEntry(Loc.T("知识库…"), Action: OpenKnowledgeWindow))
                .ToArray()),
            new(Loc.T("标签页"), new MenuEntry[]
            {
                new(Loc.T("下一个标签"), Hint: "Ctrl+Tab", Action: () => CycleTab(1)),
                new(Loc.T("上一个标签"), Hint: "Ctrl+Shift+Tab", Action: () => CycleTab(-1)),
                new(Loc.T("重新连接断开的会话"), Hint: "Ctrl+Shift+R", Action: ReconnectActivePane),
                new(""),
                new(Loc.T("左右分屏"), Hint: "Alt+Shift+D", Action: () => SplitWorkspace(GroupDirection.Horizontal)),
                new(Loc.T("上下分屏"), Hint: "Alt+Shift+V", Action: OnSplitVertical),
                new(Loc.T("关闭分屏"), Hint: "Alt+Shift+W", Action: CloseActiveGroup),
                new(""),
                new(Loc.T("关闭当前标签"), Action: CloseActiveTab),
                new(Loc.T("关闭其他标签"), Action: CloseOtherTabs),
                new(Loc.T("关闭全部标签"), Action: CloseAllTabsInWindow),
            }),
            new(Loc.T("窗口"), new MenuEntry[]
            {
                new(Loc.T("最小化"), Action: () => WindowState = WindowState.Minimized),
                new(Loc.T("最大化 / 还原"), Action: ToggleMaximize),
                new(""),
                new(Loc.T("收回当前会话到主窗口"), Action: ReattachActiveTab),
                new(Loc.T("小塔"), IsCheckable: true, IsChecked: _agentOpen || _agentWindow is not null, Action: ToggleAgent),
            }),
            new(Loc.T("帮助"), new MenuEntry[]
            {
                new(Loc.T("快捷键一览"), Action: ShowShortcutsDialog),
                new(""),
                new(Loc.T("关于 TalosDesk"), Action: ShowAboutDialog),
            }),
        };

        MenuBarHost.Children.Clear();
        MenuPopupHost.Children.Clear();
        _menuPopup = null;
        _menuOpenButton = null;
        _menuClosedButton = null;

        foreach (var menu in menus)
        {
            var button = new Button
            {
                Classes = { "menuBarItem" },
                Content = new TextBlock
                {
                    Text = menu.Header,
                    FontSize = 10.5,
                    FontWeight = FontWeight.Medium,
                },
                Tag = "closed",
            };
            button.Click += (_, _) => ToggleMenu(button, menu);
            MenuBarHost.Children.Add(button);
        }
    }

    /// <summary>点一级项:开着的就关掉,关着的就弹出来。</summary>
    private void ToggleMenu(Button button, TopMenu menu)
    {
        if (_menuPopup is not null && ReferenceEquals(_menuOpenButton, button))
        {
            CloseMenu();
            return;
        }

        // light-dismiss 先关掉原来的菜单,紧接着的同一次点击才落到按钮上:
        // 刚被点关闭的按钮短时间内不再重开,避免「点一下关了又马上开」。
        if (ReferenceEquals(_menuClosedButton, button)
            && (DateTime.UtcNow - _menuClosedAt).TotalMilliseconds < 250)
        {
            _menuClosedButton = null;
            return;
        }

        CloseMenu();
        OpenMenu(button, menu);
    }

    private void OpenMenu(Button button, TopMenu menu)
    {
        CloseMenu();
        button.Tag = "open";

        var popup = new Popup
        {
            Child = BuildMenuPanel(menu),
            PlacementTarget = button,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            // 面板外面留了一圈给阴影的透明边,往左上偏回去让菜单贴着按钮下方。
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_menuPopup, popup))
                return;

            _menuPopup = null;
            _menuOpenButton = null;
            _menuClosedButton = button;
            _menuClosedAt = DateTime.UtcNow;
            button.Tag = "closed";
            MenuPopupHost.Children.Remove(popup);
        };

        _menuPopup = popup;
        _menuOpenButton = button;
        MenuPopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    private void CloseMenu()
    {
        var popup = _menuPopup;
        var button = _menuOpenButton;
        _menuPopup = null;
        _menuOpenButton = null;
        _menuClosedButton = null;

        if (button is not null)
            button.Tag = "closed";

        if (popup is not null)
        {
            popup.IsOpen = false;
            MenuPopupHost.Children.Remove(popup);
        }
    }

    /// <summary>造出下拉面板:一块圆角描边的底,里面一行行菜单项。</summary>
    private Border BuildMenuPanel(TopMenu menu)
    {
        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };

        foreach (var entry in menu.Entries)
        {
            if (entry.Header.Length == 0)
            {
                stack.Children.Add(new Border { Classes = { "menuSeparator" } });
                continue;
            }

            stack.Children.Add(BuildMenuEntryButton(entry));
        }

        var panel = new Border
        {
            Classes = { "menuPopup" },
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = stack,
            },
        };

        // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
        return new Border
        {
            Background = Brushes.Transparent,
            Padding = new Thickness(12),
            Child = panel,
        };
    }

    /// <summary>一个菜单项:左侧勾选位 + 文字 + 右侧快捷键提示。</summary>
    private Button BuildMenuEntryButton(MenuEntry entry)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // 勾选框:勾选项才有。没勾的位置留空,免得文字左边缘忽左忽右。
        if (entry.IsCheckable)
        {
            var tick = new Path
            {
                Classes = { "menuCheck" },
                Data = (Geometry)this.FindResource("IconCheck")!,
                Fill = Brushes.Transparent,
                IsVisible = entry.IsChecked,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(tick, 0);
            grid.Children.Add(tick);
        }

        var text = new TextBlock
        {
            Text = entry.Header,
            FontSize = 10.5,
            Classes = { "menuText" },
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        if (!string.IsNullOrEmpty(entry.Hint))
        {
            var hint = new TextBlock
            {
                Text = entry.Hint,
                Classes = { "menuHint" },
            };
            Grid.SetColumn(hint, 2);
            grid.Children.Add(hint);
        }

        var button = new Button
        {
            Classes = { "menuEntry" },
            IsEnabled = entry.IsEnabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 1),
            Content = grid,
        };
        button.Click += (_, _) =>
        {
            CloseMenu();
            entry.Action?.Invoke();
        };
        return button;
    }
}
