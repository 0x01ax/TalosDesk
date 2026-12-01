using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;

namespace TalosDesk.Views;

/// <summary>
/// 代理设置页。一条连路就是「设备 → 这一项设置 → 目标」,而跳板机那一项自己又可以挂代理,
/// 所以卡片只写清这一项是什么、有没有设备在用;完整的链在设备详情里看。
///
/// 【2026-12 改名】原「代理档」按用户口径统一改成「代理设置」:存储文件、ProxyRecord /
/// ProxyStore 类名不动(零迁移),只改界面文案与内部分区/方法命名。
/// </summary>
public partial class VaultView
{
    /// <summary>
    /// 最近一次延迟测试的结果。只活在内存里 —— 它说的是「刚才那一刻这条路还通」,
    /// 不是这条代理设置的属性;落盘反而会让下次开窗看到一个早已过期的数字。
    /// </summary>
    private readonly Dictionary<string, string> _latency = new(StringComparer.Ordinal);

    /// <summary>正在测的条目,防止连点两下开两条隧道。</summary>
    private readonly HashSet<string> _testing = new(StringComparer.Ordinal);

    private void RenderProxySettingsPage()
    {
        RenderSubscriptionSection();

        var proxies = ProxyStore.Instance.Proxies;
        if (proxies.Count == 0)
        {
            RenderPlaceholder("还没有代理设置",
                "直连不通的时候给一条连路:从订阅导入,或自己建一条 —— 经另一台 SSH 设备跳(跳板机)、" +
                "经 SOCKS5 / HTTP CONNECT 代理,或直接用一个订阅节点(Shadowsocks / SS2022 / Trojan / VLESS / VMess / Hysteria2)。" +
                "建好之后在主机上选它,那台设备的会话、SFTP、端口转发和采集都会走这条连路。");
            return;
        }

        foreach (var proxy in proxies.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            PageHost.Children.Add(BuildProxyCard(proxy));
    }

    // ---- 订阅源 ----

    /// <summary>没订阅过就不占版面:这一区只对用过订阅的人有意义。</summary>
    private void RenderSubscriptionSection()
    {
        var sources = SubscriptionStore.Instance.Sources;
        if (sources.Count == 0)
            return;

        var head = new TextBlock
        {
            Text = "订阅源",
            FontSize = 11.5,
            Margin = new Thickness(0, 0, 0, 8),
        };
        head.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        PageHost.Children.Add(head);

        foreach (var source in sources)
            PageHost.Children.Add(BuildSubscriptionCard(source));
    }

    private Border BuildSubscriptionCard(SubscriptionSource source)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var title = new TextBlock
        {
            Text = source.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(source.AutoSync ? source.IntervalText : "手动刷新"));
        left.Children.Add(titleRow);

        var url = new TextBlock
        {
            Text = source.MaskedUrl,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = "订阅地址只在本机使用",
        };
        url.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        url.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        left.Children.Add(url);

        left.Children.Add(BuildSubscriptionStateLine(source));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        actions.Children.Add(BuildGhostButton("刷新", () => RefreshSubscription(source)));
        actions.Children.Add(BuildGhostButton("编辑", () => EditSubscription(source)));
        actions.Children.Add(BuildGhostButton("删除", () => DeleteSubscription(source)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    /// <summary>订阅卡片上最想知道的是「上次同步成了没有、失败到第几次」。</summary>
    private static FrameworkElement BuildSubscriptionStateLine(SubscriptionSource source)
    {
        var (text, brush) = source.LastError.Length > 0
            ? ($"上次刷新失败({source.FailureCount} 次):{source.LastError}", "DangerBrush")
            : source.LastSync is { } last
                ? ($"{Humanize(last)}同步:{source.LastSummary}", "TextFaintBrush")
                : ("还没同步过 —— 点「刷新」拉一次", "TextFaintBrush");

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, brush == "DangerBrush" ? "DangerBrush" : "OkBrush");

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);

        row.Children.Add(dot);
        row.Children.Add(label);
        return row;
    }

    private void AddSubscription()
    {
        var owner = Window.GetWindow(this);
        if (!SubscriptionDialog.TryAsk(owner, null, out var result))
            return;

        RefreshProxySettings();

        if (result.Touched == 0)
            return;

        var message = $"新增 {result.Added} 条代理设置";
        if (result.Updated > 0)
            message += $",更新 {result.Updated} 条";
        MessageBox.Show(owner, message + "。", "订阅导入", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    private void EditSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        if (SubscriptionDialog.TryAsk(owner, source, out _))
            RefreshProxySettings();
    }

    private void DeleteSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        var imported = ProxyStore.Instance.Proxies.Count(p => p.Node?.SourceId == source.Id);

        var message = $"删除订阅源「{source.DisplayName}」?";
        message += imported > 0
            ? $"\n\n已经导入的 {imported} 条代理设置会留在清单里,只是不再跟着订阅刷新。\n要去掉它们,请在下面逐条删除。"
            : "\n\n不会再定时拉取这个地址。";

        var answer = owner is null
            ? MessageBox.Show(message, "删除订阅源", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除订阅源", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        SubscriptionStore.Instance.Remove(source);
        RefreshProxySettings();
    }

    /// <summary>手动刷一次。结果由 <see cref="SubscriptionSync.Changed"/> 回来重画,不在这里阻塞等。</summary>
    private async void RefreshSubscription(SubscriptionSource source)
    {
        var owner = Window.GetWindow(this);
        Cursor = Cursors.Wait;
        try
        {
            var result = await SubscriptionSync.RefreshAsync(source, CancellationToken.None);
            if (source.LastError.Length > 0)
            {
                MessageBox.Show(owner, $"刷新失败:{source.LastError}", "订阅刷新",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            else if (result.Touched == 0 && result.Skipped == 0)
            {
                MessageBox.Show(owner, $"订阅没有变化。\n{source.LastSummary}", "订阅刷新",
                    MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }
        finally
        {
            Cursor = null;
            RefreshProxySettings();
        }
    }

    private Border BuildProxyCard(ProxyRecord proxy)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var title = new TextBlock
        {
            Text = proxy.DisplayName,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(proxy.KindName));
        left.Children.Add(titleRow);

        var endpoint = new TextBlock
        {
            Text = proxy.Endpoint,
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = proxy.Endpoint,
        };
        endpoint.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        endpoint.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        left.Children.Add(endpoint);

        left.Children.Add(BuildProxyStateLine(proxy));

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (proxy.Kind == ProxyKind.Tunnel && proxy.Node is not null)
        {
            var testing = _testing.Contains(proxy.Id);
            var button = BuildGhostButton(testing ? "测延迟…" : "测延迟", () => MeasureLatency(proxy));
            button.IsEnabled = !testing;
            actions.Children.Add(button);
        }

        actions.Children.Add(BuildGhostButton("编辑", () => EditProxy(proxy)));
        actions.Children.Add(BuildGhostButton("删除", () => DeleteProxy(proxy)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    /// <summary>一张卡片上最该看见的是「这条路现在还能不能走」。</summary>
    private FrameworkElement BuildProxyStateLine(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var broken = proxy.Kind == ProxyKind.Jump && !string.IsNullOrWhiteSpace(proxy.DeviceId) &&
                     DeviceStore.Instance.Devices.All(d => d.Id != proxy.DeviceId);

        var (text, brush) = broken
            ? ("跳板设备已经被删掉了 —— 用到这条代理设置的设备连不上,请重新选一台", "DangerBrush")
            : proxy.Kind == ProxyKind.Jump && string.IsNullOrWhiteSpace(proxy.DeviceId)
                ? ("还没选跳板设备 —— 保存之前用不了", "DangerBrush")
                : (users == 0 ? "没有设备在用" : $"被 {users} 台设备使用", "TextFaintBrush");

        // 延迟结果是这一行里最该看的新信息,接在后面;失败时整行转成警示色。
        if (_latency.TryGetValue(proxy.Id, out var measured))
        {
            text += " · " + measured;
            if (measured.StartsWith("测延迟失败", StringComparison.Ordinal))
                brush = "DangerBrush";
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, brush == "DangerBrush" ? "DangerBrush" : "OkBrush");

        var label = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, brush);

        row.Children.Add(dot);
        row.Children.Add(label);
        return row;
    }

    private void AddProxy()
    {
        if (ProxyDialog.TryAsk(Window.GetWindow(this), null, out _))
            RefreshProxySettings();
    }

    /// <summary>
    /// 测一条隧道节点现在有多快。与订阅拉取共用「穿透系统代理」开关:
    /// 用户开着代理才上得了网的时候,测的应该是同一路。
    /// </summary>
    private async void MeasureLatency(ProxyRecord proxy)
    {
        if (proxy.Kind != ProxyKind.Tunnel || proxy.Node is null || !_testing.Add(proxy.Id))
            return;

        _latency[proxy.Id] = "测延迟…";
        RefreshProxySettings();

        try
        {
            var result = await LatencyProbe.MeasureAsync(
                proxy.Node, AppPreferences.Instance.UseSystemProxy, CancellationToken.None);

            _latency[proxy.Id] = result.Ok
                ? $"延迟 {result.Milliseconds} ms"
                : $"测延迟失败:{result.Error}";
        }
        finally
        {
            _testing.Remove(proxy.Id);
            RefreshProxySettings();
        }
    }

    private void EditProxy(ProxyRecord proxy)
    {
        if (ProxyDialog.TryAsk(Window.GetWindow(this), proxy, out _))
            RefreshProxySettings();
    }

    private void DeleteProxy(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var message = $"删除代理设置「{proxy.DisplayName}」?";
        if (users > 0)
            message += $"\n\n有 {users} 台设备正在用它,删掉之后这些设备会改回直连。";

        var owner = Window.GetWindow(this);
        var answer = owner is null
            ? MessageBox.Show(message, "删除代理设置", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除代理设置", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        ProxyStore.Instance.RemoveAndDetach(proxy);
        RefreshProxySettings();
    }

    private void RefreshProxySettings()
    {
        BuildToolbar();
        PageHost.Children.Clear();
        RenderProxySettingsPage();
    }
}
