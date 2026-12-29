using System.IO.Ports;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TalosDesk.Net;
using TalosDesk.TalosLink;
using TalosDesk.Theming;
using TalosDesk.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Hosts;

/// <summary>
/// 快速连接对话框。
///
/// 【一页两个通道】
/// 左栏是已保存的主机:打字即时过滤,点一行/回车就直接连(单子交出去,调用方去建会话)。
/// 右栏是现填一台的表单:填完按连接,连上之后由 <see cref="Save"/> 自动存进主机清单 ——
/// 没有「临时连接」了,连过的机器下次点一下就能再进。
///
/// 两个通道常驻,不分「先选、再点新地址」两步:换念头不用换页。
/// 主机清单上万台也只是左栏只画几十行,剩下的靠打字缩。
///
/// 密码先留在内存里,落盘只在 Save 里走 DPAPI,和新建主机的凭据同一条路。
/// </summary>
public partial class ManualConnectDialog : Window
{
    private HostProtocol _protocol = HostProtocol.Ssh;
    private CancellationTokenSource? _probeCts;
    private bool _probeRunning;
    private bool _talosViewOnly, _splittingTalos;

    public string Host => (HostBox.Text ?? "").Trim();
    public int Port { get; private set; } = 22;
    public int BaudRate { get; private set; } = 9600;
    public string User => (UserBox.Text ?? "").Trim();
    public string Password => SecretInput.Text ?? "";
    public string KeyPath => (KeyBox.Text ?? "").Trim();
    public string KeyPassphrase => KeyPassphraseInput.Text ?? "";
    public bool RememberKeyPassphrase => RememberKeyPassphraseCheck.IsChecked == true;
    public HostProtocol Protocol => _protocol;

    /// <summary>点了已保存主机的那一条:调用方拿它直接建会话。</summary>
    public DeviceRecord? SelectedDevice { get; private set; }

    public ManualConnectDialog() : this(HostProtocol.Ssh)
    {
    }

    /// <summary>
    /// 预置协议:shell 裸命令(只敲 ssh / rdp / com 这些)开弹窗时
    /// 直接落在对应协议页,不用用户再点一次页签。
    /// </summary>
    public ManualConnectDialog(HostProtocol preset)
    {
        InitializeComponent();

        // 单行框里敲回车/方向键/Esc:走隧道先于文本框处理,不然回车只会在框里换行走不到窗口。
        PickBox.AddHandler(KeyDownEvent, OnPickKeyDown, RoutingStrategies.Tunnel);

        _protocol = preset;
        ApplyProtocol();

        // 两个通道都在页面上:清单先列出来,焦点按预置协议给到该先去的地方 ——
        // 从 shell 裸命令(rdp / com / vnc ...)开的是要现填一台,光标就落在地址格;
        // 平时最多的是「连一台已经有的」,光标给到左栏的框。
        Opened += (_, _) =>
        {
            FilterPicker(string.Empty);
            if (_protocol == HostProtocol.Ssh)
                PickBox.Focus();
            else if (_protocol == HostProtocol.TalosLink)
                TalosCodeBox.Focus();
            else
                HostBox.Focus();
        };
    }

    private void OnPickSsh(object? sender, RoutedEventArgs e) => Pick(HostProtocol.Ssh);

    private void OnPickTelnet(object? sender, RoutedEventArgs e) => Pick(HostProtocol.Telnet);

    private void OnPickSerial(object? sender, RoutedEventArgs e) => Pick(HostProtocol.Serial);

    private void OnPickVnc(object? sender, RoutedEventArgs e) => Pick(HostProtocol.Vnc);

    private void OnPickRdp(object? sender, RoutedEventArgs e) => Pick(HostProtocol.Rdp);

    private void OnPickTalosLink(object? sender, RoutedEventArgs e) => Pick(HostProtocol.TalosLink);

    private void OnPickTalosControl(object? sender, RoutedEventArgs e)
    {
        _talosViewOnly = false;
        RefreshTalosPermission();
    }

    private void OnPickTalosView(object? sender, RoutedEventArgs e)
    {
        _talosViewOnly = true;
        RefreshTalosPermission();
    }

    private void RefreshTalosPermission()
    {
        TalosControlButton.Tag = _talosViewOnly ? null : "active";
        TalosViewButton.Tag = _talosViewOnly ? "active" : null;
    }

