using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using Path = System.Windows.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>主机的三种看法。</summary>
public enum HostViewMode
{
    Grid,
    List,
    Tree,
}

public enum HostSort
{
    Name,
    Recent,
    Group,
}

public partial class VaultView
{
    // ---- 主机页 ----

    private void RenderHostsPage()
    {
        PageHost.Children.Clear();

        var devices = FilteredSorted().ToList();
        if (devices.Count == 0)
        {
            RenderEmptyHosts();
            return;
        }

        switch (_hostView)
        {
            case HostViewMode.Grid:
                PageHost.Children.Add(BuildHostGrid(devices));
                break;
            case HostViewMode.List:
                PageHost.Children.Add(BuildHostList(devices));
                break;
            case HostViewMode.Tree:
                PageHost.Children.Add(BuildHostTree(devices));
                break;
        }
    }

    private void RenderEmptyHosts()
    {
        var hasAny = DeviceStore.Instance.Devices.Count > 0;

        // 空态不做成一张大卡片:居中一列,图形 + 一句话 + 两个出口。
        // 卡片会把视线困在左上角,空页面本来就没内容,再给个框显得空荡。
        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 52, 0, 0),
            MaxWidth = 420,
        };

        var glyph = new Path
        {
            Data = (Geometry)FindResource("IconHosts"),
            Width = 34,
            Height = 34,
            Stretch = Stretch.Uniform,
            StrokeThickness = 1.1,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        glyph.SetResourceReference(Shape.StrokeProperty, "LineStrongBrush");

        var head = new TextBlock
        {
            Text = hasAny ? "没有匹配的主机" : "还没有主机",
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 0),
        };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var hint = new TextBlock
        {
            Text = hasAny
                ? "换个关键词,或者清空搜索框。"
                : "主机就是一台可 SSH 登录的设备。存下来之后,连它只要双击。",
            FontSize = 11.5,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center,
            LineHeight = 18,
        };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 20, 0, 0),
        };
        actions.Children.Add(BuildPrimaryButton("新建主机", "IconPlus", () => EditHostRequested?.Invoke(null)));
        actions.Children.Add(BuildGhostButton("打开本机 PowerShell", () => LocalShellRequested?.Invoke("powershell")));

        stack.Children.Add(glyph);
        stack.Children.Add(head);
        stack.Children.Add(hint);
        stack.Children.Add(actions);
        PageHost.Children.Add(stack);
    }

    private IEnumerable<DeviceRecord> FilteredSorted()
    {
        IEnumerable<DeviceRecord> query = DeviceStore.Instance.Devices;

        if (!string.IsNullOrEmpty(_hostFilter))
        {
            var filter = _hostFilter;
            query = query.Where(d =>
                Contains(d.Name) || Contains(d.Host) || Contains(d.User) ||
                Contains(d.Group) || Contains(d.Note));

            bool Contains(string? value) =>
                !string.IsNullOrEmpty(value) &&
                value.Contains(filter, StringComparison.CurrentCultureIgnoreCase);
        }

        return _hostSort switch
        {
            HostSort.Recent => query
                .OrderByDescending(d => d.LastConnectedAt ?? DateTime.MinValue)
                .ThenBy(DisplayName, StringComparer.CurrentCulture),
            HostSort.Group => query
                .OrderBy(d => string.IsNullOrWhiteSpace(d.Group) ? 1 : 0)
                .ThenBy(d => d.Group, StringComparer.CurrentCulture)
                .ThenBy(DisplayName, StringComparer.CurrentCulture),
            _ => query.OrderBy(DisplayName, StringComparer.CurrentCulture),
        };
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    // ---- 网格 ----

    private FrameworkElement BuildHostGrid(IReadOnlyList<DeviceRecord> devices)
    {
        var wrap = new WrapPanel { Orientation = Orientation.Horizontal };
        foreach (var device in devices)
            wrap.Children.Add(BuildHostCard(device));
        return wrap;
    }

    private FrameworkElement BuildHostCard(DeviceRecord device)
    {
        var card = new Border
        {
            Style = (Style)FindResource("HostCard"),
            Tag = device,
        };

        bool connected = device.LastConnectedAt is not null;

        // 状态点放在名字右上角:一眼能看出这台机器最近有没有连过。
        var dot = new Ellipse { Style = (Style)FindResource("StatusDot"), Margin = new Thickness(8, 4, 0, 0) };
        dot.SetResourceReference(Shape.FillProperty, connected ? "OkBrush" : "LineStrongBrush");

        var name = new TextBlock
        {
            Text = DisplayName(device),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 132,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        // 【给主机名一个稳定的 UIA 标识】
        //
        // 主机的过滤有两条路:左树上的搜索框,和主机页工具栏上的回显条。
        // 两条路必须指向同一批主机 —— 但「主机页跟着过滤了没有」
        // 光看界面不好判,尤其在两屏布局下。
        // 打个 AutomationId,自动化脚本就能数「主机页现在列了几台」,
        // 跟过滤前比一下就清楚了。
        AutomationProperties.SetAutomationId(name, "HostName:" + DisplayName(device));

        // 非 SSH 的卡片把协议写在分组后面,一眼能区分这台是 telnet 还是 console。
        var groupText = string.IsNullOrWhiteSpace(device.Group) ? "未分组" : device.Group;
        if (device.Protocol != HostProtocol.Ssh)
            groupText += $" · {device.ProtocolName}";

        var group = new TextBlock { Text = groupText, FontSize = 10.5 };
        group.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(name);
        titleStack.Children.Add(group);

        var titleRow = new Grid();
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        titleRow.Children.Add(titleStack);
        Grid.SetColumn(dot, 1);
        titleRow.Children.Add(dot);

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(BuildAvatar(device));
        titleRow.Margin = new Thickness(10, 0, 0, 0);
        Grid.SetColumn(titleRow, 1);
        head.Children.Add(titleRow);

        // 地址用等宽字:多张卡片摆在一起时,IP 的位数能上下对齐。
        var target = new TextBlock
        {
            Text = $"{device.Target}:{device.Port}",
            FontSize = 11,
            Margin = new Thickness(0, 11, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        target.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        target.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var foot = new TextBlock
        {
            Text = device.LastConnectedAt is { } time ? $"最近连接 {Humanize(time)}" : "还没连过",
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        foot.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var arrow = new Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Data = (Geometry)FindResource("IconArrowRight"),
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        arrow.SetResourceReference(Shape.StrokeProperty, "TextFaintBrush");

        var footRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footRow.Children.Add(foot);
        Grid.SetColumn(arrow, 1);
        footRow.Children.Add(arrow);

        var stack = new StackPanel();
        stack.Children.Add(head);
        stack.Children.Add(target);
        stack.Children.Add(footRow);
        card.Child = stack;

        card.MouseLeftButtonUp += (_, e) =>
        {
            if (e.ClickCount >= 2)
                ConnectRequested?.Invoke(device);
            else
                ShowHostDetails(device);
            e.Handled = true;
        };
        card.ContextMenu = BuildHostMenu(device);
        return card;
    }

    private FrameworkElement BuildAvatar(DeviceRecord device)
    {
        var box = new Border { Style = (Style)FindResource("AvatarBox") };
        var text = new TextBlock { Text = device.Initial, Style = (Style)FindResource("AvatarText") };
        box.Child = text;
        return box;
    }

    private ContextMenu BuildHostMenu(DeviceRecord device)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };
        menu.Items.Add(BuildMenuItem("连接", () => ConnectRequested?.Invoke(device)));
        menu.Items.Add(BuildMenuItem("编辑", () => EditHostRequested?.Invoke(device)));
        menu.Items.Add(BuildMenuItem("新建终端会话", () =>
        {
            DeviceStore.Instance.Touch(device);
            ConnectRequested?.Invoke(device);
        }));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuItem("删除", () => DeleteHost(device)));
        return menu;
    }

    private void DeleteHost(DeviceRecord device)
    {
        var answer = MessageBox.Show(
            Window.GetWindow(this)!, $"删除主机「{DisplayName(device)}」?", "删除主机",
            MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        DeviceStore.Instance.Remove(device);
        if (ReferenceEquals(_selectedHost, device))
            CloseAside();
        ReloadHosts();
    }

    // ---- 列表 ----

    private FrameworkElement BuildHostList(IReadOnlyList<DeviceRecord> devices)
    {
        var stack = new StackPanel();
        foreach (var device in devices)
            stack.Children.Add(BuildHostRow(device));
        return stack;
    }

    private FrameworkElement BuildHostRow(DeviceRecord device)
    {
        var name = new TextBlock
        {
            Text = DisplayName(device),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var target = new TextBlock
        {
            Text = $"{device.Target}:{device.Port}",
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
        };
        target.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        target.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var titleStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(name);
        titleStack.Children.Add(target);

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(140) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = BuildAvatar(device);
        avatar.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(avatar);

        Grid.SetColumn(titleStack, 1);
        grid.Children.Add(titleStack);

        var rowGroup = string.IsNullOrWhiteSpace(device.Group) ? "未分组" : device.Group;
        if (device.Protocol != HostProtocol.Ssh)
            rowGroup += $" · {device.ProtocolName}";

        var groupText = new TextBlock
        {
            Text = rowGroup,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        groupText.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        Grid.SetColumn(groupText, 2);
        grid.Children.Add(groupText);

        var recent = new TextBlock
        {
            Text = device.LastConnectedAt is { } time ? Humanize(time) : "—",
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        recent.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        Grid.SetColumn(recent, 3);
        grid.Children.Add(recent);

        var connect = new Button
        {
            Style = (Style)FindResource("FlatButton"),
            Content = new TextBlock { Text = "连接", FontSize = 11.5 },
            Padding = new Thickness(10, 4, 10, 4),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ((TextBlock)connect.Content).SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        connect.Click += (_, e) =>
        {
            e.Handled = true;
            ConnectRequested?.Invoke(device);
        };
        Grid.SetColumn(connect, 4);
        grid.Children.Add(connect);

        var row = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 6),
            Child = grid,
            Cursor = Cursors.Hand,
        };
        row.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        // 列表行的悬停反馈:底色上提一档,不动描边(行多时描边一涌会显脏)。
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "Surface2Brush");
        row.MouseLeave += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");

        row.MouseLeftButtonUp += (_, _) => ShowHostDetails(device);
        row.ContextMenu = BuildHostMenu(device);
        return row;
    }

    // ---- 树形 ----

    private FrameworkElement BuildHostTree(IReadOnlyList<DeviceRecord> devices)
    {
        var stack = new StackPanel();

        foreach (var group in devices.GroupBy(d => string.IsNullOrWhiteSpace(d.Group) ? "未分组" : d.Group))
        {
            var items = new StackPanel { Margin = new Thickness(14, 2, 0, 6) };
            foreach (var device in group.OrderBy(DisplayName, StringComparer.CurrentCulture))
                items.Children.Add(BuildHostRow(device));

            var header = new Button
            {
                Style = (Style)FindResource("SidebarItem"),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = group.Key,
                            FontSize = 12,
                            FontWeight = FontWeights.SemiBold,
                            Margin = new Thickness(0, 0, 8, 0),
                        },
                        new TextBlock { Text = group.Count().ToString(), FontSize = 11 },
                    },
                },
            };
            foreach (var child in ((StackPanel)header.Content).Children)
                if (child is TextBlock text)
                    text.SetResourceReference(TextBlock.ForegroundProperty,
                        text.FontWeight == FontWeights.SemiBold ? "TextBrush" : "TextFaintBrush");

            header.Click += (_, _) => items.Visibility = items.Visibility == Visibility.Visible
                ? Visibility.Collapsed
                : Visibility.Visible;

            stack.Children.Add(header);
            stack.Children.Add(items);
        }

        return stack;
    }

    // ---- 详情面板 ----

    private void ShowHostDetails(DeviceRecord device)
    {
        _selectedHost = device;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // header:头像 + 名字 + 状态 + 地址,把「这是哪台机器、连过没有」先说清楚。
        var title = new TextBlock
        {
            Text = DisplayName(device),
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var statusDot = new Ellipse { Style = (Style)FindResource("StatusDot") };
        statusDot.SetResourceReference(Shape.FillProperty,
            device.LastConnectedAt is not null ? "OkBrush" : "LineStrongBrush");

        var statusText = new TextBlock
        {
            Text = device.LastConnectedAt is not null ? "连接过" : "还没连过",
            FontSize = 10.5,
            Margin = new Thickness(5, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        statusText.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var statusRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 3, 0, 0) };
        statusRow.Children.Add(statusDot);
        statusRow.Children.Add(statusText);

        var titleStack = new StackPanel { Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        titleStack.Children.Add(title);
        titleStack.Children.Add(statusRow);

        var close = new Button
        {
            Style = (Style)FindResource("ChromeButton"),
            Content = new TextBlock { Text = "×", FontSize = 15 },
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        ((TextBlock)close.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        close.Click += (_, _) => CloseAside();

        var avatar = BuildAvatar(device);
        avatar.Width = 34;
        avatar.Height = 34;

        var headGrid = new Grid { Margin = new Thickness(16, 15, 8, 0) };
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.Children.Add(avatar);
        Grid.SetColumn(titleStack, 1);
        headGrid.Children.Add(titleStack);
        Grid.SetColumn(close, 2);
        headGrid.Children.Add(close);

        var address = new TextBlock
        {
            Text = $"{device.Target}:{device.Port}",
            FontSize = 11,
            Margin = new Thickness(16, 10, 16, 14),
        };
        address.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        address.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var headerPanel = new StackPanel();
        headerPanel.Children.Add(headGrid);
        headerPanel.Children.Add(address);

        var headerBorder = new Border
        {
            BorderBrush = (Brush)FindResource("LineBrush"),
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = headerPanel,
        };
        root.Children.Add(headerBorder);

        // content:字段分三组,不是一根到底的键值列表。
        var content = new StackPanel { Margin = new Thickness(16, 4, 16, 16) };

        content.Children.Add(GroupLabel("连接"));
        content.Children.Add(BuildField("协议", device.ProtocolName));

        // 挂了代理档才单独占一行:直连是默认,不必每台都提醒一遍。
        if (device.Protocol == HostProtocol.Ssh && ProxyStore.Instance.Find(device.ProxyId) is { } route)
            content.Children.Add(BuildField("连路", $"经{route.KindName} {route.Endpoint}"));

        content.Children.Add(BuildField("主机", device.Host, mono: true));
        content.Children.Add(device.Protocol == HostProtocol.Serial
            ? BuildField("波特率", device.BaudRate.ToString(), mono: true)
            : BuildField("端口", device.Port.ToString(), mono: true));
        content.Children.Add(BuildField("用户", string.IsNullOrWhiteSpace(device.User) ? "—" : device.User, mono: true));
        content.Children.Add(BuildField("分组", string.IsNullOrWhiteSpace(device.Group) ? "未分组" : device.Group));

        content.Children.Add(GroupLabel("记录"));
        content.Children.Add(BuildField("最近连接", device.LastConnectedAt is { } time ? Humanize(time) : "还没连过"));
        content.Children.Add(BuildField("口令", device.PasswordCipher is null ? "未保存" : "已保存(DPAPI)"));

        if (!string.IsNullOrWhiteSpace(device.Note))
            content.Children.Add(BuildField("备注", device.Note));

        content.Children.Add(GroupLabel("安全"));
        content.Children.Add(BuildField("校验指纹", device.VerifyHostKey ? "开" : "关"));

        // 密钥只对 SSH 有意义。登记过的显示名字,没登记的退回文件名 —— 两者都比裸路径好认。
        if (device.Protocol == HostProtocol.Ssh)
        {
            var keyText = string.IsNullOrWhiteSpace(device.KeyPath)
                ? "—"
                : KeyStore.Instance.FindByPath(device.KeyPath)?.DisplayName
                  ?? System.IO.Path.GetFileName(device.KeyPath);
            content.Children.Add(BuildField("密钥", keyText, mono: true));
        }

        // known_hosts 里存的就是 "SHA256:..." 全称(和 OpenSSH 的显示一致),别再拼一遍。
        var fingerprint = KnownHosts.Get(device.Host, device.Port);
        var shown = fingerprint switch
        {
            null or "" => "—",
            _ => fingerprint.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) ? fingerprint : $"SHA256:{fingerprint}",
        };
        content.Children.Add(BuildField("指纹", shown, mono: true));

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Content = content,
        };
        root.Children.Add(scroll);
        Grid.SetRow(scroll, 1);

        // footer:删除留在左边,主操作靠右。
        var delete = BuildGhostButton("删除", () => DeleteHost(device));
        delete.SetResourceReference(Control.ForegroundProperty, "DangerBrush");

        var footerRight = new StackPanel { Orientation = Orientation.Horizontal };
        footerRight.Children.Add(BuildGhostButton("编辑", () => EditHostRequested?.Invoke(device)));
        footerRight.Children.Add(BuildPrimaryButton("连接", "IconBolt", () => ConnectRequested?.Invoke(device)));

        var footer = new Grid { Margin = new Thickness(16, 10, 16, 14) };
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        footer.Children.Add(delete);
        Grid.SetColumn(footerRight, 1);
        footer.Children.Add(footerRight);
        root.Children.Add(footer);
        Grid.SetRow(footer, 2);

        AsideHost.Child = root;
        AsideHost.Visibility = Visibility.Visible;
    }

    private FrameworkElement BuildField(string label, string value, bool mono = false)
    {
        var labelText = new TextBlock { Text = label, FontSize = 11, Width = 66 };
        labelText.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var valueText = new TextBlock
        {
            Text = value,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
        };
        if (mono)
            valueText.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        valueText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(labelText);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);
        return grid;
    }

    /// <summary>详情面板里的小节标题。分隔靠间距和字色,不加横线。</summary>
    private static TextBlock GroupLabel(string text)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Margin = new Thickness(0, 12, 0, 9),
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        return label;
    }

    private void CloseAside()
    {
        _selectedHost = null;
        AsideHost.Visibility = Visibility.Collapsed;
        AsideHost.Child = null;
    }

    /// <summary>
    /// 详情面板开着时按 Id 从最新清单重刷一遍:编辑保存后 store 里是替换过的新对象,
    /// 旧面板还停在改前的值上。找不到对应记录(被删了)就关掉面板。
    /// </summary>
    private void RefreshAside()
    {
        if (AsideHost.Visibility != Visibility.Visible || _selectedHost is not { } selected)
            return;

        var current = DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == selected.Id);
        if (current is null)
            CloseAside();
        else
            ShowHostDetails(current);
    }

    // ---- 时间 ----

    private static string Humanize(DateTime time)
    {
        var span = DateTime.Now - time;
        if (span < TimeSpan.FromMinutes(1))
            return "刚刚";
        if (span < TimeSpan.FromHours(1))
            return $"{(int)span.TotalMinutes} 分钟前";
        if (span < TimeSpan.FromDays(1))
            return $"{(int)span.TotalHours} 小时前";
        if (span < TimeSpan.FromDays(7))
            return $"{(int)span.TotalDays} 天前";
        return time.ToString("MM-dd HH:mm");
    }
}
