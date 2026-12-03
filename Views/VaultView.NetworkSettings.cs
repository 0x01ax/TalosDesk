using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Sys;

namespace TalosDesk.Views;

/// <summary>
/// 「网络设置」页：路由管理、本机网卡管理、系统代理管理。
///
/// 【为什么单独一页而不是塞进「本机」】本机页是「看」：这台机器现在什么样；
/// 这里是「改」：改路由、启停网卡、开关系统代理。读写混在一页,误点的代价太大。
///
/// 【三段而不是三页】三件事都是本机网络配置,共用「以管理员运行」这条前提,
/// 左栏已经有九个入口,再拆三个会把树拉得又长又碎。页内用分段标签切换。
///
/// 【写操作一律显式】没有自动改写的路径:按钮 → 确认框 → 调 netsh/route → 回显结果。
/// 未提权时按钮置灰并说明原因,不弹 UAC、不偷偷重启应用。
///
/// 【每次操作后重读】netsh 改完立刻反映到列表,不靠本地猜测状态 ——
/// 系统可能拒绝、可能只改了一半,只有重读才是真的。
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
    private bool _networkShowOnLink;
    private bool _networkElevated;
    private StackPanel? _networkBody;
    private TextBlock? _networkFlash;

    private void RenderNetworkSettingsPage()
    {
        PageHost.Children.Clear();

        _networkElevated = LocalProbe.IsElevated();

        PageHost.Children.Add(BuildNetworkTabs());

        _networkFlash = new TextBlock
        {
            FontSize = 11,
            Margin = new Thickness(2, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
        };
        PageHost.Children.Add(_networkFlash);

        _networkBody = new StackPanel();
        PageHost.Children.Add(_networkBody);

        RenderNetworkBody();
    }

    private StackPanel BuildNetworkTabs()
    {
        var row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 2, 0, 8),
        };
        row.Children.Add(NetworkTab("路由", NetworkPane.Routes));
        row.Children.Add(NetworkTab("网卡", NetworkPane.Adapters));
        row.Children.Add(NetworkTab("系统代理", NetworkPane.Proxy));
        return row;
    }

    private Button NetworkTab(string text, NetworkPane pane)
    {
        var button = new Button
        {
            Style = (Style)FindResource("GroupTabChip"),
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

    /// <summary>操作结果的一行回显:成功用绿、失败用红,失败把系统原话贴出来。</summary>
    private void CompleteNetworkAction(string success, CommandResult result)
    {
        var text = result.Ok ? success : "失败：" + result.Summary();
        RenderNetworkSettingsPage();
        if (_networkFlash is null)
            return;

        _networkFlash.Text = text;
        _networkFlash.Visibility = Visibility.Visible;
        _networkFlash.SetResourceReference(TextBlock.ForegroundProperty, result.Ok ? "OkBrush" : "DangerBrush");
    }

    private void AddNetworkElevationNote()
    {
        if (_networkElevated || _networkBody is null)
            return;

        var note = FactLine(
            "当前是普通权限：路由与网卡的修改需要以管理员身份运行 TalosDesk。查询与系统代理不受影响。",
            "WarnBrush");
        note.Margin = new Thickness(2, 0, 0, 10);
        _networkBody.Children.Add(note);
    }

    // ---- 路由 ----

    private void RenderNetworkRoutes()
    {
        if (_networkBody is null)
            return;

        AddNetworkElevationNote();
        _networkBody.Children.Add(BuildRouteAddCard());
        _networkBody.Children.Add(BuildRouteTableCard());
    }

    private FrameworkElement BuildRouteAddCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("添加路由", _networkElevated ? null : "需要管理员"));

        var row = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };

        var destination = NetworkField(row, "目的网络", "", 150);
        var mask = NetworkField(row, "掩码", "255.255.255.0", 158);
        var gateway = NetworkField(row, "网关", "", 160);
        var metric = NetworkField(row, "跃点数", "1", 86);

        destination.IsEnabled = _networkElevated;
        mask.IsEnabled = _networkElevated;
        gateway.IsEnabled = _networkElevated;
        metric.IsEnabled = _networkElevated;

        var persistent = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            Content = "重启后保留",
            IsChecked = false,
            Height = 30,
            FontSize = 11,
            Margin = new Thickness(0, 23, 14, 8),
            IsEnabled = _networkElevated,
        };
        AutomationProperties.SetName(persistent, "重启后保留");
        row.Children.Add(persistent);

        var add = new Button
        {
            Style = (Style)FindResource("AccentButton"),
            Content = "添加",
            Height = 30,
            Padding = new Thickness(16, 0, 16, 0),
            Margin = new Thickness(0, 23, 0, 8),
            IsEnabled = _networkElevated,
        };
        AutomationProperties.SetName(add, "添加路由");
        add.Click += (_, _) => AddRouteFromInputs(destination.Text, mask.Text, gateway.Text, metric.Text,
            persistent.IsChecked == true);
        row.Children.Add(add);

        stack.Children.Add(row);
        stack.Children.Add(FactLine("掩码可写 255.255.255.0,也可只写前缀长度 24;勾选「重启后保留」会写进永久路由表。",
            "TextFaintBrush"));

        return LocalCard(stack);
    }

    private void AddRouteFromInputs(string destination, string mask, string gateway, string metricText,
        bool persistent)
    {
        if (!int.TryParse(metricText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var metric))
        {
            ShowNetworkFlash("跃点数要填数字", false);
            return;
        }

        var result = HostNetwork.AddRoute(destination, mask, gateway, metric, persistent);
        CompleteNetworkAction($"已添加路由 {destination.Trim()}", result);
    }

    private FrameworkElement BuildRouteTableCard()
    {
        var all = HostNetwork.ReadRoutes();
        var visible = _networkShowOnLink ? all : all.Where(route => !route.OnLink).ToList();

        var stack = new StackPanel();
        var note = all.Count > 0
            ? _networkShowOnLink ? $"{all.Count} 条" : $"{visible.Count} / {all.Count} 条"
            : null;
        stack.Children.Add(CardHeader("路由表", note));

        var toggle = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            Content = "显示直连路由（由系统按网卡地址自动维护）",
            IsChecked = _networkShowOnLink,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 6),
        };
        AutomationProperties.SetName(toggle, "显示直连路由");
        toggle.Checked += (_, _) =>
        {
            _networkShowOnLink = true;
            RenderNetworkBody();
        };
        toggle.Unchecked += (_, _) =>
        {
            _networkShowOnLink = false;
            RenderNetworkBody();
        };
        stack.Children.Add(toggle);

        if (visible.Count == 0)
        {
            stack.Children.Add(FactLine(
                all.Count == 0 ? "读不到路由表" : "除直连路由外没有其它路由", "TextFaintBrush"));
            return LocalCard(stack);
        }

        stack.Children.Add(RouteHeaderRow());
        foreach (var route in visible)
            stack.Children.Add(RouteDataRow(route));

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
        var block = new TextBlock
        {
            Text = text,
            FontSize = size,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        if (mono)
            block.FontFamily = (FontFamily)grid.FindResource("MonoFont");
        block.SetResourceReference(TextBlock.ForegroundProperty, brush);
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    private static Grid RouteHeaderRow()
    {
        var grid = RouteGrid();
        grid.Margin = new Thickness(0, 0, 0, 2);
        RouteCell(grid, "目的网络", 0, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, "掩码", 1, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, "网关", 2, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, "接口", 3, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, "跃点", 4, "TextFaintBrush", 10.5, mono: false);
        RouteCell(grid, "类型", 5, "TextFaintBrush", 10.5, mono: false);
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

        var kind = route.OnLink ? "直连" : route.Persistent ? "永久" : "活动";
        RouteCell(grid, kind, 5, "TextFaintBrush", 10.5);

        // 直连路由由系统维护,不给删除入口 —— 按钮置灰比删了又蹦回来更诚实。
        if (!route.OnLink)
        {
            var remove = new Button
            {
                Style = (Style)FindResource("FlatButton"),
                Content = new TextBlock { Text = "删除", FontSize = 11 },
                IsEnabled = _networkElevated,
                HorizontalAlignment = HorizontalAlignment.Right,
            };
            ((TextBlock)remove.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            AutomationProperties.SetName(remove, $"删除路由 {route.Destination}");
            remove.Click += (_, _) => DeleteRoute(route);
            Grid.SetColumn(remove, 6);
            grid.Children.Add(remove);
        }

        return grid;
    }

    private void DeleteRoute(RouteRow route)
    {
        var owner = Window.GetWindow(this);
        if (!ValueDialog.Confirm(owner, "删除路由",
                $"从路由表删除 {route.Destination} mask {route.Mask} → {route.Gateway}？", "删除"))
        {
            return;
        }

        var result = HostNetwork.DeleteRoute(route);
        CompleteNetworkAction($"已删除路由 {route.Destination}", result);
    }

    // ---- 网卡 ----

    private void RenderNetworkAdapters()
    {
        if (_networkBody is null)
            return;

        AddNetworkElevationNote();

        var adapters = HostNetwork.ReadAdapters();
        if (adapters.Count == 0)
        {
            _networkBody.Children.Add(LocalCard(FactLine("读不到网卡", "TextFaintBrush")));
            return;
        }

        foreach (var adapter in adapters)
            _networkBody.Children.Add(BuildAdapterManageCard(adapter));
    }

    private FrameworkElement BuildAdapterManageCard(AdapterRow adapter)
    {
        var dot = new Ellipse
        {
            Style = (Style)FindResource("StatusDot"),
            Margin = new Thickness(0, 6, 10, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        dot.SetResourceReference(Shape.FillProperty,
            adapter.Up ? "OkBrush" : adapter.AdminEnabled ? "WarnBrush" : "TextFaintBrush");

        var name = new TextBlock
        {
            Text = adapter.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var state = new TextBlock
        {
            Text = adapter.StateText,
            FontSize = 10.5,
            Margin = new Thickness(8, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        state.SetResourceReference(TextBlock.ForegroundProperty,
            adapter.Up ? "OkBrush" : adapter.AdminEnabled ? "WarnBrush" : "TextFaintBrush");

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(name);
        nameRow.Children.Add(state);

        var description = new TextBlock
        {
            Text = adapter.Description,
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        description.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var detail = new TextBlock
        {
            Text = AdapterDetail(adapter),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 10.5,
            Margin = new Thickness(0, 5, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var sub = new TextBlock
        {
            Text = AdapterSubLine(adapter),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var texts = new StackPanel();
        texts.Children.Add(nameRow);
        texts.Children.Add(description);
        texts.Children.Add(detail);
        texts.Children.Add(sub);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(14, 0, 0, 0),
        };
        buttons.Children.Add(AdapterAction(adapter.AdminEnabled ? "禁用" : "启用", adapter.Name,
            adapter.AdminEnabled ? "禁用后这块网卡上的连接会立即断开。" : "重新启用这块网卡。",
            adapter.AdminEnabled ? "禁用" : "启用",
            () => HostNetwork.SetAdapterEnabled(adapter.Name, !adapter.AdminEnabled),
            $"已{(adapter.AdminEnabled ? "禁用" : "启用")} {adapter.Name}",
            confirm: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction("DHCP", adapter.Name, "地址与 DNS 都改回自动获取。", "改为自动",
            () => HostNetwork.SetDhcp(adapter.Name), $"「{adapter.Name}」已改为自动获取",
            confirm: true, enabled: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction("静态 IP", adapter.Name, "设置固定地址与网关。", "应用",
            () => SetAdapterStaticAddress(adapter), $"「{adapter.Name}」地址已更新",
            confirm: false, enabled: adapter.AdminEnabled));

        buttons.Children.Add(AdapterAction("DNS", adapter.Name, "设置主 / 备用 DNS。", "应用",
            () => SetAdapterDns(adapter), $"「{adapter.Name}」DNS 已更新",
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

        return LocalCard(grid);
    }

    private static string AdapterDetail(AdapterRow adapter)
    {
        var parts = new List<string>
        {
            adapter.Cidr.Length > 0 ? $"IPv4 {adapter.Cidr}" : "未配置 IPv4",
        };
        if (adapter.Gateway.Length > 0)
            parts.Add($"网关 {adapter.Gateway}");
        if (adapter.Dns.Length > 0)
            parts.Add($"DNS {adapter.Dns}");
        return string.Join(" · ", parts);
    }

    private static string AdapterSubLine(AdapterRow adapter)
    {
        var parts = new List<string>();
        if (adapter.Mac.Length > 0)
            parts.Add($"MAC {adapter.Mac}");
        parts.Add(adapter.Dhcp ? "DHCP 自动" : "静态地址");
        var speed = SpeedText(adapter.Speed);
        if (speed.Length > 0)
            parts.Add(speed);
        return string.Join(" · ", parts);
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
    /// 返回 null 表示用户在填写框里取消了,不当成成功也不刷页。
    /// </summary>
    private Button AdapterAction(string text, string targetName, string confirmMessage, string confirmText,
        Func<CommandResult?> action, string success, bool confirm, bool enabled = true)
    {
        var label = new TextBlock { Text = text, FontSize = 11.5 };
        var button = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Content = label,
            Height = 24,
            Padding = new Thickness(10, 0, 10, 0),
            Margin = new Thickness(0, 0, 6, 0),
            IsEnabled = enabled && _networkElevated,
            Opacity = enabled && _networkElevated ? 1 : 0.45,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        AutomationProperties.SetName(button, $"{text} {targetName}");

        button.Click += (_, _) =>
        {
            if (confirm)
            {
                var owner = Window.GetWindow(this);
                if (!ValueDialog.Confirm(owner, text, confirmMessage, confirmText))
                    return;
            }

            if (action() is { } result)
                CompleteNetworkAction(success, result);
        };
        return button;
    }

    private CommandResult? SetAdapterStaticAddress(AdapterRow adapter)
    {
        var mask = adapter.Prefix > 0
            && HostNetwork.TryNormalizeMask(adapter.Prefix.ToString(CultureInfo.InvariantCulture), out var normalized)
                ? normalized
                : "255.255.255.0";

        var owner = Window.GetWindow(this);
        var fields = new[]
        {
            new ValueField("IPv4 地址", adapter.Ipv4, "例如 192.168.1.50"),
            new ValueField("掩码", mask, "点分或前缀"),
            new ValueField("默认网关", adapter.Gateway, "留空表示不配网关"),
        };

        if (!ValueDialog.TryAsk(owner, $"「{adapter.Name}」静态 IP",
                "设置固定地址与网关。DNS 请在单独的按钮里设置。", fields, out var values, "应用"))
        {
            return null;
        }

        return HostNetwork.SetStaticAddress(adapter.Name, values[0], values[1], values[2]);
    }

    private CommandResult? SetAdapterDns(AdapterRow adapter)
    {
        var current = adapter.Dns.Length > 0
            ? adapter.Dns.Split(", ", StringSplitOptions.RemoveEmptyEntries)
            : Array.Empty<string>();

        var owner = Window.GetWindow(this);
        var fields = new[]
        {
            new ValueField("主 DNS", current.Length > 0 ? current[0] : "", "例如 223.5.5.5"),
            new ValueField("备用 DNS", current.Length > 1 ? current[1] : "", "可留空"),
        };

        if (!ValueDialog.TryAsk(owner, $"「{adapter.Name}」DNS", "留空两个框 = 改回自动获取。",
                fields, out var values, "应用"))
        {
            return null;
        }

        var servers = values.Where(value => value.Length > 0).ToList();
        return HostNetwork.SetDns(adapter.Name, servers);
    }

    // ---- 系统代理 ----

    private void RenderNetworkProxy()
    {
        if (_networkBody is null)
            return;

        var state = HostNetwork.ReadSystemProxy();
        _networkBody.Children.Add(BuildSystemProxyCard(state));
        _networkBody.Children.Add(BuildProxyEnvironmentCard());
        _networkBody.Children.Add(BuildLoopbackCard());
    }

    private FrameworkElement BuildSystemProxyCard(SystemProxyState state)
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("系统代理", state.Enabled ? "已启用" : "未启用"));

        var toggle = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            Content = "启用系统代理",
            IsChecked = state.Enabled,
            FontSize = 12,
            Margin = new Thickness(0, 2, 0, 8),
        };
        AutomationProperties.SetName(toggle, "启用系统代理");
        stack.Children.Add(toggle);

        var row = new WrapPanel();
        var server = NetworkField(row, "服务器", state.Server, 320);
        // 绕过列表天生就长(分号串一串域名),给它双倍宽度,别让用户只能靠光标挪动看后半段。
        var bypass = NetworkField(row, "绕过列表", state.Bypass, 560);
        stack.Children.Add(row);
        stack.Children.Add(FactLine(
            "服务器可写 127.0.0.1:7890，也可写 http=…;https=… 分协议指定；绕过列表用分号分隔。",
            "TextFaintBrush"));

        var apply = new Button
        {
            Style = (Style)FindResource("AccentButton"),
            Content = "保存并生效",
            Height = 28,
            Padding = new Thickness(16, 0, 16, 0),
            Margin = new Thickness(0, 2, 8, 0),
        };
        AutomationProperties.SetName(apply, "保存系统代理");
        apply.Click += (_, _) =>
        {
            var enabled = toggle.IsChecked == true;
            var result = HostNetwork.ApplySystemProxy(enabled, server.Text, bypass.Text);
            CompleteNetworkAction(result.Ok ? result.Output : "", result);
        };

        var clear = new Button
        {
            Style = (Style)FindResource("OutlineButton"),
            Content = "关闭并清除",
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            Margin = new Thickness(0, 2, 0, 0),
        };
        AutomationProperties.SetName(clear, "关闭并清除系统代理");
        clear.Click += (_, _) =>
        {
            var owner = Window.GetWindow(this);
            if (!ValueDialog.Confirm(owner, "关闭系统代理",
                    "关闭当前用户的系统代理,并清掉已保存的服务器与绕过列表。", "关闭"))
            {
                return;
            }

            var result = HostNetwork.ClearSystemProxy();
            CompleteNetworkAction("系统代理已关闭并清除", result);
        };

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 2, 0, 0),
        };
        actions.Children.Add(apply);
        actions.Children.Add(clear);
        stack.Children.Add(actions);

        stack.Children.Add(FactLine(
            "写的是当前用户的 WinINET 设置（HKCU），保存后立即通知系统，浏览器等程序无需重启。",
            "TextFaintBrush"));

        if (state.PacUrl.Length > 0)
        {
            stack.Children.Add(FactLine(
                $"另有自动配置脚本（PAC）：{state.PacUrl}，本页不改动它。", "TextFaintBrush"));
        }

        return LocalCard(stack);
    }

    private FrameworkElement BuildProxyEnvironmentCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("环境变量代理", "只读"));

        foreach (var (name, value) in HostNetwork.ReadProxyEnvironment())
        {
            var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            var label = new TextBlock
            {
                Text = name,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            row.Children.Add(label);

            var text = new TextBlock
            {
                Text = value.Length > 0 ? value : "未设置",
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
            };
            text.SetResourceReference(TextBlock.ForegroundProperty,
                value.Length > 0 ? "TextBrush" : "TextFaintBrush");
            Grid.SetColumn(text, 1);
            row.Children.Add(text);
            stack.Children.Add(row);
        }

        stack.Children.Add(FactLine(
            "这些变量在应用启动时从父进程继承；改了要重启应用才生效，因此这里只展示。",
            "TextFaintBrush"));
        return LocalCard(stack);
    }

    private FrameworkElement BuildLoopbackCard()
    {
        var ports = HostNetwork.ReadLoopbackPorts();
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("本机回环监听", ports.Count > 0 ? $"{ports.Count} 个端口" : null));

        if (ports.Count == 0)
        {
            stack.Children.Add(FactLine("没有只在本机回环上监听的端口。", "TextFaintBrush"));
            return LocalCard(stack);
        }

        var chips = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var port in ports.Take(16))
            chips.Children.Add(BuildMonoChip($"127.0.0.1:{port}"));
        stack.Children.Add(chips);

        if (ports.Count > 16)
            stack.Children.Add(FactLine($"另有 {ports.Count - 16} 个未列出。", "TextFaintBrush"));

        stack.Children.Add(FactLine("只在本机回环上监听，常见于本地代理、DNS 与开发服务。", "TextFaintBrush"));
        return LocalCard(stack);
    }

    // ---- 件 ----

    /// <summary>一行里的一个输入格:小标题在上、输入框在下,靠 WrapPanel 换行。</summary>
    private TextBox NetworkField(WrapPanel row, string label, string value, double width)
    {
        var caption = new TextBlock
        {
            Text = label,
            FontSize = 11,
            Margin = new Thickness(0, 0, 0, 6),
        };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var box = new TextBox
        {
            Style = (Style)FindResource("FieldBox"),
            Text = value,
            Height = 30,
        };
        AutomationProperties.SetName(box, label);

        var cell = new StackPanel { Width = width, Margin = new Thickness(0, 0, 12, 8) };
        cell.Children.Add(caption);
        cell.Children.Add(box);
        row.Children.Add(cell);
        return box;
    }

    private void ShowNetworkFlash(string text, bool ok)
    {
        if (_networkFlash is null)
            return;

        _networkFlash.Text = text;
        _networkFlash.Visibility = Visibility.Visible;
        _networkFlash.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OkBrush" : "DangerBrush");
    }
}
