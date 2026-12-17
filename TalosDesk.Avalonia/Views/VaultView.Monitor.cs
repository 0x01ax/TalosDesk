using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TalosDesk.Hosts;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 监控页:把设备清单里每台主机采到的最后一份数据排成一张表。
/// 数据只存在内存里 —— 采样是即时动作,重启之后重新采。
/// 对齐 WPF 壳 Views/VaultView.Monitor.cs。
/// </summary>
public partial class VaultView
{
    private readonly Dictionary<string, MonitorSample> _samples = new();
    private bool _monitorBusy;
    private Popup? _batchPopup;

    private void RenderMonitorPage()
    {
        PageHost.Children.Clear();

        var all = DeviceStore.Instance.Devices;
        if (all.Count == 0)
        {
            RenderPlaceholder(Loc.T("还没有主机"),
                Loc.T("监控的对象是主机清单里的设备。先去“主机”里加一台。"));
            return;
        }

        // 只列采得动的:远程桌面与串口没有命令通道,排进来也只能是四列「—」。
        var devices = all.Where(d => d.Monitorable).ToList();
        if (devices.Count == 0)
        {
            RenderPlaceholder(Loc.T("没有可采集的主机"), Loc.T("监控只采 SSH/Telnet 设备。"));
            return;
        }

        PageHost.Children.Add(BuildMonitorTable(devices));
    }

    private Control BuildMonitorTable(IReadOnlyList<DeviceRecord> devices)
    {
        var stack = new StackPanel();
        stack.Children.Add(BuildMonitorHeader());
        stack.Children.Add(new Border
        {
            Height = 1,
            Background = ThemeLookup.Brush("LineBrush"),
            Margin = new Thickness(0, 0, 0, 4),
        });

        foreach (var device in devices)
            stack.Children.Add(BuildMonitorRow(device));

        return stack;
    }

    private Control BuildMonitorHeader()
    {
        var grid = NewMonitorGrid();
        grid.Margin = new Thickness(12, 0, 12, 6);

        AddMonitorCell(grid, 0, Loc.T("主机"));
        AddMonitorCell(grid, 1, Loc.T("延迟"));
        AddMonitorCell(grid, 2, Loc.T("负载"));
        AddMonitorCell(grid, 3, Loc.T("内存"));
        AddMonitorCell(grid, 4, Loc.T("根分区"));
        AddMonitorCell(grid, 5, Loc.T("采样"));
        AddMonitorCell(grid, 6, "");

        var guard = ViewText.Plain(Loc.T("监控"), 11.5, "TextFaintBrush", wrap: false);
        guard.HorizontalAlignment = HorizontalAlignment.Right;
        guard.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(guard, 7);
        grid.Children.Add(guard);
        return grid;
    }

    private Control BuildMonitorRow(DeviceRecord device)
    {
        // 移出监控的机器不挂旧数:旁边写着「不采集」却还摆着上次的延迟,只会让人读错。
        var sample = device.MonitorOn && _samples.TryGetValue(device.Id, out var cached) ? cached : null;

        var name = ViewText.Plain(DisplayName(device), 12.5, wrap: false);
        name.FontWeight = FontWeight.SemiBold;

        var target = ViewText.Plain($"{device.Target}:{device.Port}", 10.5, "TextFaintBrush", wrap: false);
        target.Margin = new Thickness(0, 2, 0, 0);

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

        var status = ViewText.Plain("", 11, "TextFaintBrush", wrap: false);
        status.VerticalAlignment = VerticalAlignment.Center;
        status.HorizontalAlignment = HorizontalAlignment.Right;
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
            status.Foreground = ThemeLookup.Brush(StatusBrush(device, sample));
        }

        Show(sample);
        ShowStatus();

        // 行尾那个勾就是这一台的监控开关:能采的机器全部在这里自由勾选。
        var toggle = new CheckBox
        {
            Classes = { "checkItem" },
            IsChecked = device.MonitorOn,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(toggle, Loc.T($"监控 {DisplayName(device)}"));
        toggle.IsCheckedChanged += (_, _) =>
        {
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
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = ThemeLookup.Brush("BgElevBrush"),
        };
        row.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left)
                return;

            // 别让这一下顺着行冒上去再触发一次“点行采这一台”。
            if (InsideCheckBox(e.Source as Visual))
                return;

            _ = CollectOneAsync(device);
        };
        return row;
    }

    private static bool InsideCheckBox(Visual? visual)
    {
        while (visual is not null)
        {
            if (visual is CheckBox)
                return true;
            visual = visual.GetVisualParent();
        }

        return false;
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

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
        Button? button = null;
        button = BuildGhostButton(Loc.T("批量设定"), () =>
        {
            if (button is not null)
                ShowMonitorBatchMenu(button);
        });
        button.Margin = new Thickness(0, 0, 6, 0);
        return button;
    }

    private void ShowMonitorBatchMenu(Button anchor)
    {
        CloseMonitorBatchMenu();

        // 表里只剩采得动的机器,批量只需给一个总开关;单台仍用行尾那个勾自由定。
        var stack = new StackPanel { Orientation = Orientation.Vertical };
        stack.Children.Add(BuildMonitorMenuEntry(Loc.T("全部纳入监控"), () => SetMonitorOn(_ => true)));
        stack.Children.Add(BuildMonitorMenuEntry(Loc.T("全部移出监控"), () => SetMonitorOn(_ => false)));

        var panel = new Border
        {
            Classes = { "menuPopup" },
            MinWidth = 156,
            Child = stack,
        };

        var popup = new Popup
        {
            // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
            Child = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12),
                Child = panel,
            },
            PlacementTarget = anchor,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (ReferenceEquals(_batchPopup, popup))
                _batchPopup = null;
            PopupHost.Children.Remove(popup);
        };

        _batchPopup = popup;
        PopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    private Button BuildMonitorMenuEntry(string text, Action action)
    {
        var button = new Button
        {
            Classes = { "menuEntry" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 1, 0, 1),
            Content = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                Classes = { "menuText" },
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        button.Click += (_, _) =>
        {
            CloseMonitorBatchMenu();
            action();
        };
        return button;
    }

    private void CloseMonitorBatchMenu()
    {
        var popup = _batchPopup;
        _batchPopup = null;
        if (popup is null)
            return;

        popup.IsOpen = false;
        PopupHost.Children.Remove(popup);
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
    private static TextBox NewMonitorCell(int column, string text)
    {
        var block = ViewText.Plain(text, 11.5, column == 0 ? "TextFaintBrush" : "TextDimBrush", wrap: false);
        block.VerticalAlignment = VerticalAlignment.Center;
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
            var owner = TopLevel.GetTopLevel(this) as Window;
            if (owner is not null &&
                (string.IsNullOrWhiteSpace(device.User) || (!hasKey && string.IsNullOrEmpty(password))))
            {
                var asked = await PasswordPrompt.TryAskAsync(owner, device);
                if (asked is null)
                    return;
                password = asked;
            }

            var keyPassphrase = DeviceStore.ReadKeyPassphrase(device);
            if (owner is not null && hasKey && string.IsNullOrEmpty(keyPassphrase))
            {
                var asked = await PasswordPrompt.TryAskKeyPassphraseAsync(owner, device);
                if (asked is null)
                    return;
                keyPassphrase = asked;
            }

            var sample = await Task.Run(() => MonitorProbe.Collect(device, password, keyPassphrase: keyPassphrase));
            _samples[device.Id] = sample;
            if (CurrentSection == VaultSection.Monitor)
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
