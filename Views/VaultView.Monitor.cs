using System.Windows;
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

        // 只有 SSH 能读 /proc,Telnet 只能看连通;远程桌面与串口根本没有可采的指标,
        // 留在表里只会多出几列永远空的“—”。
        var (collectable, excluded) = MonitorProbe.Split(devices);
        if (collectable.Count == 0)
        {
            RenderPlaceholder("没有可监控的主机",
                "监控只能采集 SSH 主机的系统指标。现在的设备都是远程桌面或串口,监控对它们不适用。");
            return;
        }

        PageHost.Children.Add(BuildMonitorTable(collectable, excluded));
    }

    private FrameworkElement BuildMonitorTable(IReadOnlyList<DeviceRecord> devices,
        IReadOnlyList<DeviceRecord> excluded)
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

        var note = ExcludedNote(excluded);
        if (note.Length > 0)
            stack.Children.Add(BuildExcludedNote(note));

        return stack;
    }

    /// <summary>表尾的灰字:被排除的设备按协议报个数,免得让人以为设备凭空少了。</summary>
    private static string ExcludedNote(IReadOnlyList<DeviceRecord> excluded)
    {
        var remote = excluded.Count(d => d.Protocol is HostProtocol.Rdp or HostProtocol.Vnc);
        var serial = excluded.Count(d => d.Protocol == HostProtocol.Serial);

        var parts = new List<string>();
        if (remote > 0)
            parts.Add($"{remote} 台 RDP/VNC");
        if (serial > 0)
            parts.Add($"{serial} 台串口");

        return parts.Count == 0 ? "" : $"另有 {string.Join("、", parts)}设备不参与指标采集";
    }

    private FrameworkElement BuildExcludedNote(string note)
    {
        var block = new TextBlock
        {
            Text = note,
            FontSize = 11,
            Margin = new Thickness(12, 8, 12, 2),
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        return block;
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
            Text = sample is null ? "" : StatusText(sample, device),
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        status.SetResourceReference(TextBlock.ForegroundProperty,
            sample is null ? "TextFaintBrush" : string.IsNullOrEmpty(sample.Note) ? "OkBrush" : "WarnBrush");
        Grid.SetColumn(status, 6);
        grid.Children.Add(status);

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
    /// 状态列说人话:Telnet 只测了端口,写“仅连通”而不是“正常” ——
    /// 后者会让人以为负载内存都看着呢。
    /// </summary>
    private static string StatusText(MonitorSample sample, DeviceRecord device) =>
        string.IsNullOrEmpty(sample.Note)
            ? device.MonitorScope == MonitorScope.Reachability ? "仅连通" : "正常"
            : sample.Note;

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
        if (_monitorBusy || device.MonitorScope == MonitorScope.None)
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

        // 只采能采的:远程桌面与串口既不做 SSH 也不会给表里添空行。
        var (collectable, _) = MonitorProbe.Split(DeviceStore.Instance.Devices);

        _monitorBusy = true;
        try
        {
            // 串行采:同时连十几台设备对老交换机不友好,而且密码提示也没法并发。
            foreach (var device in collectable)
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
