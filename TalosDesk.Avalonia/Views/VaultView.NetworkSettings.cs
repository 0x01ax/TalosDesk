using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Sys;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 「网络设置」页:路由管理、本机网卡管理、系统代理管理。
/// 对齐 WPF 壳 Views/VaultView.NetworkSettings.cs。
/// </summary>
public partial class VaultView
{
    private enum NetworkPane
    {
        Routes,
        Adapters,
        Proxy,
    }

    private NetworkPane _networkPane = NetworkPane.Routes;
    private StackPanel? _networkBody;
    private TextBox? _networkFlash;

    // 结果回执只是「看一眼」:亮几秒就自己退场,不长期占着页面。
    private DispatcherTimer? _networkFlashTimer;

    // 最近一次读到的结果。null = 还没读过:画「读取中」并去后台补读。
    private IReadOnlyList<RouteRow>? _routes;
    private IReadOnlyList<AdapterRow>? _adapters;
    private IReadOnlyList<int>? _loopbackPorts;
    private bool _routesLoading;
    private bool _adaptersLoading;
    private bool _portsLoading;

    // 一次只放一个写操作过去。UAC 框还挂着时又点别的按钮,会叠出第二个授权框。
    private bool _networkBusy;

    private void RenderNetworkSettingsPage()
    {
        PageHost.Children.Clear();

        // 分段标签钉在滚动区上方:路由表再长,三个标题也不跟着滚走。
        ShowPageTabs(BuildNetworkTabs());

        _networkFlash = ViewText.Plain("", 11);
        _networkFlash.Margin = new Thickness(2, 0, 0, 8);
        _networkFlash.IsVisible = false;
        PageHost.Children.Add(_networkFlash);

        _networkBody = new StackPanel();
        PageHost.Children.Add(_networkBody);

        RenderNetworkBody();
    }

    /// <summary>丢掉缓存重读一遍。工具栏「刷新」与外部改动之后走这里。</summary>
    private void ReloadNetworkSettings()
    {
        _routes = null;
        _adapters = null;
        _loopbackPorts = null;
        HideNetworkFlash();
        RenderNetworkSettingsPage();
    }

