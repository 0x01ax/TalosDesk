using System.IO.Ports;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using TalosDesk.Controls;
using TalosDesk.TalosLink;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Hosts;

/// <summary>新建 / 编辑设备。保存后由调用方落盘,对话框自己不动存储。</summary>
public partial class DeviceDialog : Window
{
    private HostProtocol _protocol;
    private ProxyRecord? _proxy;
    private Popup? _popup;
    private bool _talosViewOnly, _splittingTalos;

    public DeviceRecord Record { get; }

    /// <summary>用户点的是「保存并连接」—— 调用方落盘后应直接发起连接。</summary>
    public bool ConnectAfterSave { get; private set; }

    /// <summary>对话框里刚填的密码。只用于本次连接,落盘与否仍由 RememberBox 决定。</summary>
    public string EnteredPassword => PasswordBox.Text ?? "";

    /// <summary>本次连接用的私钥口令;是否落盘由独立选项决定。</summary>
    public string EnteredKeyPassphrase => KeyPassphraseBox.Text ?? "";

    public DeviceDialog() : this(null)
    {
    }

    /// <param name="existing">要编辑的设备;null 表示全新建。</param>
    /// <param name="asNew">预填了一台新设备(按分组新建): Record 非空但仍算新建。</param>
    public DeviceDialog(DeviceRecord? existing, bool asNew = false)
    {
        InitializeComponent();

        Record = existing?.Clone() ?? new DeviceRecord();
        _protocol = Record.Protocol;
        Title = existing is null || asNew ? Loc.T("新建设备") : Loc.T("编辑设备");

        NameBox.Text = Record.Name;
        HostBox.Text = Record.Host;
        PortBox.Text = Record.Port.ToString();
        BaudBox.Text = Record.BaudRate.ToString();
        KeyBox.Text = Record.KeyPath;
        UserBox.Text = Record.User;
        RememberBox.IsChecked = Record.RememberPassword;
        RememberKeyPassphraseBox.IsChecked = Record.RememberKeyPassphrase;

        RdpClipboardBox.IsChecked = Record.RdpClipboard;
        RdpDriveBox.IsChecked = Record.RdpDriveRedirect;
        RdpDriveWriteBox.IsChecked = Record.RdpDriveWritable;
        RdpDriveWriteBox.IsEnabled = Record.RdpDriveRedirect;
        RdpAudioBox.IsChecked = Record.RdpAudio;
        RdpSkipNlaBox.IsChecked = Record.RdpSkipNla;
        RdpUdpBox.IsChecked = Record.RdpUdpTransport;
        RdpMultiMonitorBox.IsChecked = Record.RdpMultiMonitor;
        RdpBandwidthBox.IsChecked = Record.RdpBandwidthSaving;
        RdpSerialBox.Text = Record.RdpSerialPort;
        RdpTimeoutBox.Text = Record.RdpTimeoutSeconds.ToString();
        RdpDriveBox.IsCheckedChanged += (_, _) =>
            RdpDriveWriteBox.IsEnabled = RdpDriveBox.IsChecked == true;

        var password = DeviceStore.ReadPassword(Record);
        if (!string.IsNullOrEmpty(password))
        {
            // TalosLink 的加密凭据是协助码,回填到协助码框,不当成账户明文密码。
            if (Record.Protocol == HostProtocol.TalosLink)
                TalosCodeBox.Text = TalosAssistCode.Format(TalosLinkView.ReadCode(password));
            else
                PasswordBox.Text = password;
        }
        if (Record.Protocol == HostProtocol.TalosLink)
        {
            TalosAddressBox.Text = Record.Host;
            var verify = TalosLinkView.ReadVerify(DeviceStore.ReadTalosVerify(Record));
            if (verify.Length > 0)
                TalosVerifyBox.Text = verify;
        }
        _talosViewOnly = Record.Protocol == HostProtocol.TalosLink && Record.TalosViewOnly;
        RefreshTalosPermission();
        var keyPassphrase = DeviceStore.ReadKeyPassphrase(Record);
        if (!string.IsNullOrEmpty(keyPassphrase))
            KeyPassphraseBox.Text = keyPassphrase;

        _proxy = ProxyStore.Instance.Find(Record.ProxyId);
        RefreshProxyButton();

        ApplyProtocol();

        Opened += (_, _) =>
        {
            if (_protocol == HostProtocol.TalosLink)
                TalosCodeBox.Focus();
            else if (string.IsNullOrEmpty(HostBox.Text) || !SecretPanel.IsVisible)
                HostBox.Focus();
            else
                PasswordBox.Focus();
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

    private void Pick(HostProtocol protocol)
    {
        if (_protocol == protocol)
            return;

        _protocol = protocol;
        ApplyProtocol();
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

    /// <summary>
    /// 按协议调整可见字段:串口只要口名 + 波特率(波特率换到端口那个位置),
    /// Telnet 没有指纹校验。端口框里还是旧协议的默认值时跟着换。
    /// </summary>
    private void ApplyProtocol()
    {
        ProtoSsh.Tag = _protocol == HostProtocol.Ssh ? "active" : null;
        ProtoTelnet.Tag = _protocol == HostProtocol.Telnet ? "active" : null;
        ProtoSerial.Tag = _protocol == HostProtocol.Serial ? "active" : null;
        ProtoVnc.Tag = _protocol == HostProtocol.Vnc ? "active" : null;
        ProtoRdp.Tag = _protocol == HostProtocol.Rdp ? "active" : null;
        ProtoTalosLink.Tag = _protocol == HostProtocol.TalosLink ? "active" : null;

        var serial = _protocol == HostProtocol.Serial;
        var ssh = _protocol == HostProtocol.Ssh;
        var vnc = _protocol == HostProtocol.Vnc;
        var rdp = _protocol == HostProtocol.Rdp;
        var talos = _protocol == HostProtocol.TalosLink;

        HostLabel.Text = serial ? Loc.T("串口") : Loc.T("主机");
        HostGrid.IsVisible = !talos;
        PortPanel.IsVisible = !serial && !talos;
        BaudPanel.IsVisible = serial;
        SerialListPanel.IsVisible = serial;
        // VNC 只有密码,没有用户名与密钥;TalosLink 只用协助码。
        UserPanel.IsVisible = !(serial || vnc || talos);
        SecretPanel.IsVisible = !(serial || talos);
        VerifyPanel.IsVisible = ssh;
        RdpPanel.IsVisible = rdp;
        TalosLinkPanel.IsVisible = talos;

        if (serial)
            RefreshSerialPorts();
        if (rdp)
            RefreshRdpSerialPorts();

        SecretLabel.Text = Loc.T("密码");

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
    }

    /// <summary>
    /// 列出本机串口。插拔 Console 线之后重新进一次串口模式就会重新扫,
    /// 没有口的时候不报错,只给一句话说明。
    /// </summary>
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
            SerialListPanel.Children.Add(new TextBox
            {
                Classes = { "selectable" },
                Text = Loc.T("没检测到串口"),
                FontSize = 11,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
                TextWrapping = TextWrapping.NoWrap,
            });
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

    /// <summary>
    /// 列出本机串口给串口重定向挑(点一下填进口名框)。复用普通串口那份枚举,
    /// 只是落到 RdpSerialBox 而不是主机框。
    /// </summary>
    private void RefreshRdpSerialPorts()
    {
        RdpSerialListPanel.Children.Clear();

        var ports = SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name.Length)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ports.Length == 0)
        {
            RdpSerialListPanel.Children.Add(new TextBox
            {
                Classes = { "selectable" },
                Text = Loc.T("没检测到串口"),
                FontSize = 11,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
                TextWrapping = TextWrapping.NoWrap,
            });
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
            chip.Click += (_, _) => RdpSerialBox.Text = name;
            RdpSerialListPanel.Children.Add(chip);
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

    /// <summary>
    /// 从密钥库挑一把。选的是路径 —— 认证链本来就读路径,
    /// 这里只是把「记不住密码学文件名」这件事省掉。
    /// </summary>
    private async void OnPickFromKeyStore(object? sender, RoutedEventArgs e)
    {
        var keys = KeyStore.Instance.Keys;
        if (keys.Count == 0)
        {
            await MessageDialog.ShowAsync(this, Loc.T("密钥库为空"),
                Loc.T("密钥库还是空的。先到工作区的「密钥」页登记一把私钥。"));
            return;
        }

        var entries = keys
            .OrderBy(k => k.DisplayName, StringComparer.CurrentCultureIgnoreCase)
            .Select(k => BuildMenuEntry(
                $"{k.DisplayName}    {(string.IsNullOrWhiteSpace(k.Summary) ? k.Algorithm : k.Summary)}",
                k.Path,
                () => KeyBox.Text = k.Path))
            .ToList();

        OpenPopup(KeyBox, entries);
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (await CommitAsync())
            Close(true);
    }

    /// <summary>保存并连接:校验落盘同一套,只是额外告诉调用方「存完就连」。</summary>
    private async void OnSaveAndConnect(object? sender, RoutedEventArgs e)
    {
        if (!await CommitAsync())
            return;

        ConnectAfterSave = true;
        Close(true);
    }

    /// <summary>校验并把表单写进 Record。不通过返回 false,调用方不关窗。</summary>
    private async Task<bool> CommitAsync()
    {
        if (_protocol == HostProtocol.TalosLink)
            return await CommitTalosLinkAsync();

        var previousProtocol = Record.Protocol;
        var host = (HostBox.Text ?? "").Trim();
        if (host.Length == 0)
        {
            await WarnAsync(_protocol == HostProtocol.Serial ? Loc.T("串口不能为空,比如 COM3") : Loc.T("主机地址不能为空"));
            HostBox.Focus();
            return false;
        }

        var port = 0;
        if (_protocol != HostProtocol.Serial
            && (!int.TryParse((PortBox.Text ?? "").Trim(), out port) || port is <= 0 or > 65535))
        {
            await WarnAsync(Loc.T("端口需要是 1-65535 之间的数字"));
            PortBox.Focus();
            return false;
        }

        var baud = 9600;
        if (_protocol == HostProtocol.Serial
            && (!int.TryParse((BaudBox.Text ?? "").Trim(), out baud) || baud is < 300 or > 921600))
        {
            await WarnAsync(Loc.T("波特率需要是 300-921600 之间的数字"));
            BaudBox.Focus();
            return false;
        }

        // RDP 要「账号 + 密码」,空用户名存下来双击连接必然卡在远端登录。
        if (_protocol == HostProtocol.Rdp && (UserBox.Text ?? "").Trim().Length == 0)
        {
            await WarnAsync(Loc.T("RDP 需要用户名,比如 administrator"));
            UserBox.Focus();
            return false;
        }

        var rdpTimeout = 15;
        if (_protocol == HostProtocol.Rdp
            && (!int.TryParse((RdpTimeoutBox.Text ?? "").Trim(), out rdpTimeout) || rdpTimeout is < 1 or > 300))
        {
            await WarnAsync(Loc.T("连接超时需要是 1-300 之间的数字"));
            RdpTimeoutBox.Focus();
            return false;
        }

        Record.Name = (NameBox.Text ?? "").Trim();
        // 换了地址或协议,等于换了一台机器:旧的识别结论(类型/线索)不再作数。
        if (Record.Host != host || Record.Protocol != _protocol)
            DeviceFingerprint.Reset(Record);
        Record.Host = host;
        Record.Protocol = _protocol;
        Record.Port = port;
        Record.BaudRate = baud;
        Record.User = _protocol is HostProtocol.Serial or HostProtocol.Vnc ? "" : (UserBox.Text ?? "").Trim();
        Record.KeyPath = _protocol == HostProtocol.Ssh ? (KeyBox.Text ?? "").Trim() : "";
        // 分组/备注不在对话框里填 —— 这里不碰 Record.Group/Note。
        Record.RememberPassword = _protocol != HostProtocol.Serial && RememberBox.IsChecked == true;
        Record.RememberKeyPassphrase = _protocol == HostProtocol.Ssh && RememberKeyPassphraseBox.IsChecked == true;
        Record.VerifyHostKey = _protocol == HostProtocol.Ssh;
        // 代理目前只接在 SSH 的建连路径上;换成别的协议就把这条引用清掉。
        Record.ProxyId = _protocol == HostProtocol.Ssh ? _proxy?.Id ?? "" : "";
        Record.TalosViewOnly = false;

        // RDP 会话选项:非 RDP 协议归回默认,免得以后换回 RDP 时带着上一次的勾。
        var isRdp = _protocol == HostProtocol.Rdp;
        Record.RdpClipboard = !isRdp || RdpClipboardBox.IsChecked == true;
        Record.RdpDriveRedirect = isRdp && RdpDriveBox.IsChecked == true;
        Record.RdpDriveWritable = isRdp && RdpDriveBox.IsChecked == true && RdpDriveWriteBox.IsChecked == true;
        Record.RdpAudio = isRdp && RdpAudioBox.IsChecked == true;
        Record.RdpSkipNla = isRdp && RdpSkipNlaBox.IsChecked == true;
        Record.RdpUdpTransport = isRdp && RdpUdpBox.IsChecked == true;
        Record.RdpMultiMonitor = isRdp && RdpMultiMonitorBox.IsChecked == true;
        Record.RdpBandwidthSaving = isRdp && RdpBandwidthBox.IsChecked == true;
        Record.RdpSerialPort = isRdp ? (RdpSerialBox.Text ?? "").Trim() : "";
        Record.RdpTimeoutSeconds = isRdp ? rdpTimeout : 15;

        // 编辑时密码框永远不回填明文。空着保存等于"密码没改",不能把已存的那份抹掉。
        // 从 TalosLink 改过来时,旧加密凭据是协助码,不能当密码沿用。
        var password = PasswordBox.Text ?? "";
        if (_protocol == HostProtocol.Serial || (previousProtocol == HostProtocol.TalosLink && password.Length == 0))
            Record.PasswordCipher = null;
        else if (password.Length > 0)
            DeviceStore.WritePassword(Record, password);
        else if (!Record.RememberPassword)
            Record.PasswordCipher = null;
        if (_protocol != HostProtocol.TalosLink)
            Record.TalosVerifyCipher = null;

        var keyPassphrase = KeyPassphraseBox.Text ?? "";
        if (_protocol != HostProtocol.Ssh)
            Record.KeyPassphraseCipher = null;
        else if (keyPassphrase.Length > 0)
            DeviceStore.WriteKeyPassphrase(Record, keyPassphrase);
        else if (!Record.RememberKeyPassphrase)
            Record.KeyPassphraseCipher = null;

        return true;
    }

    /// <summary>TalosLink 只存协助码(DPAPI)、可选地址与权限;其余字段归回协议无关的默认值。</summary>
    private async Task<bool> CommitTalosLinkAsync()
    {
        var code = TalosLinkView.ReadCode(TalosCodeBox.Text);
        if (code.Length != TalosAssistCode.Length &&
            (!string.IsNullOrWhiteSpace(TalosCodeBox.Text) || string.IsNullOrWhiteSpace(TalosAddressBox.Text)))
        {
            await WarnAsync(Loc.T("协助码应为 12 位"));
            TalosCodeBox.Focus();
            return false;
        }
        var verify = TalosLinkView.ReadVerify(TalosVerifyBox.Text);
        if (verify.Length == 0)
        {
            await WarnAsync(Loc.T(string.IsNullOrWhiteSpace(TalosVerifyBox.Text) ? "请输入验证码" : "验证码需要是 6 位字母或数字"));
            TalosVerifyBox.Focus();
            return false;
        }

        var address = (TalosAddressBox.Text ?? "").Trim();
        var port = TalosServer.DefaultPort;
        if (address.Length > 0 && !TalosAddress.TryParse(address, out _, out port))
        {
            await WarnAsync(Loc.T("请输入有效的地址"));
            TalosAddressBox.Focus();
            return false;
        }

        Record.Name = (NameBox.Text ?? "").Trim();
        if (Record.Host != address || Record.Protocol != _protocol)
            DeviceFingerprint.Reset(Record);
        Record.Host = address;
        Record.Protocol = _protocol;
        Record.Port = port;
        Record.BaudRate = 9600;
        Record.User = "";
        Record.KeyPath = "";
        Record.RememberPassword = true;
        Record.RememberKeyPassphrase = false;
        Record.VerifyHostKey = false;
        Record.ProxyId = "";
        Record.RdpClipboard = true;
        Record.RdpDriveRedirect = false;
        Record.RdpDriveWritable = false;
        Record.RdpAudio = false;
        Record.RdpSkipNla = false;
        Record.RdpUdpTransport = false;
        Record.RdpMultiMonitor = false;
        Record.RdpBandwidthSaving = false;
        Record.RdpSerialPort = "";
        Record.RdpTimeoutSeconds = 15;
        Record.TalosViewOnly = _talosViewOnly;
        DeviceStore.WritePassword(Record, code);
        DeviceStore.WriteTalosVerify(Record, verify);
        Record.KeyPassphraseCipher = null;
        return true;
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private Task WarnAsync(string message) => MessageDialog.ShowAsync(this, Loc.T("设备"), message);

    // ---- 代理设置 ----

    private void RefreshProxyButton() => ProxyButton.Content = _proxy is null
        ? Loc.T("直连")
        : $"{_proxy.DisplayName}    {_proxy.KindName} {_proxy.Endpoint}";

    private void OnPickProxy(object? sender, RoutedEventArgs e)
    {
        var entries = new List<Control>
        {
            BuildMenuEntry(Loc.T("直连(不经过任何中间站)"), null, () =>
            {
                _proxy = null;
                RefreshProxyButton();
            }),
        };

        foreach (var proxy in ProxyStore.Instance.Proxies.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var picked = proxy;
            entries.Add(BuildMenuEntry(picked.MenuLabel, null, () =>
            {
                _proxy = picked;
                RefreshProxyButton();
            }));
        }

        OpenPopup(ProxyButton, entries);
    }

    // ---- 自绘下拉菜单(与主窗口菜单同款外壳) ----

    private void OpenPopup(Control target, IReadOnlyList<Control> entries)
    {
        ClosePopup();

        var stack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        foreach (var entry in entries)
            stack.Children.Add(entry);

        var panel = new Border
        {
            Classes = { "menuPopup" },
            Child = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Content = stack,
            },
        };

        // 留出投影空间,不然 Popup 会按内容裁剪画布把阴影切掉。
        var popup = new Popup
        {
            Child = new Border
            {
                Background = Brushes.Transparent,
                Padding = new Thickness(12),
                Child = panel,
            },
            PlacementTarget = target,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = -5,
            HorizontalOffset = -8,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            if (!ReferenceEquals(_popup, popup))
                return;

            _popup = null;
            PopupHost.Children.Remove(popup);
        };

        _popup = popup;
        PopupHost.Children.Add(popup);
        popup.IsOpen = true;
    }

    private void ClosePopup()
    {
        var popup = _popup;
        _popup = null;
        if (popup is null)
            return;

        popup.IsOpen = false;
        PopupHost.Children.Remove(popup);
    }

    private Button BuildMenuEntry(string text, string? tooltip, Action action)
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
        if (!string.IsNullOrEmpty(tooltip))
            ToolTip.SetTip(button, tooltip);

        button.Click += (_, _) =>
        {
            ClosePopup();
            action();
        };
        return button;
    }
}
