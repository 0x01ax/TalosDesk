using System.Windows;
using System.Windows.Controls;
using TalosDesk.Chrome;

namespace TalosDesk.Hosts;

/// <summary>新建 / 编辑设备。保存后由调用方落盘,对话框自己不动存储。</summary>
public partial class DeviceDialog : Window
{
    private HostProtocol _protocol;
    private ProxyRecord? _proxy;

    public DeviceRecord Record { get; }

    /// <summary>用户点的是「保存并连接」—— 调用方落盘后应直接发起连接。</summary>
    public bool ConnectAfterSave { get; private set; }

    /// <summary>对话框里刚填的密码。只用于本次连接,落盘与否仍由 RememberBox 决定。</summary>
    public string EnteredPassword => PasswordBox.Password;

    /// <summary>本次连接用的私钥口令;是否落盘由独立选项决定。</summary>
    public string EnteredKeyPassphrase => KeyPassphraseBox.Password;

    /// <param name="existing">要编辑的设备;null 表示全新建。</param>
    /// <param name="asNew">预填了一台新设备(按分组新建): Record 非空但仍算新建。</param>
    public DeviceDialog(DeviceRecord? existing, bool asNew = false)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        Record = existing?.Clone() ?? new DeviceRecord();
        _protocol = Record.Protocol;
        Title = existing is null || asNew ? "新建设备" : "编辑设备";

        NameBox.Text = Record.Name;
        HostBox.Text = Record.Host;
        PortBox.Text = Record.Port.ToString();
        BaudBox.Text = Record.BaudRate.ToString();
        KeyBox.Text = Record.KeyPath;
        UserBox.Text = Record.User;
        RememberBox.IsChecked = Record.RememberPassword;
        RememberKeyPassphraseBox.IsChecked = Record.RememberKeyPassphrase;

        var password = DeviceStore.ReadPassword(Record);
        if (!string.IsNullOrEmpty(password))
            PasswordBox.Password = password;
        var keyPassphrase = DeviceStore.ReadKeyPassphrase(Record);
        if (!string.IsNullOrEmpty(keyPassphrase))
            KeyPassphraseBox.Password = keyPassphrase;

        _proxy = ProxyStore.Instance.Find(Record.ProxyId);
        RefreshProxyButton();

        ApplyProtocol();

