using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Sessions;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk;

public partial class MainWindow
{
    /// <summary>
    /// 工具栏:一排纯图标的高频动作。未迁移的动作先禁用,后续块逐块启用。
    /// </summary>
    private void BuildToolBar()
    {
        ToolBarHost.Children.Clear();

        // 左栏开关常驻工具栏:整栏收起后,这是唯一的展开入口。
        _leftPaneToggle = AddToolButton("IconSidebar", Loc.T("左栏"), ToggleLeftColumn);
        AddToolSeparator();

        AddToolButton("IconLink", Loc.T("连接"), ConnectManual, dropdown: true);
        AddToolButton("IconPlus", Loc.T("新建主机"), NewHost);
        AddToolButton("IconTalosLink", Loc.T("远程协助"), OpenTalosLinkSession);

        AddToolSeparator();

        AddToolButton("IconUnlink", Loc.T("断开"), DisconnectActiveTab);
        AddToolButton("IconSplitH", Loc.T("左右分屏"), () => SplitWorkspace(GroupDirection.Horizontal));
        AddToolButton("IconSplitV", Loc.T("上下分屏"), OnSplitVertical);

        _remoteKeysButton = AddRemoteKeysButton();
        RefreshRemoteKeysButton();

        AddToolSeparator();

        _sftpButton = AddToolButton("IconSftp", Loc.T("文件传输"), () => ShowTool(ToolKind.Sftp));
        AddToolButton("IconFolder", Loc.T("会话文件面板"), ToggleActiveFilePane);
        _agentToolButton = AddToolButton("IconAgent", Loc.T("小塔"), ToggleAgent);
        AddToolButton("IconSliders", Loc.T("设置"), OpenSettingsDialog);
    }

    /// <summary>
    /// 加一个工具栏图标按钮。action 为空表示动作尚未迁移,按钮保持禁用。
    /// dropdown 为真时右侧带一个小下箭头、按钮加宽。
    /// </summary>
    private Button AddToolButton(string iconKey, string label, Action? action, bool dropdown = false)
    {
        var button = new Button { Classes = { "toolbarIcon" } };
        if (dropdown)
            button.Width = 30;

        ToolTip.SetTip(button, label);
        AutomationProperties.SetName(button, label);

        var icon = MakeToolIcon(button, iconKey, 12);

        if (!dropdown)
        {
            button.Content = icon;
        }
        else
        {
            var chevron = MakeToolIcon(button, "IconChevronDown", 7);
            chevron.Margin = new Thickness(1, 1, 0, 0);

            var content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };
            content.Children.Add(icon);
            content.Children.Add(chevron);
            button.Content = content;
        }

        if (action is not null)
        {
            button.Click += (_, _) => action();
        }
        else
        {
            button.IsEnabled = false;
        }

        ToolBarHost.Children.Add(button);
        return button;
    }

    private Path MakeToolIcon(Button owner, string iconKey, double size)
    {
        var icon = new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = size,
            Height = size,
            // Path 的 Fill 默认是黑色,封闭几何不置空就会被填成黑块。
            Fill = Brushes.Transparent,
            Data = (Geometry)this.FindResource(iconKey)!,
        };
        icon.Bind(Shape.StrokeProperty, new Binding(nameof(Foreground)) { Source = owner });
        return icon;
    }

    private void AddToolSeparator()
    {
        ToolBarHost.Children.Add(new Border
        {
            Classes = { "toolDivider" },
            Margin = new Thickness(6, 0, 6, 0),
            Height = 12,
            VerticalAlignment = VerticalAlignment.Center,
        });
    }

    /// <summary>工具栏「远程按键」下拉:键盘图标 + 小箭头。点开先选目标会话,再选组合键。</summary>
    private Button AddRemoteKeysButton()
    {
        var button = new Button
        {
            Classes = { "toolbarIcon" },
            Width = 28,
        };
        ToolTip.SetTip(button, Loc.T("远程按键"));

        var keyboard = MakeToolIcon(button, "IconCad", 11);

        var chevron = MakeToolIcon(button, "IconChevronDown", 6);
        chevron.Margin = new Thickness(1, 1, 0, 0);

        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(keyboard);
        content.Children.Add(chevron);
        button.Content = content;

        button.Click += (_, _) => ShowRemoteKeysMenu(button);

        ToolBarHost.Children.Add(button);
        return button;
    }
}

