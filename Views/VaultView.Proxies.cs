using System.Windows;
using System.Windows.Controls;
using System.Windows.Shapes;
using TalosDesk.Hosts;

namespace TalosDesk.Views;

/// <summary>
/// 代理档页。一条连路就是「设备 → 这一档 → 目标」,而跳板机那一档自己又可以挂代理档,
/// 所以卡片只写清这一档是什么、有没有设备在用;完整的链在设备详情里看。
/// </summary>
public partial class VaultView
{
    private void RenderProxiesPage()
    {
        var proxies = ProxyStore.Instance.Proxies;
        if (proxies.Count == 0)
        {
            RenderPlaceholder("还没有代理档",
                "直连不通的时候给一条连路:经另一台 SSH 设备跳(跳板机),或经 SOCKS5 / HTTP CONNECT 代理。" +
                "建好之后在主机上选它,那台设备的会话、SFTP、端口转发和采集都会走这条连路。");
            return;
        }

        foreach (var proxy in proxies.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
            PageHost.Children.Add(BuildProxyCard(proxy));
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
        actions.Children.Add(BuildGhostButton("编辑", () => EditProxy(proxy)));
        actions.Children.Add(BuildGhostButton("删除", () => DeleteProxy(proxy)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    /// <summary>一张卡片上最该看见的是「这条路现在还能不能走」。</summary>
    private static FrameworkElement BuildProxyStateLine(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var broken = proxy.Kind == ProxyKind.Jump && !string.IsNullOrWhiteSpace(proxy.DeviceId) &&
                     DeviceStore.Instance.Devices.All(d => d.Id != proxy.DeviceId);

        var (text, brush) = broken
            ? ("跳板设备已经被删掉了 —— 用到这条代理档的设备连不上,请重新选一台", "DangerBrush")
            : proxy.Kind == ProxyKind.Jump && string.IsNullOrWhiteSpace(proxy.DeviceId)
                ? ("还没选跳板设备 —— 保存之前用不了", "DangerBrush")
                : (users == 0 ? "没有设备在用" : $"被 {users} 台设备使用", "TextFaintBrush");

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
            RefreshProxies();
    }

    private void EditProxy(ProxyRecord proxy)
    {
        if (ProxyDialog.TryAsk(Window.GetWindow(this), proxy, out _))
            RefreshProxies();
    }

    private void DeleteProxy(ProxyRecord proxy)
    {
        var users = DeviceStore.Instance.Devices.Count(d => d.ProxyId == proxy.Id);
        var message = $"删除代理档「{proxy.DisplayName}」?";
        if (users > 0)
            message += $"\n\n有 {users} 台设备正在用它,删掉之后这些设备会改回直连。";

        var owner = Window.GetWindow(this);
        var answer = owner is null
            ? MessageBox.Show(message, "删除代理档", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除代理档", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        ProxyStore.Instance.RemoveAndDetach(proxy);
        RefreshProxies();
    }

    private void RefreshProxies()
    {
        BuildToolbar();
        PageHost.Children.Clear();
        RenderProxiesPage();
    }
}
