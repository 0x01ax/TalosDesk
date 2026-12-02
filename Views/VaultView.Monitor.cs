using System.Linq;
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

        var all = DeviceStore.Instance.Devices;
        if (all.Count == 0)
        {
            RenderPlaceholder("还没有主机",
                "监控的对象是主机清单里的设备。先去“主机”里加一台。");
            return;
        }

        // 只列采得动的:远程桌面与串口没有命令通道,排进来也只能是四列「—」。
        var devices = all.Where(d => d.Monitorable).ToList();
        if (devices.Count == 0)
        {
            RenderPlaceholder("没有可采集的主机", "监控只采 SSH/Telnet 设备。");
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
        // 移出监控的机器不挂旧数:旁边写着「不采集」却还摆着上次的延迟,只会让人读错。
        var sample = device.MonitorOn && _samples.TryGetValue(device.Id, out var cached) ? cached : null;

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

        var latency = NewMonitorCell(1, "—");
        var load = NewMonitorCell(2, "—");
        var memory = NewMonitorCell(3, "—");
        var disk = NewMonitorCell(4, "—");
        var at = NewMonitorCell(5, "—");
        grid.Children.Add(latency);
        grid.Children.Add(load);
        grid.Children.Add(memory);
        grid.Children.Add(disk);
        grid.Children.Add(at);

        var status = new TextBlock
        {
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        Grid.SetColumn(status, 6);
        grid.Children.Add(status);

        void Show(MonitorSample? s)
        {
            latency.Text = s?.Latency ?? "—";
            load.Text = s?.Load ?? "—";
            memory.Text = s?.Memory ?? "—";
            disk.Text = s?.Disk ?? "—";
            at.Text = s is null ? "—" : s.At.ToString("HH:mm:ss");
        }

        void ShowStatus()
        {
            status.Text = StatusText(device, sample);
            status.SetResourceReference(TextBlock.ForegroundProperty, StatusBrush(device, sample));
        }

        Show(sample);
        ShowStatus();

        // 行尾那个勾就是这一台的监控开关:能采的机器全部在这里自由勾选。
        var toggle = new CheckBox
        {
            Style = (Style)FindResource("CheckBoxItem"),
            IsChecked = device.MonitorOn,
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

            if (!device.MonitorOn)
            {
                _samples.Remove(device.Id);
                sample = null;
                Show(null);
            }

            // 只改这一行的呈现:整页重画会把滚动位置弹回顶部。
            ShowStatus();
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
        return row;
    }

    /// <summary>
    /// 状态列只在真出事时说话:未存密码、连不上、没拿到数据。
    /// 采集正常、没勾监控都是常态,不占字。
    /// </summary>
    private static string StatusText(DeviceRecord device, MonitorSample? sample) =>
        device.MonitorOn && !string.IsNullOrEmpty(sample?.Note) ? sample!.Note : "";

    /// <summary>状态列的颜色:只有采集失败才点亮告警色,其余归灰。</summary>
    private static string StatusBrush(DeviceRecord device, MonitorSample? sample) =>
        device.MonitorOn && !string.IsNullOrEmpty(sample?.Note) ? "WarnBrush" : "TextFaintBrush";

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
        // 表里只剩采得动的机器,批量只需给一个总开关;单台仍用行尾那个勾自由定。
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark"), PlacementTarget = anchor };
        menu.Items.Add(BuildMenuItem("全部纳入监控", () => SetMonitorOn(_ => true)));
        menu.Items.Add(BuildMenuItem("全部移出监控", () => SetMonitorOn(_ => false)));
        menu.IsOpen = true;
    }

    /// <summary>按谓词重设能采设备的监控开关;采不动的协议一律不碰。</summary>
    private void SetMonitorOn(Func<DeviceRecord, bool> want)
    {
        foreach (var device in DeviceStore.Instance.Devices)
        {
            if (!device.Monitorable)
                continue;

            device.MonitorEnabled = want(device);
            if (!device.MonitorOn)
                _samples.Remove(device.Id);
        }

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
        var block = NewMonitorCell(column, text);
        grid.Children.Add(block);
    }

    /// <summary>造一个格子但不入盘:行内要逐次改字(勾掉监控就抹回「—」),得留住引用。</summary>
    private TextBlock NewMonitorCell(int column, string text)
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
        return block;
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
