using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TalosDesk.Hosts;

namespace TalosDesk.Chrome;

/// <summary>
/// 一台主机的详情浮层。
///
/// 【★ 为什么是浮层,不是一页】
/// 主机页整页拿掉了 —— 中间那块默认是本机 shell。
/// 用户为了看一个字段(端口是多少、密码存没存)把正在跑的会话换掉,
/// 不值当。所以详情就贴在左树那一行旁边浮出来,看完点一下就没。
///
/// 【为什么单独一个文件】
/// 树只管「会话 + 主机」两件事。详情怎么排版是另一码事,
/// 塞在 SessionTree.cs 里会把那棵树撑得读不下去。
/// </summary>
internal static class HostPeek
{
    /// <summary>造一个详情浮层的内容。</summary>
    /// <param name="device">要展示的主机。</param>
    /// <param name="onConnect">连这台。</param>
    /// <param name="onEdit">改这台。</param>
    /// <param name="onDelete">删这台。</param>
    public static FrameworkElement Build(
        DeviceRecord device,
        Action onConnect,
        Action onEdit,
        Action onDelete)
    {
        var panel = new StackPanel { Margin = new Thickness(14, 12, 14, 12) };

        // ---- 头:名字 + 地址 ----
        var title = new TextBlock
        {
            Text = DisplayName(device),
            FontSize = 13.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var address = new TextBlock
        {
            Text = $"{device.Target}:{device.Port}",
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        address.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        address.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        panel.Children.Add(title);
        panel.Children.Add(address);

        panel.Children.Add(Separator());

        // ---- 身:关键字段 ----
        panel.Children.Add(Field("协议", device.ProtocolName));

        // 挂了代理设置才单独占一行:直连是默认,不必每台都提醒一遍。
        if (device.Protocol == HostProtocol.Ssh && ProxyStore.Instance.Find(device.ProxyId) is { } route)
            panel.Children.Add(Field("连路", $"经{route.KindName} {route.Endpoint}"));

        panel.Children.Add(Field("主机", device.Host, mono: true));
        panel.Children.Add(device.Protocol == HostProtocol.Serial
            ? Field("波特率", device.BaudRate.ToString(), mono: true)
            : Field("端口", device.Port.ToString(), mono: true));
        panel.Children.Add(Field("用户", string.IsNullOrWhiteSpace(device.User) ? "—" : device.User, mono: true));
        panel.Children.Add(Field("分组", string.IsNullOrWhiteSpace(device.Group) ? HostGroups.Ungrouped : device.Group));

        // 类型是连上之后自己认出来的,没认过就不占一行 —— 宁可少一行,不写「未知」。
        if (!string.IsNullOrWhiteSpace(device.DetectedLabel))
            panel.Children.Add(Field("类型", device.DetectedLabel));

        panel.Children.Add(Field("密码", device.PasswordCipher is null ? "未保存" : "已保存(DPAPI)"));
        panel.Children.Add(Field("最近连接", device.LastConnectedAt is { } time ? Humanize(time) : "还没连过"));

        if (!string.IsNullOrWhiteSpace(device.Note))
            panel.Children.Add(Field("备注", device.Note));

        // known_hosts 里存的就是 "SHA256:..." 全称(和 OpenSSH 的显示一致),别再拼一遍。
        var fingerprint = KnownHosts.Get(device.Host, device.Port);
        var shown = fingerprint switch
        {
            null or "" => "—",
            _ => fingerprint.StartsWith("SHA256:", StringComparison.OrdinalIgnoreCase) ? fingerprint : $"SHA256:{fingerprint}",
        };
        panel.Children.Add(Field("指纹", shown, mono: true));

        panel.Children.Add(Separator());

        // ---- 脚:动作 ----
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        actions.Children.Add(GhostButton("编辑", onEdit));
        actions.Children.Add(PrimaryButton("连接", onConnect));

        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        footer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var remove = GhostButton("删除", onDelete);
        remove.SetResourceReference(Control.ForegroundProperty, "DangerBrush");
        footer.Children.Add(remove);
        Grid.SetColumn(actions, 1);
        footer.Children.Add(actions);

        panel.Children.Add(footer);

        return panel;
    }

    /// <summary>两个字段之间那道细线。</summary>
    private static Border Separator()
    {
        var line = new Border { Height = 1, Margin = new Thickness(0, 10, 0, 8) };
        line.SetResourceReference(Border.BackgroundProperty, "LineBrush");
        return line;
    }

    /// <summary>一行字段:左边是名字,右边是值。</summary>
    private static FrameworkElement Field(string label, string value, bool mono = false)
    {
        var labelText = new TextBlock { Text = label, FontSize = 11, Width = 58 };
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

        var grid = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(labelText);
        Grid.SetColumn(valueText, 1);
        grid.Children.Add(valueText);
        return grid;
    }

    /// <summary>主操作(实心强调色)。</summary>
    private static Button PrimaryButton(string text, Action onClick)
    {
        var label = new TextBlock { Text = text, FontSize = 12, FontWeight = FontWeights.SemiBold };
        label.SetResourceReference(TextBlock.ForegroundProperty, "OnAccentBrush");

        var button = new Button
        {
            // 实心强调色底才配 OnAccent 字色;灰面 PrimaryButton 会字底同色。
            Style = (Style)Application.Current.FindResource("AccentButton"),
            Content = label,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    /// <summary>次操作(描边)。</summary>
    private static Button GhostButton(string text, Action onClick)
    {
        var label = new TextBlock { Text = text, FontSize = 12 };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var button = new Button
        {
            Style = (Style)Application.Current.FindResource("OutlineButton"),
            Content = label,
            VerticalAlignment = VerticalAlignment.Center,
        };
        button.Click += (_, _) => onClick();
        return button;
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    /// <summary>把「三天前」这种时间说成人话。</summary>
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
