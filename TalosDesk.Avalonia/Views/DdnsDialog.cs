using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.TalosLink;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// DDNS 配置弹窗:方式下拉 + 公共字段(域名、外部端口)+ 按服务商动态生成的凭据字段,
/// 底部展示最近一次检测/更新结果。保存并更新 / 立即更新 / 取消。
/// 凭据只在本弹窗与加密存储/请求之间流动,不写 preferences.json,也不进日志。
/// </summary>
internal sealed class DdnsDialog : Window
{
    private readonly TalosDdnsUpdater _updater;
    private readonly ComboBox _providerBox = new()
    {
        Classes = { "fieldCombo" },
        Height = 34,
        HorizontalAlignment = HorizontalAlignment.Stretch,
    };
    private readonly TextBox _hostnameBox = new() { Classes = { "field" }, Height = 34 };
    private readonly TextBox _portBox = new() { Classes = { "field" }, Height = 34 };
    private readonly StackPanel _fieldsHost = new();
    private readonly TextBlock _result = new()
    {
        TextWrapping = TextWrapping.Wrap,
        FontSize = 10.5,
        Foreground = ThemeLookup.Brush("TextDimBrush"),
        Margin = new Thickness(0, 14, 0, 0),
    };
    private readonly Button _update = new() { Content = Loc.T("立即更新"), Classes = { "dialog" } };
    private readonly Button _save = new() { Content = Loc.T("保存并更新"), Classes = { "primary" } };

    private readonly List<(TalosDdnsField Field, TextBox Box)> _boxes = new();
    private readonly Dictionary<string, Dictionary<string, string>> _credentialCache = new(StringComparer.Ordinal);
    private IDdnsProvider _provider;
    private bool _syncingProvider, _closed;

    /// <summary>用户是否点了「保存并更新」。</summary>
    public bool Saved { get; private set; }

