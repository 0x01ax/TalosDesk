using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;

namespace TalosDesk.Views;

/// <summary>
/// 端口转发页。规则是「存着不占连接」的,启动才建隧道 ——
/// 这样一台设备的几条转发可以按需开,不用为了看一条而全开。
/// </summary>
public partial class VaultView
{
    private void RenderForwardsPage()
    {
        var rules = ForwardStore.Instance.Rules;
        if (rules.Count == 0)
        {
            RenderPlaceholder("还没有转发规则",
                "本地转发(-L)把服务端能访问的端口拉到本机;远端转发(-R)让服务端开个口子回连本机。" +
                "规则保存后不占连接,点「启动」才建立隧道。");
            return;
        }

        foreach (var rule in rules)
            PageHost.Children.Add(BuildForwardCard(rule));
    }

    /// <summary>
    /// 状态变化来自后台线程(建连、断开都在那边完成),这里统一切回 UI 线程重画。
    /// 只在当前就停在这一页时重画,否则用户正在主机页打字,页面会莫名其妙跳一下。
    /// </summary>
    private void OnForwardStateChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (CurrentSection != VaultSection.PortForwarding)
                return;

            // 只重画页面:状态变化不改规则数量,重建工具栏只会让按钮白闪一下。
            PageHost.Children.Clear();
            RenderForwardsPage();
        }));
    }

    private Border BuildForwardCard(ForwardRule rule)
    {
        var device = ForwardStore.Instance.FindDevice(rule);
        var status = ForwardRunner.Instance.Status(rule.Id);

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

        // ---- 左:标题 / 设备 / 路由 / 状态 ----
        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        titleRow.Children.Add(new TextBlock
        {
            Text = rule.Name,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        ((TextBlock)titleRow.Children[0]).SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        titleRow.Children.Add(BuildChip(rule.DirectionLabel));
        left.Children.Add(titleRow);

        var host = new TextBlock
        {
            Text = device is null
                ? "设备已从主机清单删除 —— 这条规则启动不了"
                : $"{DisplayName(device)}  {device.Target}:{device.Port}",
            FontSize = 11,
            Margin = new Thickness(0, 5, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        host.SetResourceReference(TextBlock.ForegroundProperty, device is null ? "DangerBrush" : "TextFaintBrush");
        left.Children.Add(host);

        var route = new TextBlock
        {
            Text = rule.RouteText,
            FontSize = 11.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        route.SetResourceReference(TextBlock.FontFamilyProperty, "MonoFont");
        route.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        left.Children.Add(route);

        if (!string.IsNullOrWhiteSpace(rule.Note))
        {
            var note = new TextBlock
            {
                Text = rule.Note,
                FontSize = 11,
                Margin = new Thickness(0, 4, 0, 0),
                TextWrapping = TextWrapping.Wrap,
            };
            note.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            left.Children.Add(note);
        }

        left.Children.Add(BuildForwardStatusLine(status));

        // ---- 右:操作 ----
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (status.State is ForwardState.Running or ForwardState.Reconnecting)
        {
            // 重连中也能停:连着试十次还不行的时候,用户不该只能等它自己放弃。
            actions.Children.Add(BuildGhostButton("停止", () =>
            {
                ForwardRunner.Instance.Stop(rule.Id);
                RenderForwardsPageRefresh();
            }));
        }
        else if (status.State == ForwardState.Starting)
        {
            // 不能拿主按钮改文字:它的 Content 是「图标 + 文字」的组合,直接覆盖会把图标弄丢。
            var busy = new Button
            {
                Style = (Style)FindResource("OutlineButton"),
                Content = "连接中…",
                IsEnabled = false,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 6, 0),
            };
            actions.Children.Add(busy);
        }
        else
        {
            var canStart = device is not null;
            var start = BuildPrimaryButton(status.State == ForwardState.Failed ? "重试" : "启动", "IconBolt",
                () => StartForward(rule));
            start.IsEnabled = canStart;
            actions.Children.Add(start);
        }

        actions.Children.Add(BuildGhostButton("编辑", () =>
        {
            if (!ForwardDialog.TryAsk(Window.GetWindow(this), rule, out _))
                return;

            // 规则改完不会自动换隧道:旧连接还按旧参数在跑,必须让用户主动停一下。
            if (ForwardRunner.Instance.Status(rule.Id).State
                is ForwardState.Running or ForwardState.Starting or ForwardState.Reconnecting)
                ShowMessage("规则已保存。当前隧道仍按旧参数运行,先停再启动才会生效。",
                    "需要重启转发", MessageBoxImage.Information);

            RefreshForwards();
        }));

        actions.Children.Add(BuildGhostButton("删除", () => DeleteForward(rule)));

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private static Border BuildChip(string text)
    {
        var chip = new Border
        {
            Style = (Style)Application.Current.FindResource("ChipBorder"),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        chip.Child = new TextBlock
        {
            Text = text,
            Style = (Style)Application.Current.FindResource("ChipText"),
        };
        return chip;
    }

    private static FrameworkElement BuildForwardStatusLine(ForwardStatus status)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse { Style = (Style)Application.Current.FindResource("StatusDot") };
        dot.SetResourceReference(Shape.FillProperty, status.State switch
        {
            ForwardState.Running => "OkBrush",
            ForwardState.Failed => "DangerBrush",
            ForwardState.Starting or ForwardState.Reconnecting => "WarnBrush",
            _ => "LineStrongBrush",
        });

        var text = new TextBlock
        {
            Text = status.State switch
            {
                ForwardState.Running => $"运行中  {status.Detail}",
                ForwardState.Starting => "正在建立隧道…",
                // 断开的原因要跟着显示:端口被占和链路被清掉,处置完全不同。
                ForwardState.Reconnecting => $"重连中  {status.Detail} · {status.Error}",
                ForwardState.Failed => $"启动失败:{status.Error}",
                _ => "未启动",
            },
            FontSize = 11,
            Margin = new Thickness(5, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty,
            status.State == ForwardState.Failed ? "DangerBrush" : "TextFaintBrush");

        row.Children.Add(dot);
        row.Children.Add(text);
        return row;
    }

    private void StartForward(ForwardRule rule)
    {
        var device = ForwardStore.Instance.FindDevice(rule);
        if (device is null)
            return;

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = DeviceStore.ReadPassword(device);
        var owner = Window.GetWindow(this);
        if (owner is null)
            return;
        if (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
        {
            if (!PasswordPrompt.TryAsk(owner, device, out password))
                return;
        }

        var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && string.IsNullOrEmpty(keyPassphrase)
            && !PasswordPrompt.TryAskKeyPassphrase(owner, device, out keyPassphrase))
            return;

        // 建连 + 认证要几百毫秒到十几秒,放后台跑;状态变化会经 ForwardRunner.Changed 回来。
        _ = Task.Run(() => ForwardRunner.Instance.Start(rule, device, password ?? "", keyPassphrase, HostKeyPrompt.Confirm));
        RenderForwardsPageRefresh();
    }

    private void DeleteForward(ForwardRule rule)
    {
        var owner = Window.GetWindow(this);
        const string text = "删除规则「{0}」?\n\n正在运行的隧道会一并断开。";
        var message = string.Format(text, rule.Name);
        var answer = owner is null
            ? MessageBox.Show(message, "删除转发规则", MessageBoxButton.OKCancel, MessageBoxImage.Question)
            : MessageBox.Show(owner, message, "删除转发规则", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK)
            return;

        ForwardRunner.Instance.Stop(rule.Id);
        ForwardStore.Instance.Remove(rule);
        RefreshForwards();
    }

    /// <summary>
    /// 页面在被挂到窗口之前也可能弹提示(理论上不会),这时不能走带 owner 的重载 ——
    /// owner 为 null 会让 MessageBox 直接抛。
    /// </summary>
    private void ShowMessage(string text, string title, MessageBoxImage icon)
    {
        var owner = Window.GetWindow(this);
        if (owner is null)
            MessageBox.Show(text, title, MessageBoxButton.OK, icon);
        else
            MessageBox.Show(owner, text, title, MessageBoxButton.OK, icon);
    }

    /// <summary>规则清单变了(增删改)之后重画,同时把工具栏上的计数刷新掉。</summary>
    private void RefreshForwards()
    {
        BuildToolbar();
        PageHost.Children.Clear();
        RenderForwardsPage();
    }

    /// <summary>只重画页面,不动工具栏 —— 状态变化时数量没变,重建工具栏会让按钮闪。</summary>
    private void RenderForwardsPageRefresh()
    {
        PageHost.Children.Clear();
        RenderForwardsPage();
    }
}
