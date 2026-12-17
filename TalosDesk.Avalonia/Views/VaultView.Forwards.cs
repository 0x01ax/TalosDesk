using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Theming;
using Ellipse = Avalonia.Controls.Shapes.Ellipse;

namespace TalosDesk.Views;

/// <summary>
/// 端口转发页。规则是「存着不占连接」的,启动才建隧道 ——
/// 这样一台设备的几条转发可以按需开,不用为了看一条而全开。
/// 对齐 WPF 壳 Views/VaultView.Forwards.cs。
/// </summary>
public partial class VaultView
{
    private void RenderForwardsPage()
    {
        var rules = ForwardStore.Instance.Rules;
        if (rules.Count == 0)
        {
            RenderPlaceholder(Loc.T("还没有转发规则"),
                Loc.T("本地转发(-L)把服务端能访问的端口拉到本机;远端转发(-R)让服务端开个口子回连本机。") +
                Loc.T("规则保存后不占连接,点「启动」才建立隧道。"));
            return;
        }

        foreach (var rule in rules)
            PageHost.Children.Add(BuildForwardCard(rule));
    }

    /// <summary>
    /// 状态变化来自后台线程(建连、断开都在那边完成),这里统一切回 UI 线程重画。
    /// 只在当前就停在这一页时重画,否则用户正在主机页打字,页面会莫名其妙跳一下。
    /// </summary>
    private void OnForwardStateChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (CurrentSection != VaultSection.PortForwarding)
            return;

