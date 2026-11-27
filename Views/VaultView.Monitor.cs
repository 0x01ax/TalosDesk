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
            Text = sample is null ? "" : string.IsNullOrEmpty(sample.Note) ? "正常" : sample.Note,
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
        if (_monitorBusy)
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

        _monitorBusy = true;
        try
        {
            // 串行采:同时连十几台设备对老交换机不友好,而且密码提示也没法并发。
            foreach (var device in DeviceStore.Instance.Devices.ToList())
            {
                var password = DeviceStore.ReadPassword(device);
                var sample = await Task.Run(() => MonitorProbe.Collect(device, password,
                    keyPassphrase: DeviceStore.ReadKeyPassphrase(device)));
                _samples[device.Id] = sample;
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