        Loaded += (_, _) =>
        {
            if (string.IsNullOrEmpty(HostBox.Text) || SecretPanel.Visibility != Visibility.Visible)
                HostBox.Focus();
            else
                PasswordBox.Focus();
        };
    }

    private void OnPickSsh(object sender, RoutedEventArgs e) => Pick(HostProtocol.Ssh);

    private void OnPickTelnet(object sender, RoutedEventArgs e) => Pick(HostProtocol.Telnet);

    private void OnPickSerial(object sender, RoutedEventArgs e) => Pick(HostProtocol.Serial);

    private void OnPickVnc(object sender, RoutedEventArgs e) => Pick(HostProtocol.Vnc);

    private void OnPickRdp(object sender, RoutedEventArgs e) => Pick(HostProtocol.Rdp);

    private void Pick(HostProtocol protocol)
    {
        if (_protocol == protocol)
            return;

        _protocol = protocol;
        ApplyProtocol();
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

        var serial = _protocol == HostProtocol.Serial;
        var ssh = _protocol == HostProtocol.Ssh;
        var vnc = _protocol == HostProtocol.Vnc;
        var rdp = _protocol == HostProtocol.Rdp;

        HostLabel.Text = serial ? "串口" : "主机";
        PortPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        BaudPanel.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        SerialListPanel.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        // VNC 只有密码,没有用户名与密钥。
        UserPanel.Visibility = serial || vnc ? Visibility.Collapsed : Visibility.Visible;
        SecretPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        VerifyPanel.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;

        if (serial)
            RefreshSerialPorts();

        SecretLabel.Text = vnc ? "VNC 密码" : rdp ? "密码(RDP 登录)" : ssh ? "密码" : "密码(设备登录)";

        var text = PortBox.Text.Trim();
        if (text.Length == 0 || text is "22" or "23" or "5900" or "3389")
            PortBox.Text = _protocol switch
            {
                HostProtocol.Telnet => "23",
                HostProtocol.Vnc => "5900",
                HostProtocol.Rdp => "3389",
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

        var ports = System.IO.Ports.SerialPort.GetPortNames()
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(name => name.Length)
            .ThenBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (ports.Length == 0)
        {
            var empty = new TextBlock { Text = "没检测到串口", FontSize = 11 };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            SerialListPanel.Children.Add(empty);
            return;
        }

        foreach (var port in ports)
        {
            var chip = new Button
            {
                Style = (Style)FindResource("ViewTab"),
                Content = port,
                Margin = new Thickness(0, 0, 4, 0),
            };
            var name = port;
            chip.Click += (_, _) => HostBox.Text = name;
            SerialListPanel.Children.Add(chip);
        }
    }

    private void OnBrowseKey(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选 SSH 私钥",
            Filter = "私钥文件|id_*;*.pem;*.key|所有文件|*.*",
            CheckFileExists = true,
        };

        if (dialog.ShowDialog(this) == true)
            KeyBox.Text = dialog.FileName;
    }

    /// <summary>
    /// 从密钥库挑一把。选的是路径 —— 认证链本来就读路径,
    /// 这里只是把「记不住密码学文件名」这件事省掉。
    /// </summary>
    private void OnPickFromKeyStore(object sender, RoutedEventArgs e)
    {
        var keys = KeyStore.Instance.Keys;
        if (keys.Count == 0)
        {
            MessageBox.Show(this, "密钥库还是空的。先到工作区的「密钥」页登记一把私钥。", "密钥库为空",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };
        foreach (var key in keys.OrderBy(k => k.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new MenuItem
            {
                // Header 用 TextBlock 而不是字符串:字符串里的下划线会被当成助记符,id_ed25519 会显示成 "ided25519"。
                Header = new TextBlock
                {
                    Text = $"{key.DisplayName}    {(string.IsNullOrWhiteSpace(key.Summary) ? key.Algorithm : key.Summary)}",
                },
                Style = (Style)FindResource("MenuItemDark"),
                ToolTip = key.Path,
            };
            item.Click += (_, _) => KeyBox.Text = key.Path;
            menu.Items.Add(item);
        }

        menu.PlacementTarget = (Button)sender;
        menu.IsOpen = true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (Commit())
            DialogResult = true;
    }

    /// <summary>保存并连接:校验落盘同一套,只是额外告诉调用方「存完就连」。</summary>
    private void OnSaveAndConnect(object sender, RoutedEventArgs e)
    {
        if (!Commit())
            return;

        ConnectAfterSave = true;
        DialogResult = true;
    }

    /// <summary>校验并把表单写进 Record。不通过返回 false,调用方不关窗。</summary>
    private bool Commit()
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            Warn(_protocol == HostProtocol.Serial ? "串口不能为空,比如 COM3" : "主机地址不能为空");
            HostBox.Focus();
            return false;
        }

        var port = 0;
        if (_protocol != HostProtocol.Serial
            && (!int.TryParse(PortBox.Text.Trim(), out port) || port is <= 0 or > 65535))
        {
            Warn("端口需要是 1-65535 之间的数字");
            PortBox.Focus();
            return false;
        }

        var baud = 9600;
        if (_protocol == HostProtocol.Serial
            && (!int.TryParse(BaudBox.Text.Trim(), out baud) || baud is < 300 or > 921600))
        {
            Warn("波特率需要是 300-921600 之间的数字");
            BaudBox.Focus();
            return false;
        }

        // RDP 要「账号 + 密码」,空用户名存下来双击连接必然卡在远端登录 ——
        // 和手动连接对话框、shell 的 rdp 命令同一道门槛。
        if (_protocol == HostProtocol.Rdp && UserBox.Text.Trim().Length == 0)
        {
            Warn("RDP 需要用户名,比如 administrator");
            UserBox.Focus();
            return false;
        }

        Record.Name = NameBox.Text.Trim();
        // 换了地址或协议,等于换了一台机器:旧的识别结论(类型/线索)不再作数,
        // 留着会把新机器错归到旧机器的分组里。连上之后会重新认。
        if (Record.Host != host || Record.Protocol != _protocol)
            DeviceFingerprint.Reset(Record);
        Record.Host = host;
        Record.Protocol = _protocol;
        Record.Port = port;
        Record.BaudRate = baud;
        Record.User = _protocol is HostProtocol.Serial or HostProtocol.Vnc ? "" : UserBox.Text.Trim();
        Record.KeyPath = _protocol == HostProtocol.Ssh ? KeyBox.Text.Trim() : "";
        // 分组/备注不在对话框里填 —— 归组靠树上的拖拽。这里不碰 Record.Group/Note:
        // 新建时它们是空(归默认分组),编辑/按组新建时保留预填的那份。
        Record.RememberPassword = _protocol != HostProtocol.Serial && RememberBox.IsChecked == true;
        Record.RememberKeyPassphrase = _protocol == HostProtocol.Ssh && RememberKeyPassphraseBox.IsChecked == true;
        Record.VerifyHostKey = _protocol == HostProtocol.Ssh;
        // 代理目前只接在 SSH 的建连路径上;换成别的协议就把这条引用清掉,免得以后接回来时指向一条旧规则。
        Record.ProxyId = _protocol == HostProtocol.Ssh ? _proxy?.Id ?? "" : "";

        // 编辑时密码框永远是空的(不回填明文)。空着保存等于"密码没改",不能把已存的那份抹掉 ——
        // 否则只改个备注就会把密码弄丢,下次连接还得重输。
        if (_protocol == HostProtocol.Serial)
            Record.PasswordCipher = null;
        else if (PasswordBox.Password.Length > 0)
            DeviceStore.WritePassword(Record, PasswordBox.Password);
        else if (!Record.RememberPassword)
            Record.PasswordCipher = null;

        if (_protocol != HostProtocol.Ssh)
            Record.KeyPassphraseCipher = null;
        else if (KeyPassphraseBox.Password.Length > 0)
            DeviceStore.WriteKeyPassphrase(Record, KeyPassphraseBox.Password);
        else if (!Record.RememberKeyPassphrase)
            Record.KeyPassphraseCipher = null;

        return true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    // ---- 代理设置 ----

    private void RefreshProxyButton() => ProxyButton.Content = _proxy is null
        ? "直连"
        : $"{_proxy.DisplayName}    {_proxy.KindName} {_proxy.Endpoint}";

    private void OnPickProxy(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };

        var direct = new MenuItem
        {
            Header = new TextBlock { Text = "直连(不经过任何中间站)" },
            Style = (Style)FindResource("MenuItemDark"),
        };
        direct.Click += (_, _) =>
        {
            _proxy = null;
            RefreshProxyButton();
        };
        menu.Items.Add(direct);

        foreach (var proxy in ProxyStore.Instance.Proxies.OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = proxy.MenuLabel },
                Style = (Style)FindResource("MenuItemDark"),
            };
            item.Click += (_, _) =>
            {
                _proxy = proxy;
                RefreshProxyButton();
            };
            menu.Items.Add(item);
        }

        menu.Items.Add(new Separator());
        var create = new MenuItem
        {
            Header = new TextBlock { Text = "新建代理设置…" },
            Style = (Style)FindResource("MenuItemDark"),
        };
        create.Click += (_, _) =>
        {
            // 在设备对话框里就地建一条,省得保存一半跑去代理设置页再回来。
            if (TalosDesk.Views.ProxyDialog.TryAsk(this, null, out var created))
            {
                _proxy = created;
                RefreshProxyButton();
            }
        };
        menu.Items.Add(create);

        menu.PlacementTarget = ProxyButton;
        menu.IsOpen = true;
    }

    private void Warn(string message) =>
        MessageBox.Show(this, message, "设备", MessageBoxButton.OK, MessageBoxImage.Warning);
}