        // 只重画页面:状态变化不改规则数量,重建工具栏只会让按钮白闪一下。
        PageHost.Children.Clear();
        RenderForwardsPage();
    });

    private Border BuildForwardCard(ForwardRule rule)
    {
        var device = ForwardStore.Instance.FindDevice(rule);
        var status = ForwardRunner.Instance.Status(rule.Id);

        var card = new Border
        {
            CornerRadius = new CornerRadius(2),
            Padding = new Thickness(16, 13, 14, 12),
            Margin = new Thickness(0, 0, 0, 10),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
        };

        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // ---- 左:标题 / 设备 / 路由 / 状态 ----
        var left = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal };
        var title = ViewText.Plain(rule.Name, 13, wrap: false);
        title.FontWeight = FontWeight.SemiBold;
        title.VerticalAlignment = VerticalAlignment.Center;
        titleRow.Children.Add(title);
        titleRow.Children.Add(BuildKeyChip(rule.DirectionLabel));
        left.Children.Add(titleRow);

        var host = ViewText.Plain(
            device is null
                ? Loc.T("设备已从主机清单删除 —— 这条规则启动不了")
                : $"{DisplayName(device)}  {device.Target}:{device.Port}",
            11, device is null ? "DangerBrush" : "TextFaintBrush", wrap: false);
        host.Margin = new Thickness(0, 5, 0, 0);
        left.Children.Add(host);

        var route = ViewText.Plain(rule.RouteText, 11.5, "TextDimBrush", mono: true);
        route.Margin = new Thickness(0, 4, 0, 0);
        left.Children.Add(route);

        if (!string.IsNullOrWhiteSpace(rule.Note))
        {
            var note = ViewText.Plain(rule.Note, 11, "TextFaintBrush");
            note.Margin = new Thickness(0, 4, 0, 0);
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
            actions.Children.Add(BuildGhostButton(Loc.T("停止"), () =>
            {
                ForwardRunner.Instance.Stop(rule.Id);
                if (CurrentSection == VaultSection.PortForwarding)
                    RenderForwardsPageRefresh();
            }));
        }
        else if (status.State == ForwardState.Starting)
        {
            // 不能拿主按钮改文字:它的 Content 是「图标 + 文字」的组合,直接覆盖会把图标弄丢。
            var busy = new Button
            {
                Classes = { "outline" },
                Content = Loc.T("连接中…"),
                IsEnabled = false,
                VerticalAlignment = VerticalAlignment.Center,
            };
            actions.Children.Add(busy);
        }
        else
        {
            var canStart = device is not null;
            var start = BuildPrimaryButton(status.State == ForwardState.Failed ? Loc.T("重试") : Loc.T("启动"), "IconBolt",
                () => StartForward(rule));
            start.IsEnabled = canStart;
            actions.Children.Add(start);
        }

        actions.Children.Add(BuildGhostButton(Loc.T("编辑"), () => EditForward(rule)));
        actions.Children.Add(BuildGhostButton(Loc.T("删除"), () => DeleteForward(rule)));
        SpaceActions(actions);

        Grid.SetColumn(actions, 1);
        root.Children.Add(left);
        root.Children.Add(actions);
        card.Child = root;
        return card;
    }

    private static Control BuildForwardStatusLine(ForwardStatus status)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 7, 0, 0) };

        var dot = new Ellipse
        {
            Classes = { "statusDot" },
            Fill = ThemeLookup.Brush(status.State switch
            {
                ForwardState.Running => "OkBrush",
                ForwardState.Failed => "DangerBrush",
                ForwardState.Starting or ForwardState.Reconnecting => "WarnBrush",
                _ => "LineStrongBrush",
            }),
        };

        var text = ViewText.Plain(
            status.State switch
            {
                ForwardState.Running => Loc.T($"运行中  {status.Detail}"),
                ForwardState.Starting => Loc.T("正在建立隧道…"),
                // 断开的原因要跟着显示:端口被占和链路被清掉,处置完全不同。
                ForwardState.Reconnecting => Loc.T($"重连中  {status.Detail} · {status.Error}"),
                ForwardState.Failed => Loc.T($"启动失败:{status.Error}"),
                _ => Loc.T("未启动"),
            },
            11, status.State == ForwardState.Failed ? "DangerBrush" : "TextFaintBrush");
        text.Margin = new Thickness(5, 0, 0, 0);

        row.Children.Add(dot);
        row.Children.Add(text);
        return row;
    }

    private async void StartForward(ForwardRule rule)
    {
        var device = ForwardStore.Instance.FindDevice(rule);
        if (device is null)
            return;

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        var password = DeviceStore.ReadPassword(device);
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password)))
        {
            var asked = await PasswordPrompt.TryAskAsync(owner, device);
            if (asked is null)
                return;
            password = asked;
        }

        var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
        if (hasKey && string.IsNullOrEmpty(keyPassphrase))
        {
            var asked = await PasswordPrompt.TryAskKeyPassphraseAsync(owner, device);
            if (asked is null)
                return;
            keyPassphrase = asked;
        }

        // 建连 + 认证要几百毫秒到十几秒,放后台跑;状态变化会经 ForwardRunner.Changed 回来。
        _ = Task.Run(() => ForwardRunner.Instance.Start(rule, device, password ?? "", keyPassphrase, HostKeyPrompt.Confirm));
        if (CurrentSection == VaultSection.PortForwarding)
            RenderForwardsPageRefresh();
    }

    private async void EditForward(ForwardRule rule)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (!await ForwardDialog.TryAskAsync(owner, rule))
            return;

        // 规则改完不会自动换隧道:旧连接还按旧参数在跑,必须让用户主动停一下。
        var running = ForwardRunner.Instance.Status(rule.Id).State
            is ForwardState.Running or ForwardState.Starting or ForwardState.Reconnecting;

        if (CurrentSection != VaultSection.PortForwarding)
            return;
        RefreshForwards();

        if (running)
            ShowPageFlash(Loc.T("规则已保存。当前隧道仍按旧参数运行,先停再启动才会生效。"), null);
    }

    private async void DeleteForward(ForwardRule rule)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        var message = Loc.T($"删除规则「{rule.Name}」?\n\n正在运行的隧道会一并断开。");
        if (!await ConfirmDialog.AskAsync(owner, Loc.T("删除转发规则"), message))
            return;

        ForwardRunner.Instance.Stop(rule.Id);
        ForwardStore.Instance.Remove(rule);
        if (CurrentSection == VaultSection.PortForwarding)
            RefreshForwards();
    }

    private async void AddForward()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
            return;

        if (await ForwardDialog.TryAskAsync(owner, null) && CurrentSection == VaultSection.PortForwarding)
            RefreshForwards();
    }

    /// <summary>规则清单变了(增删改)之后重画,同时把工具栏上的计数刷新掉。</summary>
    private void RefreshForwards()
    {
        if (CurrentSection != VaultSection.PortForwarding)
            return;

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
