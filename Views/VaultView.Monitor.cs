using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Hosts;

namespace TalosDesk.Views;

/// <summary>
/// 监控页:把设备清单里每台主机采到的最后一份数据排成一张表。
/// 数据只存在内存里 —— 采样是即时动作,重启之后重新采。
/// </summary>
public partial class VaultView
{
    private readonly Dictionary<string, MonitorSample> _samples = new();
    private bool _monitorBusy;

    private void RenderMonitorPage()
    {
        PageHost.Children.Clear();

        var devices = DeviceStore.Instance.Devices;
        if (devices.Count == 0)
        {
            RenderPlaceholder("还没有主机",
                "监控的对象是主机清单里的设备。先去“主机”里加一台。");
            return;
        }

        PageHost.Children.Add(BuildMonitorTable(devices));
    }

    private FrameworkElement BuildMonitorTable(IReadOnlyList<DeviceRecord> devices)
    {
        var stack = new StackPanel();
        stack.Children.Add(BuildMonitorHeader());
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = (Brush)FindResource("LineBrush"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        foreach (var device in devices)
            stack.Children.Add(BuildMonitorRow(device));

        return stack;
    }

    private FrameworkElement BuildMonitorHeader()
    {
        var grid = NewMonitorGrid();
        grid.Margin = new Thickness(12, 0, 12, 6);

        AddMonitorCell(grid, 0, "主机");
        AddMonitorCell(grid, 1, "延迟");
        AddMonitorCell(grid, 2, "负载");
        AddMonitorCell(grid, 3, "内存");
        AddMonitorCell(grid, 4, "根分区");
        AddMonitorCell(grid, 5, "采样");
        AddMonitorCell(grid, 6, "");

        var guard = new TextBlock
        {
            Text = "监控",
            FontSize = 11.5,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        guard.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        Grid.SetColumn(guard, 7);
        grid.Children.Add(guard);
        return grid;
    }

    private FrameworkElement BuildMonitorRow(DeviceRecord device)
    {
        _samples.TryGetValue(device.Id, out var sample);

        var name = new TextBlock
        {
            Text = DisplayName(device),
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var target = new TextBlock
        {
            Text = $"{device.Target}:{device.Port}",
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
        };
        target.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var titleStack = new StackPanel();
        titleStack.Children.Add(name);
        titleStack.Children.Add(target);

        var grid = NewMonitorGrid();
        grid.Children.Add(titleStack);

        AddMonitorCell(grid, 1, sample?.Latency ?? "—");
        AddMonitorCell(grid, 2, sample?.Load ?? "—");
        AddMonitorCell(grid, 3, sample?.Memory ?? "—");
        AddMonitorCell(grid, 4, sample?.Disk ?? "—");
        AddMonitorCell(grid, 5, sample is null ? "—" : sample.At.ToString("HH:mm:ss"));

        var status = new TextBlock
        {
            Text = StatusText(device, sample),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        status.SetResourceReference(TextBlock.ForegroundProperty, StatusBrush(device, sample));
        Grid.SetColumn(status, 6);
        grid.Children.Add(status);

        // 行尾那个勾就是这一台的监控开关。串口开了也采不动,所以直接禁掉。
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            IsChecked = device.MonitorOn,
            IsEnabled = device.MonitorScope != MonitorScope.None,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, $"监控 {DisplayName(device)}");
        toggle.Click += (_, e) =>
        {
            // 别让这一下顺着行冒上去再触发一次“点行采这一台”。
            e.Handled = true;
            device.MonitorEnabled = toggle.IsChecked == true;
            DeviceStore.Instance.Save();

            // 只改这一行的状态字:整页重画会把滚动位置弹回顶部。
            status.Text = StatusText(device, sample);
            status.SetResourceReference(TextBlock.ForegroundProperty, StatusBrush(device, sample));
        };
        Grid.SetColumn(toggle, 7);
        grid.Children.Add(toggle);

        var row = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 4),
            CornerRadius = new CornerRadius(2),
            Child = grid,
            Cursor = Cursors.Hand,
        };
        row.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        row.MouseLeftButtonUp += (_, _) => _ = CollectOneAsync(device);
        row.ToolTip = "点一下重新采这一台";
        return row;
    }

    /// <summary>
    /// 状态列说人话:没勾监控就是“不采集”,串口是“不适用”;
    /// Telnet/VNC/RDP 只测了端口,写“仅连通”而不是“正常” ——
    /// 后者会让人以为负载内存都看着呢。
    /// </summary>
    private static string StatusText(DeviceRecord device, MonitorSample? sample)
    {
        if (!device.MonitorOn)
            return "不采集";
        if (device.MonitorScope == MonitorScope.None)
            return "不适用";
        if (sample is null)
            return "";
        if (!string.IsNullOrEmpty(sample.Note))
            return sample.Note;
        return device.MonitorScope == MonitorScope.Reachability ? "仅连通" : "正常";
    }

    /// <summary>状态列的颜色:没勾、采不动、还没采都归灰,采到了正常才点亮。</summary>
    private static string StatusBrush(DeviceRecord device, MonitorSample? sample)
    {
        if (!device.MonitorOn || device.MonitorScope == MonitorScope.None || sample is null)
            return "TextFaintBrush";
        return string.IsNullOrEmpty(sample.Note) ? "OkBrush" : "WarnBrush";
    }

    // ---- 批量设定 ----

    /// <summary>工具栏上的「批量设定」:整张清单一次改口径;单台还是用行尾那个勾。</summary>
    private Button BuildMonitorBatchButton()
    {
        var button = BuildGhostButton("批量设定", () => { });
        button.Click += (_, _) => ShowMonitorBatchMenu(button);
        return button;
    }

    private void ShowMonitorBatchMenu(Button anchor)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = anchor };
        menu.Items.Add(BuildMenuItem("全部纳入监控", () => SetMonitorOn(_ => true)));
        menu.Items.Add(BuildMenuItem("全部移出监控", () => SetMonitorOn(_ => false)));
        menu.Items.Add(new Separator());
        menu.Items.Add(BuildMenuItem("只纳入 SSH", () => SetMonitorOn(d => d.Protocol == HostProtocol.Ssh)));
        menu.Items.Add(BuildMenuItem("只纳入 SSH 与 Telnet",
            () => SetMonitorOn(d => d.Protocol is HostProtocol.Ssh or HostProtocol.Telnet)));
        menu.IsOpen = true;
    }

    /// <summary>按谓词重设每台的监控开关。串口开了也采不动,一律不给点亮。</summary>
    private void SetMonitorOn(Func<DeviceRecord, bool> want)
    {
        foreach (var device in DeviceStore.Instance.Devices)
            device.MonitorEnabled = want(device) && device.MonitorScope != MonitorScope.None;

        DeviceStore.Instance.Save();
        if (CurrentSection == VaultSection.Monitor)
            RenderMonitorPage();
    }

    private static Grid NewMonitorGrid()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 180 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(66) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(148) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(128) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(48) });
        return grid;
    }

    private void AddMonitorCell(Grid grid, int column, string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, column == 0 ? "TextFaintBrush" : "TextDimBrush");
        Grid.SetColumn(block, column);
        grid.Children.Add(block);
    }

    // ---- 采集 ----

    private async Task CollectOneAsync(DeviceRecord device)
    {
        if (_monitorBusy || !device.MonitorOn || device.MonitorScope == MonitorScope.None)
            return;

        _monitorBusy = true;
        try
        {
            var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
            var password = DeviceStore.ReadPassword(device);
            var owner = Window.GetWindow(this);
            if (owner is not null &&
                (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password))) &&
                !PasswordPrompt.TryAsk(owner, device, out password))
            {
                return;
            }

            var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
            if (owner is not null && hasKey && string.IsNullOrEmpty(keyPassphrase) &&
                !PasswordPrompt.TryAskKeyPassphrase(owner, device, out keyPassphrase))
            {
                return;
            }

            var sample = await Task.Run(() => MonitorProbe.Collect(device, password, keyPassphrase: keyPassphrase));
            _samples[device.Id] = sample;
            RenderMonitorPage();
        }
        finally
        {
            _monitorBusy = false;
        }
    }

    private async Task CollectAllAsync()
    {
        if (_monitorBusy)
            return;

        // 只采勾了监控的:远程桌面/串口默认不在队列里。
        var queue = MonitorProbe.Queue(DeviceStore.Instance.Devices);

        _monitorBusy = true;
        try
        {
            // 串行采:同时连十几台设备对老交换机不友好,而且密码提示也没法并发。
            foreach (var device in queue)
            {
                var password = DeviceStore.ReadPassword(device);
                try
                {
                    _samples[device.Id] = await Task.Run(() => MonitorProbe.Collect(device, password,
                        keyPassphrase: DeviceStore.ReadKeyPassphrase(device)));
                }
                catch (Exception ex)
                {
                    // 单台出事(配置怪、底层库抛东西)只算它自己失败,后面几台照采。
                    _samples[device.Id] = MonitorProbe.Unavailable(device, ex.Message);
                }
            }

            if (CurrentSection == VaultSection.Monitor)
                RenderMonitorPage();
        }
        finally
        {
            _monitorBusy = false;
        }
    }
}
