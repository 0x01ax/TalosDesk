using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Controls;

/// <summary>选一台已保存的 SSH 主机,只用指定私钥试登录。</summary>
internal sealed class KeyProbeDialog : Window
{
    private readonly KeyRecord _key;
    private readonly ListBox _hosts;
    private readonly Button _start;
    private readonly TextBox _status;
    private CancellationTokenSource? _cts;
    private bool _busy;
    private bool _closed;

    public KeyProbeDialog(KeyRecord key, IReadOnlyList<DeviceRecord> devices)
    {
        _key = key;
        Title = Loc.T("试登录");
        Width = 460;
        Height = 420;
        MinWidth = 380;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(new ChromeBar { ShowMaximize = false });

        var body = new Grid { Margin = new Thickness(20, 12, 20, 16) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var summary = string.IsNullOrWhiteSpace(key.Summary) ? Loc.T("未知类型") : key.Summary;
        var keyLine = ViewText.Plain($"{key.DisplayName} · {summary}", 12, "TextDimBrush", wrap: false);
        keyLine.Margin = new Thickness(0, 0, 0, 8);
        body.Children.Add(keyLine);

        _hosts = new ListBox
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 8),
        };
        AutomationProperties.SetName(_hosts, Loc.T("选择主机"));
        foreach (var device in devices)
            _hosts.Items.Add(BuildHostItem(device));
        Grid.SetRow(_hosts, 1);
        body.Children.Add(_hosts);

        _status = ViewText.Plain("", 11.5, "TextDimBrush");
        _status.IsVisible = false;
        Grid.SetRow(_status, 2);
        body.Children.Add(_status);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        Grid.SetRow(buttons, 3);
        body.Children.Add(buttons);

        var cancel = new Button
        {
            Classes = { "dialog" },
            Content = Loc.T("取消"),
        };
        cancel.Click += (_, _) => Close();
        buttons.Children.Add(cancel);

        _start = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("开始测试"),
            Margin = new Thickness(6, 0, 0, 0),
        };
        AutomationProperties.SetName(_start, Loc.T("开始测试"));
        _start.Click += (_, _) => _ = ProbeAsync();
        buttons.Children.Add(_start);

        _hosts.SelectionChanged += (_, _) => UpdateStart();
        if (devices.Count > 0)
            _hosts.SelectedIndex = 0;
        UpdateStart();

        Content = root;

        Opened += (_, _) => _hosts.Focus();
        Closed += (_, _) =>
        {
            _closed = true;
            _cts?.Cancel();
        };
        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);
    }

    private static ListBoxItem BuildHostItem(DeviceRecord device)
    {
        var text = new StackPanel { Margin = new Thickness(12, 9) };
        var title = ViewText.Plain(string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name, 12.5,
            wrap: false);
        title.FontWeight = FontWeight.SemiBold;
        text.Children.Add(title);

        var target = ViewText.Plain($"{device.Target}:{device.Port}", 11, "TextFaintBrush", mono: true,
            wrap: false);
        target.Margin = new Thickness(0, 3, 0, 0);
        text.Children.Add(target);

        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(1),
            Child = text,
        };
        return new ListBoxItem
        {
            Content = card,
            Tag = device,
            Padding = new Thickness(0),
            Margin = new Thickness(0, 0, 0, 6),
            Background = Brushes.Transparent,
        };
    }

    private void UpdateStart()
    {
        if (_start is null)
            return;
        _start.IsEnabled = !_busy && _hosts.SelectedItem is ListBoxItem { Tag: DeviceRecord };
    }

    private async Task ProbeAsync()
    {
        if (_busy || _hosts.SelectedItem is not ListBoxItem { Tag: DeviceRecord device })
            return;

        _busy = true;
        UpdateStart();
        SetStatus(Loc.T("正在测试…"), "TextDimBrush");

        using var cts = new CancellationTokenSource();
        _cts = cts;
        try
        {
            var port = device.Port > 0 ? device.Port : 22;
            var options = new SshConnectOptions
            {
                Host = device.Host,
                Port = port,
                User = device.User,
                KeyPath = _key.Path,
                KeyPassphrase = "",
                Password = "",
                VerifyHostKey = device.VerifyHostKey,
                KnownFingerprint = KnownHosts.Get(device.Host, port),
                Proxy = ProxyStore.Instance.Find(device.ProxyId),
                Timeout = TimeSpan.FromSeconds(15),
            };

            var result = await Task.Run(() => SshConnection.ProbePublicKey(options, AppLog.Write, cts.Token),
                cts.Token);
            if (_closed || cts.IsCancellationRequested)
                return;

            SetStatus(DescribeResult(result, device),
                result.Outcome == SshKeyProbeOutcome.Accepted ? "OkBrush" : "DangerBrush");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 关窗取消
        }
        catch (Exception ex)
        {
            if (!_closed)
                SetStatus(ex.Message, "DangerBrush");
        }
        finally
        {
            if (ReferenceEquals(_cts, cts))
                _cts = null;
            _busy = false;
            if (!_closed)
                UpdateStart();
        }
    }

    private static string DescribeResult(SshKeyProbeResult result, DeviceRecord device)
    {
        switch (result.Outcome)
        {
            case SshKeyProbeOutcome.Accepted:
                return Loc.T($"登录成功: {device.Target}");
            case SshKeyProbeOutcome.Rejected:
                return Loc.T("服务端拒绝了这把密钥");
            case SshKeyProbeOutcome.AuthNotRequired:
                return Loc.T("服务端允许免认证,没有用到这把密钥");
            default:
                if (result.Methods.Length == 0)
                    return Loc.T("服务端没有给出可用的认证方式");
                var methods = string.Join(", ", result.Methods);
                return Loc.T($"服务端未提供公钥认证: {methods}");
        }
    }

    private void SetStatus(string text, string brushKey)
    {
        _status.Text = text;
        _status.Foreground = ThemeLookup.Brush(brushKey);
        _status.IsVisible = text.Length > 0;
    }
}