    /// <summary>整段粘贴共享信息时自动拆成地址、协助码与验证码。</summary>
    private void OnTalosInputChanged(object? sender, TextChangedEventArgs e)
    {
        if (_splittingTalos) return;
        var text = sender == TalosCodeBox ? TalosCodeBox.Text : sender == TalosVerifyBox ? TalosVerifyBox.Text : TalosAddressBox.Text;
        if (string.IsNullOrEmpty(text) || !TalosLinkView.TryParseSharedInfo(text, out var address, out var code, out var verify)) return;
        _splittingTalos = true;
        try
        {
            if (!string.Equals(TalosAddressBox.Text, address)) TalosAddressBox.Text = address;
            var formatted = TalosAssistCode.Format(code);
            if (!string.Equals(TalosCodeBox.Text, formatted)) TalosCodeBox.Text = formatted;
            if (verify.Length > 0 && !string.Equals(TalosVerifyBox.Text, verify)) TalosVerifyBox.Text = verify;
        }
        finally { _splittingTalos = false; }
    }

    private void Pick(HostProtocol protocol)
    {
        if (_protocol == protocol)
            return;

        _protocol = protocol;
        ApplyProtocol();
    }

    /// <summary>切协议时把界面改成对应的样子。端口默认值只在用户没改过时跳。</summary>
    private void ApplyProtocol()
    {
        ProtoSsh.Tag = _protocol == HostProtocol.Ssh ? "active" : null;
        ProtoTelnet.Tag = _protocol == HostProtocol.Telnet ? "active" : null;
        ProtoSerial.Tag = _protocol == HostProtocol.Serial ? "active" : null;
        ProtoVnc.Tag = _protocol == HostProtocol.Vnc ? "active" : null;
        ProtoRdp.Tag = _protocol == HostProtocol.Rdp ? "active" : null;
        ProtoTalosLink.Tag = _protocol == HostProtocol.TalosLink ? "active" : null;

        var serial = _protocol == HostProtocol.Serial;
        // VNC 只有密码,RDP 要「账号 + 密码」;TalosLink 只用协助码。
        var vnc = _protocol == HostProtocol.Vnc;
        var talos = _protocol == HostProtocol.TalosLink;

        HostLabel.Text = serial ? Loc.T("串口") : Loc.T("主机 / IP");
        HostGrid.IsVisible = !talos;
        PortPanel.IsVisible = !serial && !talos;
        ProbePanel.IsVisible = !serial && !talos;
        BaudPanel.IsVisible = serial;
        SerialListPanel.IsVisible = serial;
        UserPanel.IsVisible = !(serial || vnc || talos);
        SecretPanel.IsVisible = !(serial || talos);
        KeyPanel.IsVisible = _protocol == HostProtocol.Ssh;
        KeyPassphrasePanel.IsVisible = _protocol == HostProtocol.Ssh;
        TalosLinkPanel.IsVisible = talos;

        if (serial)
            RefreshSerialPorts();

        SecretLabel.Text = Loc.T("密码");

        // 只在原来那个值还是旧协议的默认值时换,用户手填过的端口不动。
        var text = (PortBox.Text ?? "").Trim();
        if (text.Length == 0 || text is "22" or "23" or "5900" or "3389" or "36971")
            PortBox.Text = _protocol switch
            {
                HostProtocol.Telnet => "23",
                HostProtocol.Vnc => "5900",
                HostProtocol.Rdp => "3389",
                HostProtocol.TalosLink => "36971",
                _ => "22",
            };

        ErrorText.IsVisible = false;
        CancelProbe();
        ClearProbeResult();
    }

    private void OnProbeInputChanged(object? sender, TextChangedEventArgs e)
    {
        CancelProbe();
        ClearProbeResult();
    }