    private StackPanel BuildNetworkTabs()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 2, 0, 8),
        };
        row.Children.Add(NetworkTab(Loc.T("路由"), NetworkPane.Routes));
        row.Children.Add(NetworkTab(Loc.T("网卡"), NetworkPane.Adapters));
        row.Children.Add(NetworkTab(Loc.T("系统代理"), NetworkPane.Proxy));
        return row;
    }

    private Button NetworkTab(string text, NetworkPane pane)
    {
        var button = new Button
        {
            Classes = { "groupTab" },
            Content = text,
            Margin = new Thickness(0, 0, 2, 0),
        };
        if (_networkPane == pane)
            button.Tag = "active";

        AutomationProperties.SetName(button, text);
        button.Click += (_, _) =>
        {
            if (_networkPane == pane)
                return;

            _networkPane = pane;
            RenderNetworkSettingsPage();
        };
        return button;
    }

    private void RenderNetworkBody()
    {
        if (_networkBody is null)
            return;

        _networkBody.Children.Clear();
        switch (_networkPane)
        {
            case NetworkPane.Routes:
                RenderNetworkRoutes();
                break;
            case NetworkPane.Adapters:
                RenderNetworkAdapters();
                break;
            default:
                RenderNetworkProxy();
                break;
        }
    }

    /// <summary>操作结果的一行回显:成功用绿、失败用红、取消授权用中性色。</summary>
    private void CompleteNetworkAction(string success, CommandResult result)
    {
        // 写完一律作废缓存:系统可能只改了一半,重读才是真的。
        _routes = null;
        _adapters = null;

        (string Text, bool? Ok) flash = result.Ok
            ? (success, true)
            : result.Canceled ? (result.Output, null) : (Loc.T("失败:") + result.Summary(), false);

        // 先重画再亮回执:回执不跟着页面走,切标签回来不会再翻出来。
        RenderNetworkSettingsPage();
        ShowNetworkFlash(flash.Text, flash.Ok);
    }

    // ---- 后台读取 ----

    private async Task LoadRoutesAsync()
    {
        if (_routesLoading)
            return;

        _routesLoading = true;
        try
        {
            _routes = await Task.Run(HostNetwork.ReadRoutes);
        }
        catch
        {
            // 读不到就保留「读取中」:这一页不因为一次失败就定死在错误上,切回来会再试。
        }
        finally
        {
            _routesLoading = false;
        }

        if (CurrentSection == VaultSection.NetworkSettings
            && _networkPane == NetworkPane.Routes && _routes is not null)
        {
            RenderNetworkBody();
        }
    }

    private async Task LoadAdaptersAsync()
    {
        if (_adaptersLoading)
            return;

        _adaptersLoading = true;
        try
        {
            _adapters = await Task.Run(HostNetwork.ReadAdapters);
        }
        catch
        {
            // 同上:一次枚举失败不算结论,下次进来再读。
        }
        finally
        {
            _adaptersLoading = false;
        }

        if (CurrentSection == VaultSection.NetworkSettings
            && _networkPane == NetworkPane.Adapters && _adapters is not null)
        {
            RenderNetworkBody();
        }
    }

    private async Task LoadLoopbackPortsAsync()
    {
        if (_portsLoading)
            return;

        _portsLoading = true;
        try
        {
            _loopbackPorts = await Task.Run(HostNetwork.ReadLoopbackPorts);
        }
        catch
        {
            // 同上:一次枚举失败不算结论,下次进来再读。
        }
        finally
        {
            _portsLoading = false;
        }

        if (CurrentSection == VaultSection.NetworkSettings
            && _networkPane == NetworkPane.Proxy && _loopbackPorts is not null)
        {
            RenderNetworkBody();
        }
    }

    // ---- 路由 ----

    private void RenderNetworkRoutes()
    {
        if (_networkBody is null)
            return;

        _networkBody.Children.Add(BuildRouteAddCard());
        _networkBody.Children.Add(BuildRouteTableCard());
    }

    private Control BuildRouteAddCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader(Loc.T("添加路由")));

        // 一行摆完:四格输入 + 保留 + 添加。标签与控件各占一行,
        // 靠 Grid 的行列对齐,不再用「上边距 23」这种一换字号就歪的手法。
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.3, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.7, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var destination = NetworkField(grid, 0, Loc.T("目的网络"), "");
        var mask = NetworkField(grid, 1, Loc.T("掩码"), "255.255.255.0");
        var gateway = NetworkField(grid, 2, Loc.T("网关"), "");
        var metric = NetworkField(grid, 3, Loc.T("跃点数"), "1");

        var persistent = new CheckBox
        {
            Classes = { "checkItem" },
            Content = Loc.T("重启后保留"),
            IsChecked = false,
            Height = 30,
            FontSize = 11,
            Margin = new Thickness(6, 0, 14, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(persistent, Loc.T("重启后保留"));
        Grid.SetColumn(persistent, 4);
        Grid.SetRow(persistent, 1);
        grid.Children.Add(persistent);

        var add = new Button
        {
            Classes = { "accent" },
            Content = Loc.T("添加"),
            Height = 30,
            Padding = new Thickness(16, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(add, Loc.T("添加路由"));
        add.Click += (_, _) => _ = AddRouteFromInputsAsync(destination.Text ?? "", mask.Text ?? "", gateway.Text ?? "",
            metric.Text ?? "", persistent.IsChecked == true);
        Grid.SetColumn(add, 5);
        Grid.SetRow(add, 1);
        grid.Children.Add(add);

        stack.Children.Add(grid);
        stack.Children.Add(FactLine(
            Loc.T("掩码可写 255.255.255.0，也可只写前缀长度 24；勾选「重启后保留」会写进永久路由表。"),
            "TextFaintBrush"));

        return LocalCard(stack);
    }

    private async Task AddRouteFromInputsAsync(string destination, string mask, string gateway, string metricText,
        bool persistent)
    {
        if (!int.TryParse(metricText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var metric))
        {
            ShowNetworkFlash(Loc.T("跃点数要填数字"), false);
            return;
        }

        // 未提权时这里会长开一个 UAC 框,等用户确认;整页在后台等,不卡界面。
        if (_networkBusy)
            return;

        _networkBusy = true;
        try
        {
            var result = await HostNetwork.AddRouteAsync(destination, mask, gateway, metric, persistent);
            CompleteNetworkAction(Loc.T($"已添加路由 {destination.Trim()}"), result);
        }
        finally
        {
            _networkBusy = false;
        }
    }

    private Control BuildRouteTableCard()
    {
        var stack = new StackPanel();
        var all = _routes;
        if (all is null)
        {
            stack.Children.Add(CardHeader(Loc.T("路由表")));
            stack.Children.Add(FactLine(Loc.T("正在读取路由表…"), "TextFaintBrush"));
            _ = LoadRoutesAsync();
            return LocalCard(stack);
        }

        stack.Children.Add(CardHeader(Loc.T("路由表"), all.Count > 0 ? Loc.T($"{all.Count} 条") : null));

        if (all.Count == 0)
        {
            stack.Children.Add(FactLine(Loc.T("读不到路由表"), "TextFaintBrush"));
            return LocalCard(stack);
        }

        stack.Children.Add(RouteHeaderRow());

        // 路由表能长到几十条:给高度上限,超出就在卡内滚动。
        var rows = new StackPanel();
        foreach (var route in all)
            rows.Children.Add(RouteDataRow(route));

        stack.Children.Add(new ScrollViewer
        {
            MaxHeight = 340,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = rows,
        });

        return LocalCard(stack);
    }

    /// <summary>路由表七列:目的 / 掩码 / 网关 / 接口 / 跃点 / 类型 / 操作。</summary>
    private static Grid RouteGrid()
    {
        var grid = new Grid { Margin = new Thickness(0, 3, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(46) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        return grid;
    }

    private static void RouteCell(Grid grid, string text, int column, string brush, double size = 11,
        bool mono = true)
    {
        var block = ViewText.Plain(text, size, brush, mono, wrap: false);
        block.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    private static Grid RouteHeaderRow()
    {
        var grid = RouteGrid();
        grid.Margin = new Thickness(0, 0, 0, 2);
        RouteCell(grid, Loc.T("目的网络"), 0, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, Loc.T("掩码 / 前缀"), 1, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, Loc.T("网关"), 2, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, Loc.T("接口"), 3, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, Loc.T("跃点"), 4, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, Loc.T("类型"), 5, "TextFaintBrush", 10.5, mono: false);
        return grid;
    }

    private Grid RouteDataRow(RouteRow route)
    {
        var grid = RouteGrid();
        RouteCell(grid, route.Destination, 0, "TextBrush");
        RouteCell(grid, route.Mask, 1, "TextDimBrush");
        RouteCell(grid, route.Gateway, 2, route.OnLink ? "TextFaintBrush" : "TextDimBrush");
        RouteCell(grid, route.InterfaceIp.Length > 0 ? route.InterfaceIp : "—", 3, "TextFaintBrush");
        RouteCell(grid, route.Metric.ToString(CultureInfo.InvariantCulture), 4, "TextFaintBrush");

        var kind = route.OnLink ? Loc.T("直连") : route.Persistent ? Loc.T("永久") : Loc.T("活动");
        RouteCell(grid, kind, 5, "TextFaintBrush", 10.5);

        // 直连路由由系统维护,不给删除入口 —— 按钮置灰比删了又蹦回来更诚实。
        // IPv6 路由只读展示,也不给删除入口。
        if (!route.OnLink && !route.Ipv6)
        {
            var remove = new Button
            {
                Classes = { "flat" },
                Content = new TextBlock
                {
                    Text = Loc.T("删除"),
                    FontSize = 11,
                    Foreground = ThemeLookup.Brush("TextDimBrush"),
                },
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            AutomationProperties.SetName(remove, Loc.T($"删除路由 {route.Destination}"));
            remove.Click += (_, _) => _ = DeleteRouteAsync(route);
            Grid.SetColumn(remove, 6);
            grid.Children.Add(remove);
        }

        return grid;
    }

    private async Task DeleteRouteAsync(RouteRow route)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (!await ValueDialog.ConfirmAsync(owner, Loc.T("删除路由"),
                Loc.T($"从路由表删除 {route.Destination} mask {route.Mask} → {route.Gateway}？"), Loc.T("删除")))
        {
            return;
        }

        if (_networkBusy)
            return;

        _networkBusy = true;
        try
        {
            var result = await HostNetwork.DeleteRouteAsync(route);
            CompleteNetworkAction(Loc.T($"已删除路由 {route.Destination}"), result);
        }
        finally
        {
            _networkBusy = false;
        }
    }

    // ---- 网卡 ----

    private void RenderNetworkAdapters()
    {
        if (_networkBody is null)
            return;

        var adapters = _adapters;
        if (adapters is null)
        {
            _networkBody.Children.Add(LocalCard(FactLine(Loc.T("正在读取网卡…"), "TextFaintBrush")));
            _ = LoadAdaptersAsync();
            return;
        }

        if (adapters.Count == 0)
        {
            _networkBody.Children.Add(LocalCard(FactLine(Loc.T("读不到网卡"), "TextFaintBrush")));
            return;
        }

        // 一块网卡一行,同在一张卡里用细线隔开。
        var stack = new StackPanel();
        stack.Children.Add(CardHeader(Loc.T("网卡"), Loc.T($"{adapters.Count} 块")));

        for (var i = 0; i < adapters.Count; i++)
        {
            if (i > 0)
            {
                stack.Children.Add(new Border
                {
                    Height = 1,
                    Margin = new Thickness(0, 11),
                    Background = ThemeLookup.Brush("LineBrush"),
                });
            }

            stack.Children.Add(BuildAdapterRow(adapters[i]));
        }

        _networkBody.Children.Add(LocalCard(stack));
    }

    private Control BuildAdapterRow(AdapterRow adapter)
    {
        var tone = adapter.Up ? "OkBrush" : adapter.AdminEnabled ? "WarnBrush" : "TextFaintBrush";
        var dot = new Ellipse
        {
            Classes = { "statusDot" },
            Margin = new Thickness(0, 6, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
            Fill = ThemeLookup.Brush(tone),
        };

        var name = ViewText.Plain(adapter.Name, 12.5, wrap: false);
        name.FontWeight = FontWeight.SemiBold;

        var state = ViewText.Plain(adapter.StateText, 10.5, tone, wrap: false);
        state.Margin = new Thickness(8, 1, 0, 0);
        state.VerticalAlignment = VerticalAlignment.Center;

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(name);
        nameRow.Children.Add(state);

        var description = ViewText.Plain(adapter.Description, 10.5, "TextFaintBrush", wrap: false);
        description.Margin = new Thickness(0, 3, 0, 0);

        var detail = ViewText.Plain(AdapterDetail(adapter), 10.5, "TextDimBrush", mono: true, wrap: false);
        detail.Margin = new Thickness(0, 5, 0, 0);

        var detail6 = ViewText.Plain(AdapterIpv6Detail(adapter), 10.5, "TextDimBrush", mono: true);
        detail6.Margin = new Thickness(0, 3, 0, 0);

        var sub = ViewText.Plain(AdapterSubLine(adapter), 10.5, "TextFaintBrush", mono: true, wrap: false);
        sub.Margin = new Thickness(0, 3, 0, 0);

        var texts = new StackPanel();
        texts.Children.Add(nameRow);
        texts.Children.Add(description);
        texts.Children.Add(detail);
        texts.Children.Add(detail6);
        texts.Children.Add(sub);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 0, 0, 0),
        };
        buttons.Children.Add(AdapterAction(adapter.AdminEnabled ? Loc.T("禁用") : Loc.T("启用"), adapter.Name,
            adapter.AdminEnabled ? Loc.T("禁用后这块网卡上的连接会立即断开。") : Loc.T("重新启用这块网卡。"),
            adapter.AdminEnabled ? Loc.T("禁用") : Loc.T("启用"),
            async () => await HostNetwork.SetAdapterEnabledAsync(adapter.Name, !adapter.AdminEnabled),
            adapter.AdminEnabled ? Loc.T($"已禁用 {adapter.Name}") : Loc.T($"已启用 {adapter.Name}"),
            confirm: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction("DHCP", adapter.Name, Loc.T("地址与 DNS 都改回自动获取。"), Loc.T("改为自动"),
            async () => await HostNetwork.SetDhcpAsync(adapter.Name), Loc.T($"「{adapter.Name}」已改为自动获取"),
            confirm: true, enabled: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction(Loc.T("静态 IP"), adapter.Name, Loc.T("设置固定地址与网关。"), Loc.T("应用"),
            () => SetAdapterStaticAddress(adapter), Loc.T($"「{adapter.Name}」地址已更新"),
            confirm: false, enabled: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction("DNS", adapter.Name, Loc.T("设置主 / 备用 DNS。"), Loc.T("应用"),
            () => SetAdapterDns(adapter), Loc.T($"「{adapter.Name}」DNS 已更新"),
            confirm: false, enabled: adapter.AdminEnabled));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(dot);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return grid;
    }

    private static string AdapterDetail(AdapterRow adapter)
    {
        var parts = new List<string>
        {
            adapter.Cidr.Length > 0 ? $"IPv4 {adapter.Cidr}" : Loc.T("未配置 IPv4"),
        };
        if (adapter.Gateway.Length > 0)
            parts.Add(Loc.T($"网关 {adapter.Gateway}"));
        if (adapter.Dns.Length > 0)
            parts.Add($"DNS {adapter.Dns}");
        return string.Join(Loc.T(" · "), parts);
    }

    private static string AdapterIpv6Detail(AdapterRow adapter)
    {
        var parts = new List<string>
        {
            adapter.Ipv6.Length > 0 ? $"IPv6 {adapter.Ipv6}" : Loc.T("未配置 IPv6"),
        };
        if (adapter.Ipv6Gateway.Length > 0)
            parts.Add(Loc.T($"网关 {adapter.Ipv6Gateway}"));
        if (adapter.Ipv6Dns.Length > 0)
            parts.Add($"DNS {adapter.Ipv6Dns}");
        return string.Join(Loc.T(" · "), parts);
    }

    private static string AdapterSubLine(AdapterRow adapter)
    {
        var parts = new List<string>();
        if (adapter.Mac.Length > 0)
            parts.Add($"MAC {adapter.Mac}");
        parts.Add(adapter.Dhcp ? Loc.T("DHCP 自动") : Loc.T("静态地址"));
        var speed = SpeedText(adapter.Speed);
        if (speed.Length > 0)
            parts.Add(speed);
        return string.Join(Loc.T(" · "), parts);
    }

    private static string SpeedText(long bitsPerSecond) => bitsPerSecond switch
    {
        <= 0 => "",
        >= 1_000_000_000 => $"{bitsPerSecond / 1_000_000_000.0:0.#} Gbps",
        >= 1_000_000 => $"{bitsPerSecond / 1_000_000.0:0.#} Mbps",
        >= 1_000 => $"{bitsPerSecond / 1_000.0:0.#} Kbps",
        _ => $"{bitsPerSecond} bps",
    };

    /// <summary>
    /// 网卡上的一个操作按钮。confirm=true 时先问一句(禁用、改 DHCP 会改变现有连接),
    /// 结果统一交给 CompleteNetworkAction 回显并重读列表。
    /// </summary>
    private Button AdapterAction(string text, string targetName, string confirmMessage, string confirmText,
        Func<Task<CommandResult?>> action, string success, bool confirm, bool enabled = true)
    {
        var label = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        var button = new Button
        {
            Classes = { "outline" },
            Content = label,
            Height = 24,
            MinHeight = 24,
            Padding = new Thickness(10, 0),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = enabled,
            Opacity = enabled ? 1 : 0.45,
        };
        AutomationProperties.SetName(button, $"{text} {targetName}");

        button.Click += (_, _) => _ = RunAsync();
        return button;

        async Task RunAsync()
        {
            if (confirm)
            {
                var owner = TopLevel.GetTopLevel(this) as Window;
                if (!await ValueDialog.ConfirmAsync(owner, text, confirmMessage, confirmText))
                    return;
            }

            // 等 UAC 的这段时间按钮先按住,免得连点弹出两个授权框。
            if (_networkBusy)
                return;

            _networkBusy = true;
            button.IsEnabled = false;
            try
            {
                if (await action() is { } result)
                    CompleteNetworkAction(success, result);
            }
            finally
            {
                button.IsEnabled = enabled;
                _networkBusy = false;
            }
        }
    }

    private async Task<CommandResult?> SetAdapterStaticAddress(AdapterRow adapter)
    {
        var mask = adapter.Prefix > 0
            && HostNetwork.TryNormalizeMask(adapter.Prefix.ToString(CultureInfo.InvariantCulture), out var normalized)
                ? normalized
                : "255.255.255.0";

        var owner = TopLevel.GetTopLevel(this) as Window;
        var fields = new[]
        {
            new ValueField(Loc.T("IPv4 地址"), adapter.Ipv4, Loc.T("例如 192.168.1.50")),
            new ValueField(Loc.T("掩码"), mask, Loc.T("点分或前缀")),
            new ValueField(Loc.T("默认网关"), adapter.Gateway, Loc.T("留空表示不配网关")),
        };

        var values = await ValueDialog.TryAskAsync(owner, Loc.T($"「{adapter.Name}」静态 IP"),
            Loc.T("设置固定地址与网关。DNS 请在单独的按钮里设置。"), fields, Loc.T("应用"));
        if (values is null)
            return null;

        return await HostNetwork.SetStaticAddressAsync(adapter.Name, values[0], values[1], values[2]);
    }

    private async Task<CommandResult?> SetAdapterDns(AdapterRow adapter)
    {
        var current = adapter.Dns.Length > 0
            ? adapter.Dns.Split(", ", StringSplitOptions.RemoveEmptyEntries)
            : Array.Empty<string>();

        var owner = TopLevel.GetTopLevel(this) as Window;
        var fields = new[]
        {
            new ValueField(Loc.T("主 DNS"), current.Length > 0 ? current[0] : "", Loc.T("例如 223.5.5.5")),
            new ValueField(Loc.T("备用 DNS"), current.Length > 1 ? current[1] : "", Loc.T("可留空")),
        };

        var values = await ValueDialog.TryAskAsync(owner, Loc.T($"「{adapter.Name}」DNS"), Loc.T("留空两个框 = 改回自动获取。"),
            fields, Loc.T("应用"));
        if (values is null)
            return null;

        var servers = values.Where(value => value.Length > 0).ToList();
        return await HostNetwork.SetDnsAsync(adapter.Name, servers);
    }

    // ---- 系统代理 ----

    private void RenderNetworkProxy()
    {
        if (_networkBody is null)
            return;

        // 系统代理就在 HKCU 里,读一次是微秒级,不必绕后台。
        var state = HostNetwork.ReadSystemProxy();
        _networkBody.Children.Add(BuildSystemProxyCard(state));
        _networkBody.Children.Add(BuildProxyInfoCard());
    }

    private Control BuildSystemProxyCard(SystemProxyState state)
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader(Loc.T("系统代理"), state.Enabled ? Loc.T("已启用") : Loc.T("未启用")));

        var toggle = new CheckBox
        {
            Classes = { "checkItem" },
            Content = Loc.T("启用系统代理"),
            IsChecked = state.Enabled,
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 8),
        };
        AutomationProperties.SetName(toggle, Loc.T("启用系统代理"));
        stack.Children.Add(toggle);

        // 服务器与绕过列表按 1:2 分宽:绕过列表天生就长(分号串一串域名)。
        var row = new Grid { Margin = new Thickness(0, 2, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        row.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var server = NetworkField(row, 0, Loc.T("服务器"), state.Server);
        var bypass = NetworkField(row, 1, Loc.T("绕过列表"), state.Bypass, last: true);
        stack.Children.Add(row);
        stack.Children.Add(FactLine(
            Loc.T("服务器可写 127.0.0.1:7890，也可写 http=…;https=… 分协议指定；绕过列表用分号分隔。"),
            "TextFaintBrush"));

        var apply = new Button
        {
            Classes = { "accent" },
            Content = Loc.T("保存并生效"),
            Height = 28,
            Padding = new Thickness(16, 0),
            Margin = new Thickness(0, 2, 8, 0),
        };
        AutomationProperties.SetName(apply, Loc.T("保存系统代理"));
        apply.Click += (_, _) =>
        {
            var enabled = toggle.IsChecked == true;
            var result = HostNetwork.ApplySystemProxy(enabled, server.Text ?? "", bypass.Text ?? "");
            CompleteNetworkAction(result.Ok ? result.Output : "", result);
        };

        var clear = new Button
        {
            Classes = { "outline" },
            Content = Loc.T("关闭并清除"),
            Height = 28,
            Padding = new Thickness(12, 0),
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetName(clear, Loc.T("关闭并清除系统代理"));
        clear.Click += (_, _) => _ = ClearSystemProxyAsync();

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 0),
        };
        actions.Children.Add(apply);
        actions.Children.Add(clear);
        stack.Children.Add(actions);

        stack.Children.Add(FactLine(
#if TALOS_LINUX
            Loc.T("写的是当前用户的系统代理（GNOME gsettings / KDE kioslaverc），保存后立即生效。"),
#else
            Loc.T("写的是当前用户的 WinINET 设置（HKCU），保存后立即通知系统，浏览器等程序无需重启。"),
#endif
            "TextFaintBrush"));

        if (state.PacUrl.Length > 0)
        {
            stack.Children.Add(FactLine(
                Loc.T($"另有自动配置脚本（PAC）：{state.PacUrl}，本页不改动它。"), "TextFaintBrush"));
        }

        return LocalCard(stack);
    }

    private async Task ClearSystemProxyAsync()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (!await ValueDialog.ConfirmAsync(owner, Loc.T("关闭系统代理"),
                Loc.T("关闭当前用户的系统代理,并清掉已保存的服务器与绕过列表。"), Loc.T("关闭")))
        {
            return;
        }

        var result = HostNetwork.ClearSystemProxy();
        CompleteNetworkAction(Loc.T("系统代理已关闭并清除"), result);
    }

    /// <summary>
    /// 只读的那两块合到一张卡里:左列是进程继承来的代理变量,右列是本机回环监听。
    /// </summary>
    private Control BuildProxyInfoCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader(Loc.T("环境变量与本机监听"), Loc.T("只读")));

        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.2, GridUnitType.Star) });

        var env = new StackPanel();
        foreach (var (name, value) in HostNetwork.ReadProxyEnvironment())
        {
            var row = new Grid { Margin = new Thickness(0, 3, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = ViewText.Plain(name, 11, "TextDimBrush", mono: true, wrap: false);
            row.Children.Add(label);

            var text = ViewText.Plain(
                value.Length > 0 ? value : Loc.T("未设置"),
                11, value.Length > 0 ? "TextBrush" : "TextFaintBrush", mono: true, wrap: false);
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            env.Children.Add(row);
        }

        Grid.SetColumn(env, 0);
        grid.Children.Add(env);

        var ports = new StackPanel { Margin = new Thickness(20, 0, 0, 0) };
        var portsCaption = new TextBlock
        {
            Text = Loc.T("本机回环监听"),
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        ports.Children.Add(portsCaption);

        var loopback = _loopbackPorts;
        if (loopback is null)
        {
            ports.Children.Add(FactLine(Loc.T("正在读取…"), "TextFaintBrush"));
            _ = LoadLoopbackPortsAsync();
        }
        else if (loopback.Count == 0)
        {
            ports.Children.Add(FactLine(Loc.T("没有只在本机回环上监听的端口。"), "TextFaintBrush"));
        }
        else
        {
            var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
            foreach (var port in loopback.Take(12))
            {
                var chip = BuildMonoChip($"127.0.0.1:{port}");
                chip.Margin = new Thickness(0, 0, 4, 4);
                chips.Children.Add(chip);
            }
            ports.Children.Add(chips);

            if (loopback.Count > 12)
                ports.Children.Add(FactLine(Loc.T($"另有 {loopback.Count - 12} 个未列出。"), "TextFaintBrush"));
        }

        Grid.SetColumn(ports, 1);
        grid.Children.Add(ports);
        stack.Children.Add(grid);

        stack.Children.Add(FactLine(
            Loc.T("代理变量在应用启动时从父进程继承，改了要重启应用才生效，因此这里只展示；") +
            Loc.T("回环监听常见于本地代理、DNS 与开发服务。"),
            "TextFaintBrush"));
        return LocalCard(stack);
    }

    // ---- 件 ----

    /// <summary>放进 Grid 的一个输入格:标签在上、输入框在下,两格各占一行。</summary>
    private TextBox NetworkField(Grid grid, int column, string label, string value, bool last = false)
    {
        var caption = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Margin = new Thickness(0, 0, last ? 0 : 12, 6),
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        };
        Grid.SetColumn(caption, column);
        grid.Children.Add(caption);

        var box = new TextBox
        {
            Classes = { "field" },
            Text = value,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, last ? 0 : 12, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        AutomationProperties.SetName(box, label);
        Grid.SetColumn(box, column);
        Grid.SetRow(box, 1);
        grid.Children.Add(box);
        return box;
    }

    private void ShowNetworkFlash(string text, bool? ok)
    {
        if (_networkFlash is null)
            return;

        _networkFlash.Text = text;
        _networkFlash.IsVisible = true;
        _networkFlash.Foreground = ThemeLookup.Brush(
            ok switch { true => "OkBrush", false => "DangerBrush", null => "TextDimBrush" });

        // 成功看一眼就可以退下;失败把系统原话多留几秒让人读完。
        if (_networkFlashTimer is null)
        {
            _networkFlashTimer = new DispatcherTimer();
            _networkFlashTimer.Tick += (_, _) => HideNetworkFlash();
        }

        _networkFlashTimer.Stop();
        _networkFlashTimer.Interval = TimeSpan.FromSeconds(ok == false ? 8 : 3);
        _networkFlashTimer.Start();
    }

    private void HideNetworkFlash()
    {
        _networkFlashTimer?.Stop();
        if (_networkFlash is null)
            return;

        _networkFlash.Text = string.Empty;
        _networkFlash.IsVisible = false;
    }
}
