using System.Windows;
using System.Windows.Controls;
using TalosDesk.Theming;

namespace TalosDesk.Hosts;

/// <summary>新建 / 编辑设备。保存后由调用方落盘,对话框自己不动存储。</summary>
public partial class DeviceDialog : Window
{
    private HostProtocol _protocol;

    public DeviceRecord Record { get; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    public DeviceDialog(DeviceRecord? existing)
    {
        InitializeComponent();

        Record = existing?.Clone() ?? new DeviceRecord();
        _protocol = Record.Protocol;
        Title = existing is null ? "新建设备" : "编辑设备";

        NameBox.Text = Record.Name;
        HostBox.Text = Record.Host;
        PortBox.Text = Record.Port.ToString();
        BaudBox.Text = Record.BaudRate.ToString();
        KeyBox.Text = Record.KeyPath;
        UserBox.Text = Record.User;
        GroupBox.Text = Record.Group;
        NoteBox.Text = Record.Note;
        RememberBox.IsChecked = Record.RememberPassword;
        VerifyBox.IsChecked = Record.VerifyHostKey;

        var password = DeviceStore.ReadPassword(Record);
        if (!string.IsNullOrEmpty(password))
            PasswordBox.Password = password;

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
        // VNC 只有口令,没有用户名与密钥。
        UserPanel.Visibility = serial || vnc ? Visibility.Collapsed : Visibility.Visible;
        SecretPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        VerifyPanel.Visibility = ssh ? Visibility.Visible : Visibility.Collapsed;

        if (serial)
            RefreshSerialPorts();

        SecretLabel.Text = vnc ? "VNC 口令" : rdp ? "口令(RDP 登录)" : ssh ? "口令" : "口令(设备登录)";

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

    private void OnSave(object sender, RoutedEventArgs e)
    {
        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            Warn(_protocol == HostProtocol.Serial ? "串口不能为空,比如 COM3" : "主机地址不能为空");
            HostBox.Focus();
            return;
        }

        var port = 0;
        if (_protocol != HostProtocol.Serial
            && (!int.TryParse(PortBox.Text.Trim(), out port) || port is <= 0 or > 65535))
        {
            Warn("端口需要是 1-65535 之间的数字");
            PortBox.Focus();
            return;
        }

        var baud = 9600;
        if (_protocol == HostProtocol.Serial
            && (!int.TryParse(BaudBox.Text.Trim(), out baud) || baud is < 300 or > 921600))
        {
            Warn("波特率需要是 300-921600 之间的数字");
            BaudBox.Focus();
            return;
        }

        Record.Name = NameBox.Text.Trim();
        Record.Host = host;
        Record.Protocol = _protocol;
        Record.Port = port;
        Record.BaudRate = baud;
        Record.User = _protocol is HostProtocol.Serial or HostProtocol.Vnc ? "" : UserBox.Text.Trim();
        Record.KeyPath = _protocol == HostProtocol.Ssh ? KeyBox.Text.Trim() : "";
        Record.Group = GroupBox.Text.Trim();
        Record.Note = NoteBox.Text.Trim();
        Record.RememberPassword = _protocol != HostProtocol.Serial && RememberBox.IsChecked == true;
        Record.VerifyHostKey = _protocol == HostProtocol.Ssh && VerifyBox.IsChecked == true;

        if (_protocol != HostProtocol.Serial)
            DeviceStore.WritePassword(Record, PasswordBox.Password);

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    private void Warn(string message) =>
        MessageBox.Show(this, message, "设备", MessageBoxButton.OK, MessageBoxImage.Warning);
}