    private async void OnProbe(object? sender, RoutedEventArgs e)
    {
        if (_probeRunning || _protocol == HostProtocol.Serial)
            return;

        var host = Host;
        if (host.Length == 0)
        {
            ShowProbeMessage(Loc.T("主机不能为空。"), "DangerBrush");
            return;
        }

        if (!int.TryParse((PortBox.Text ?? "").Trim(), out var port) || port is <= 0 or > 65535)
        {
            ShowProbeMessage(Loc.T("端口要是 1-65535 之间的数字。"), "DangerBrush");
            return;
        }

        CancelProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _probeRunning = true;
        ProbeButton.IsEnabled = false;
        ShowProbeMessage(Loc.T("正在检测 DNS 和 TCP 端口…"), "TextFaintBrush");

        try
        {
            var result = await NetworkProbe.RunAsync(host, port, NetworkProbe.DefaultTimeoutMs, cts.Token);
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
                return;
            ShowProbeMessage(result.Describe(),
                result.Status == NetworkProbeStatus.Succeeded ? "TextBrush" : "DangerBrush");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 用户改了地址、切了协议或关窗口:旧结果直接丢弃。
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_probeCts, cts))
                ShowProbeMessage(Loc.T($"检测失败:{ex.Message}"), "DangerBrush");
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
                _probeRunning = false;
                ProbeButton.IsEnabled = true;
            }
            cts.Dispose();
        }
    }

    private void CancelProbe() => _probeCts?.Cancel();

    private void ClearProbeResult()
    {
        if (ProbeResultText is null)
            return;
        ProbeResultText.Text = "";
        ProbeResultText.IsVisible = false;
    }

    private void ShowProbeMessage(string message, string brush)
    {
        ProbeResultText.Text = message;
        ProbeResultText.Foreground = ThemeLookup.Brush(brush);
        ProbeResultText.IsVisible = true;
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelProbe();
        base.OnClosed(e);
    }

    // ---- 已保存主机(左栏) ----

    /// <summary>左栏最多画几行:清单有上万台也只铺这么多,剩下的靠打字缩。</summary>
    private const int PickRowCap = 40;

    private readonly List<DeviceRecord> _pickMatches = new();
    private int _pickIndex;

    /// <summary>
    /// 框里敲的字清单里一台也没有:把这串当地址填进右栏表单,接着补账号密码。
    /// 不另铺一个空表单 —— 表单本来就在那儿,只差把地址递过去。
    /// </summary>
    private void SendToForm(string host)
    {
        HostBox.Text = host;
        HostBox.CaretIndex = host.Length;
        HostBox.Focus();
    }

    private void OnPickTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (PickHint is null)
            return;

        var text = PickBox.Text ?? "";
        PickHint.IsVisible = text.Length == 0;
        FilterPicker(text);
    }

    private void OnPickKeyDown(object? sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down:
                MovePick(1);
                e.Handled = true;
                break;
            case Key.Up:
                MovePick(-1);
                e.Handled = true;
                break;
            case Key.Enter:
                e.Handled = true;
                if (_pickMatches.Count > 0)
                    ConnectSaved(_pickMatches[Math.Min(_pickIndex, _pickMatches.Count - 1)]);
                else if ((PickBox.Text ?? "").Trim().Length > 0)
                    SendToForm((PickBox.Text ?? "").Trim());
                break;
            case Key.Escape:
                e.Handled = true;
                Close(false);
                break;
        }
    }

    private void MovePick(int delta)
    {
        if (_pickMatches.Count == 0)
            return;

        ApplyPickIndex((_pickIndex + delta + _pickMatches.Count) % _pickMatches.Count);
    }

    private void MovePickTo(int index) => ApplyPickIndex(index);

    /// <summary>高亮挪到某一台:一行亮、其余熄,并把它滚进可视区。</summary>
    private void ApplyPickIndex(int index)
    {
        if (_pickMatches.Count == 0)
            return;

        if (index == _pickIndex && PickRows.Children.Count == _pickMatches.Count)
            return;

        _pickIndex = index;
        for (var i = 0; i < PickRows.Children.Count; i++)
            if (PickRows.Children[i] is Border row)
                HighlightPickRow(row, i == _pickIndex);

        if (_pickIndex >= 0 && _pickIndex < PickRows.Children.Count
            && PickRows.Children[_pickIndex] is Border current)
            current.BringIntoView();
    }

    /// <summary>
    /// 按框里的字筛一遍。空字时列最近连过的那些 —— 常去的那几台就在最上面,
    /// 回车即连;打字时按名字/地址/分组/协议匹配,左栏里始终只有几十行。
    /// </summary>
    private void FilterPicker(string query)
    {
        _pickMatches.Clear();
        _pickMatches.AddRange(MatchDevices(query));
        _pickIndex = 0;
        RebuildPickRows();
    }

    private static IEnumerable<DeviceRecord> MatchDevices(string query)
    {
        var needle = query.Trim();
        return DeviceStore.Instance.Devices
            .Where(d => d.Host.Length > 0 || d.Protocol == HostProtocol.TalosLink)
            .Where(d => needle.Length == 0 || Matches(d, needle))
            .OrderByDescending(d => d.LastConnectedAt ?? DateTime.MinValue)
            .ThenBy(d => string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(PickRowCap);
    }

    private static bool Matches(DeviceRecord device, string needle) =>
        Contains(device.Name, needle) || Contains(device.Host, needle) || Contains(device.Target, needle)
        || Contains(device.Group, needle) || Contains(device.ProtocolName, needle);

    private static bool Contains(string? text, string needle) =>
        !string.IsNullOrEmpty(text) && text.Contains(needle, StringComparison.CurrentCultureIgnoreCase);

    private void RebuildPickRows()
    {
        PickRows.Children.Clear();

        // 一台都没有也要有个落点:空白一片会让人以为窗口没画完。
        if (_pickMatches.Count == 0)
        {
            var empty = new TextBox
            {
                Classes = { "selectable" },
                Text = Loc.T("没有匹配的主机"),
                FontSize = 10.5,
                Foreground = ThemeLookup.Brush("TextDimBrush"),
                Margin = new Thickness(10, 12, 10, 12),
                TextWrapping = TextWrapping.NoWrap,
            };
            PickRows.Children.Add(empty);
            return;
        }

        for (var i = 0; i < _pickMatches.Count; i++)
        {
            var index = i;
            var device = _pickMatches[i];
            var row = BuildPickRow(device);
            HighlightPickRow(row, index == _pickIndex);
            // 鼠标划过等同方向键移一行:高亮只有一处,回车连的就是亮着的那台。
            row.PointerEntered += (_, _) => MovePickTo(index);
            row.PointerPressed += (_, e) =>
            {
                if (e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                    ConnectSaved(device);
            };
            PickRows.Children.Add(row);
        }
    }

    private static void HighlightPickRow(Border row, bool on)
    {
        row.Background = ThemeLookup.Brush(on ? "AccentFillBrush" : "ButtonFaceBrush");
        row.BorderBrush = on ? ThemeLookup.Brush("AccentLineBrush") : Brushes.Transparent;
    }

    /// <summary>已保存主机行:参考图式的卡片行 —— 蓝底首字母块 + 名称/副标题 + 右箭头。</summary>
    private Border BuildPickRow(DeviceRecord device)
    {
        var avatar = new Border
        {
            Classes = { "hostAvatarBox" },
            Margin = new Thickness(0, 0, 11, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = device.Initial,
                Classes = { "hostAvatarText" },
            },
        };

        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name,
            FontSize = 11,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeLookup.Brush("TextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var meta = new TextBlock
        {
            Text = PickMeta(device),
            FontSize = 11,
            Margin = new Thickness(0, 2, 0, 0),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(title);
        texts.Children.Add(meta);

        var chevron = new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = 11,
            Height = 11,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Fill = Brushes.Transparent,
            Data = ThemeLookup.IconGeometry("IconChevronRight"),
            Stroke = ThemeLookup.Brush("TextFaintBrush"),
        };

        var content = new Grid();
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Grid.SetColumn(avatar, 0);
        Grid.SetColumn(texts, 1);
        Grid.SetColumn(chevron, 2);
        content.Children.Add(avatar);
        content.Children.Add(texts);
        content.Children.Add(chevron);

        var row = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 9, 11, 9),
            Margin = new Thickness(0, 3, 2, 3),
            Cursor = new Cursor(StandardCursorType.Hand),
            Background = ThemeLookup.Brush("ButtonFaceBrush"),
            BorderBrush = Brushes.Transparent,
            Child = content,
        };
        return row;
    }

    private static string PickMeta(DeviceRecord device)
    {
        var target = device.Protocol switch
        {
            HostProtocol.Serial => device.Host,
            HostProtocol.TalosLink => string.IsNullOrWhiteSpace(device.Host) ? Loc.T("局域网发现") : device.Host,
            _ => $"{device.Target}:{device.Port}",
        };
        return Loc.T($"{device.ProtocolName} · {target}");
    }

    /// <summary>点了/回车了一台:记录交出去,由调用方走常规的连接中枢。</summary>
    private void ConnectSaved(DeviceRecord device)
    {
        SelectedDevice = device;
        Close(true);
    }

    /// <summary>本机能看到的串口拼成一行胶囊,点一下填进口名。</summary>
    private void RefreshSerialPorts()
    {
        SerialListPanel.Children.Clear();

        var ports = SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name.Length)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ports.Length == 0)
        {
            var empty = new TextBox
            {
                Classes = { "selectable" },
                Text = Loc.T("没检测到串口"),
                FontSize = 10.5,
                Foreground = ThemeLookup.Brush("TextDimBrush"),
                TextWrapping = TextWrapping.NoWrap,
            };
            SerialListPanel.Children.Add(empty);
            return;
        }

        foreach (var port in ports)
        {
            var chip = new Button
            {
                Classes = { "viewTab" },
                Content = port,
                Margin = new Thickness(0, 0, 4, 0),
            };
            var name = port;
            chip.Click += (_, _) => HostBox.Text = name;
            SerialListPanel.Children.Add(chip);
        }
    }

    private async void OnBrowseKey(object? sender, RoutedEventArgs e)
    {
        try
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null)
                return;

            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Loc.T("选 SSH 私钥"),
                AllowMultiple = false,
                FileTypeFilter = new[]
                {
                    new FilePickerFileType(Loc.T("私钥文件")) { Patterns = new[] { "id_*", "*.pem", "*.key" } },
                    FilePickerFileTypes.All,
                },
            });

            var path = files.Count > 0 ? files[0].TryGetLocalPath() : null;
            if (!string.IsNullOrEmpty(path))
                KeyBox.Text = path;
        }
        catch (Exception ex)
        {
            AppLog.Write($"选择私钥文件失败: {ex.Message}");
        }
    }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (_protocol == HostProtocol.TalosLink)
        {
            ConfirmTalosLink();
            return;
        }

        if (Host.Length == 0)
        {
            Fail(_protocol == HostProtocol.Serial ? Loc.T("串口不能为空,比如 COM3") : Loc.T("主机不能为空"));
            return;
        }

        if (Host.Any(char.IsWhiteSpace))
        {
            Fail(Loc.T("主机里不能有空格"));
            return;
        }

        if (_protocol == HostProtocol.Serial)
        {
            if (!int.TryParse((BaudBox.Text ?? "").Trim(), out var baud) || baud is < 300 or > 921600)
            {
                Fail(Loc.T("波特率要是 300-921600 之间的数字"));
                return;
            }

            BaudRate = baud;
            Port = 0;
            Close(true);
            return;
        }

        if (!int.TryParse((PortBox.Text ?? "").Trim(), out var port) || port is <= 0 or > 65535)
        {
            Fail(Loc.T("端口要是 1-65535 之间的数字"));
            return;
        }

        if (_protocol != HostProtocol.Vnc && User.Length == 0)
        {
            Fail(Loc.T("用户名不能为空"));
            return;
        }

        if (_protocol == HostProtocol.Ssh)
        {
            if (KeyPath.Length == 0 && Password.Length == 0)
            {
                Fail(Loc.T("先填账户密码,或选择一把 SSH 私钥"));
                return;
            }
        }
        else if (_protocol != HostProtocol.Vnc && Password.Length == 0)
        {
            Fail(Loc.T("先填密码 —— 网络设备的 AAA 基本都是密码认证"));
            return;
        }

        Port = port;
        Close(true);
    }

    private void ConfirmTalosLink()
    {
        var code = TalosLinkView.ReadCode(TalosCodeBox.Text);
        if (code.Length != TalosAssistCode.Length &&
            (!string.IsNullOrWhiteSpace(TalosCodeBox.Text) || string.IsNullOrWhiteSpace(TalosAddressBox.Text)))
        {
            Fail(Loc.T("协助码应为 12 位"));
            TalosCodeBox.Focus();
            return;
        }
        var verify = TalosLinkView.ReadVerify(TalosVerifyBox.Text);
        if (verify.Length == 0)
        {
            Fail(Loc.T(string.IsNullOrWhiteSpace(TalosVerifyBox.Text) ? "请输入验证码" : "验证码需要是 6 位字母或数字"));
            TalosVerifyBox.Focus();
            return;
        }

        var address = (TalosAddressBox.Text ?? "").Trim();
        var port = TalosServer.DefaultPort;
        if (address.Length > 0 && !TalosAddress.TryParse(address, out _, out port))
        {
            Fail(Loc.T("请输入有效的地址"));
            TalosAddressBox.Focus();
            return;
        }

        Port = port;
        Close(true);
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.IsVisible = true;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    /// <summary>
    /// 把这张单子存进主机清单,并返回落盘后的那条记录。
    ///
    /// 【为什么必须存】快速连接不再有「临时」这种东西:连过的机器
    /// 下次在清单里点一下就能再进,不必重新回想地址和账号。
    ///
    /// 【就地更新】同协议、同主机、同端口、同账户的已有记录不另开一条 ——
    /// 改个密码就连出两台同名机器,清单会越用越脏。已有记录的名字、分组、
    /// 代理、监控开关都保留,只把这次填的连接参数刷新一遍。
    /// </summary>
    public DeviceRecord Save()
    {
        if (_protocol == HostProtocol.TalosLink)
            return SaveTalosLink();

        var host = Host;
        var user = _protocol == HostProtocol.Vnc ? "" : User;
        var existing = DeviceStore.Instance.Devices.FirstOrDefault(d =>
            d.Protocol == _protocol
            && string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase)
            && d.Port == Port
            && string.Equals(NormalizedUser(d), user, StringComparison.OrdinalIgnoreCase));

        // 新记录先落「快速连接」这一组并标明是机器归的:连上认出类型之后,
        // 识别器可以把它挪到「服务器 / 网络设备」去,不用用户再动手。
        var record = existing ?? new DeviceRecord { Name = host, Group = Loc.T("快速连接"), GroupAuto = true };
        record.Host = host;
        record.Port = Port;
        record.Protocol = _protocol;
        record.BaudRate = BaudRate;
        record.User = user;
        record.KeyPath = _protocol == HostProtocol.Ssh ? KeyPath : "";
        record.RememberPassword = _protocol != HostProtocol.Serial;
        record.RememberKeyPassphrase = _protocol == HostProtocol.Ssh && RememberKeyPassphrase;
        record.VerifyHostKey = _protocol == HostProtocol.Ssh;

        // 密码得在 Upsert 之前写好:Upsert 内部才落盘。原先先 Upsert 后 WritePassword,
        // 存进去的记录 PasswordCipher 还是空的,重启就丢了这台主机的密码。
        // 串口没有认证,不必往凭据库里塞一条空密码;
        // 已在清单里的机器这次没填密码,也不去动它原来存好的那条。
        if (_protocol != HostProtocol.Serial && Password.Length > 0)
            DeviceStore.WritePassword(record, Password);
        if (_protocol == HostProtocol.Ssh)
            DeviceStore.WriteKeyPassphrase(record, KeyPassphrase);

        DeviceStore.Instance.Upsert(record);
        return record;
    }

    /// <summary>TalosLink 按协助码 + 地址 + 端口合并;同地址不同协助码是两台不同设备,不互相覆盖。</summary>
    private DeviceRecord SaveTalosLink()
    {
        var code = TalosLinkView.ReadCode(TalosCodeBox.Text);
        var verify = TalosLinkView.ReadVerify(TalosVerifyBox.Text);
        var address = (TalosAddressBox.Text ?? "").Trim();
        var existing = DeviceStore.Instance.Devices.FirstOrDefault(d =>
            d.Protocol == HostProtocol.TalosLink
            && string.Equals(d.Host, address, StringComparison.OrdinalIgnoreCase)
            && d.Port == Port
            && string.Equals(TalosLinkView.ReadCode(DeviceStore.ReadPassword(d)), code, StringComparison.Ordinal));

        var record = existing ?? new DeviceRecord
        {
            Name = address.Length > 0 ? address : "TalosLink",
            Group = Loc.T("快速连接"),
            GroupAuto = true,
        };
        record.Host = address;
        record.Port = Port;
        record.Protocol = HostProtocol.TalosLink;
        record.BaudRate = 9600;
        record.User = "";
        record.KeyPath = "";
        record.RememberPassword = true;
        record.RememberKeyPassphrase = false;
        record.VerifyHostKey = false;
        record.ProxyId = "";
        record.TalosViewOnly = _talosViewOnly;
        DeviceStore.WritePassword(record, code);
        DeviceStore.WriteTalosVerify(record, verify);
        DeviceStore.Instance.Upsert(record);
        return record;
    }

    /// <summary>串口、VNC 与 TalosLink 没有账户名,比对身份时两边都归成空串。</summary>
    private static string NormalizedUser(DeviceRecord device) =>
        device.Protocol is HostProtocol.Vnc or HostProtocol.Serial or HostProtocol.TalosLink ? "" : device.User;

    public static Task<ManualConnectDialog?> TryAskAsync(Window owner) =>
        TryAskAsync(owner, HostProtocol.Ssh);

    public static async Task<ManualConnectDialog?> TryAskAsync(Window owner, HostProtocol preset)
    {
        var dialog = new ManualConnectDialog(preset);
        return await dialog.ShowDialog<bool>(owner) == true ? dialog : null;
    }
}