    public DdnsDialog(TalosDdnsUpdater updater)
    {
        _updater = updater;
        var config = updater.Config;
        _provider = TalosDdnsProviders.Get(config.ProviderId);

        Title = Loc.T("DDNS 配置");
        Width = 420;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var bar = new ChromeBar { ShowMaximize = false };
        root.Children.Add(bar);
        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        _syncingProvider = true;
        _providerBox.ItemsSource = TalosDdnsProviders.All.Select(p => Loc.T(p.DisplayName)).ToList();
        _providerBox.SelectedIndex = TalosDdnsProviders.All.ToList().IndexOf(_provider);
        _syncingProvider = false;

        _hostnameBox.Text = config.Hostname;
        _hostnameBox.PlaceholderText = Loc.T("例如 home.example.com");
        _portBox.Text = config.ExternalPort.ToString(CultureInfo.InvariantCulture);

        AddLabeled(body, Loc.T("方式"), _providerBox, first: true);
        AddLabeled(body, Loc.T("域名"), _hostnameBox);
        AddLabeled(body, Loc.T("外部端口"), _portBox);
        body.Children.Add(_fieldsHost);
        RebuildFields();

        body.Children.Add(_result);

        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"), Margin = new Thickness(0, 16, 0, 0) };
        _update.HorizontalAlignment = HorizontalAlignment.Left;
        buttons.Children.Add(_update);
        var cancel = new Button { Content = Loc.T("取消"), Classes = { "dialog" }, Margin = new Thickness(0, 0, 6, 0) };
        Grid.SetColumn(cancel, 1);
        buttons.Children.Add(cancel);
        Grid.SetColumn(_save, 2);
        buttons.Children.Add(_save);
        body.Children.Add(buttons);

        Content = root;

        _providerBox.SelectionChanged += (_, _) => OnProviderChanged();
        _update.Click += (_, _) =>
        {
            if (!SaveConfig(out var error))
            {
                _result.Text = error;
                return;
            }

            _ = _updater.RefreshAsync();
        };
        _save.Click += (_, _) =>
        {
            if (!SaveConfig(out var error))
            {
                _result.Text = error;
                return;
            }

            Saved = true;
            _ = _updater.RefreshAsync();
            Close();
        };
        cancel.Click += (_, _) => Close();

        // Esc 取消;不接管回车:输入框/下拉框里的回车各有原生含义。
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key != Key.Escape)
                return;
            e.Handled = true;
            Close();
        }, RoutingStrategies.Tunnel);

        _updater.StatusChanged += OnStatusChanged;
        Closed += (_, _) =>
        {
            _closed = true;
            _updater.StatusChanged -= OnStatusChanged;
        };

        RefreshResult();
        // 打开配置弹窗时补充一次检测/更新(未配置域名时不发请求)。
        if (updater.Config.Configured)
            _ = updater.RefreshAsync();
    }

    private static void AddLabeled(StackPanel host, string label, Control field, bool first = false)
    {
        host.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Margin = new Thickness(0, first ? 0 : 12, 0, 6),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        });
        host.Children.Add(field);
    }

    private void OnProviderChanged()
    {
        if (_syncingProvider)
            return;
        var index = _providerBox.SelectedIndex;
        var all = TalosDdnsProviders.All;
        if (index < 0 || index >= all.Count)
            return;
        var next = all[index];
        if (ReferenceEquals(next, _provider))
            return;
        CaptureCredentials();
        _provider = next;
        RebuildFields();
    }

    private void CaptureCredentials()
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, box) in _boxes)
        {
            var text = (box.Text ?? "").Trim();
            if (text.Length > 0)
                values[field.Key] = text;
        }

        _credentialCache[_provider.Id] = values;
    }

    private void RebuildFields()
    {
        _fieldsHost.Children.Clear();
        _boxes.Clear();

        var config = _updater.Config;
        _credentialCache.TryGetValue(_provider.Id, out var savedValues);
        if (savedValues is null && string.Equals(_provider.Id, config.ProviderId, StringComparison.OrdinalIgnoreCase))
            savedValues = config.Credentials;

        foreach (var field in _provider.Fields)
        {
            var labelText = Loc.T(field.Label);
            _fieldsHost.Children.Add(new TextBlock
            {
                Text = labelText,
                FontSize = 10.5,
                Margin = new Thickness(0, 12, 0, 6),
                Foreground = ThemeLookup.Brush("TextDimBrush"),
            });

            var box = new TextBox
            {
                Classes = { "field" },
                Height = 34,
                Text = savedValues is not null && savedValues.TryGetValue(field.Key, out var value) ? value : "",
            };
            if (field.Placeholder.Length > 0)
                box.PlaceholderText = Loc.T(field.Placeholder);
            if (field.Secret)
                box.PasswordChar = '•';
            AutomationProperties.SetName(box, labelText);
            _fieldsHost.Children.Add(box);
            _boxes.Add((field, box));
        }

        _fieldsHost.IsVisible = _provider.Fields.Count > 0;
    }

    private bool TryBuildConfig(out TalosDdnsConfig config, out string error)
    {
        config = _updater.Config;
        error = "";

        var hostname = TalosDdnsConfig.NormalizeHostname(_hostnameBox.Text);
        if (hostname.Length == 0)
        {
            error = Loc.T("请输入有效的域名");
            return false;
        }

        if (!TalosDdnsConfig.TryParsePort(_portBox.Text, out var port))
        {
            error = Loc.T("端口需要是 1-65535 之间的数字");
            return false;
        }

        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, box) in _boxes)
        {
            var value = (box.Text ?? "").Trim();
            if (value.Length > 0)
                credentials[field.Key] = value;
        }

        config = _updater.Config with
        {
            ProviderId = _provider.Id,
            Hostname = hostname,
            ExternalPort = port,
            Credentials = credentials,
        };
        return true;
    }

    private bool SaveConfig(out string error)
    {
        if (!TryBuildConfig(out var config, out error))
            return false;

        try
        {
            TalosDdnsStore.Save(config);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.Security.Cryptography.CryptographicException)
        {
            error = ex.Message;
            return false;
        }

        _updater.UpdateConfig(config);
        return true;
    }

    private void OnStatusChanged(TalosDdnsStatus status)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed)
                return;
            RefreshResult();
        });
    }

    private void RefreshResult()
    {
        if (_closed)
            return;

        var status = _updater.Status;
        if (status.State == TalosDdnsState.NotConfigured && status.CheckedAt is null)
        {
            _result.Text = Loc.T("尚未检测");
            return;
        }

        var lines = new List<string>
        {
            Loc.T("当前公网 IP") + "：" + (status.PublicIp.Length > 0 ? status.PublicIp : "—"),
            Loc.T("更新时间") + "：" + (status.UpdatedAt is { } updated ? updated.LocalDateTime.ToString("HH:mm:ss") : "—"),
            Loc.T("DNS 解析") + "：" + (status.DnsMatched switch
            {
                true => Loc.T("一致"),
                false => Loc.T("不一致"),
                _ => "—",
            }),
        };
        if (status.State == TalosDdnsState.Updating)
            lines.Add(Loc.T("更新中"));
        if (status.Message.Length > 0)
            lines.Add(Loc.T("原因") + "：" + status.Message);

        _result.Text = string.Join("\n", lines);
    }
}
