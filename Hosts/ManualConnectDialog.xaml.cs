using System.Windows;
using System.Windows.Controls;
using TalosDesk.Chrome;
using TalosDesk.Net;

namespace TalosDesk.Hosts;

/// <summary>
/// 临时连接对话框:给 SFTP 这类「用一次就走」的入口用。
/// 密码只留在内存里,勾了「保存到主机清单」才由调用方去落盘。
/// </summary>
public partial class ManualConnectDialog : Window
{
    private HostProtocol _protocol = HostProtocol.Ssh;
    private CancellationTokenSource? _probeCts;
    private bool _probeRunning;

    public string Host => HostBox.Text.Trim();
    public int Port { get; private set; } = 22;
    public int BaudRate { get; private set; } = 9600;
    public string User => UserBox.Text.Trim();
    public string Password => SecretInput.Password;
    public string KeyPath => KeyBox.Text.Trim();
    public string KeyPassphrase => KeyPassphraseInput.Password;
    public bool RememberKeyPassphrase => RememberKeyPassphraseCheck.IsChecked == true;
    public bool SaveToVault => SaveCheck.IsChecked == true;
    public HostProtocol Protocol => _protocol;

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

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        _protocol = preset;
        ApplyProtocol();
        Loaded += (_, _) => HostBox.Focus();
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

    /// <summary>切协议时把界面改成对应的样子。端口默认值只在用户没改过时跳。</summary>
    private void ApplyProtocol()
    {
        ProtoSsh.Tag = _protocol == HostProtocol.Ssh ? "active" : null;
        ProtoTelnet.Tag = _protocol == HostProtocol.Telnet ? "active" : null;
        ProtoSerial.Tag = _protocol == HostProtocol.Serial ? "active" : null;
        ProtoVnc.Tag = _protocol == HostProtocol.Vnc ? "active" : null;
        ProtoRdp.Tag = _protocol == HostProtocol.Rdp ? "active" : null;

        var serial = _protocol == HostProtocol.Serial;
        // VNC 只有密码,RDP 要「账号 + 密码」。
        var vnc = _protocol == HostProtocol.Vnc;
        var rdp = _protocol == HostProtocol.Rdp;

        HostLabel.Text = serial ? "串口" : "主机 / IP";
        PortPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        ProbePanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        BaudPanel.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        SerialListPanel.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
        UserPanel.Visibility = serial || vnc ? Visibility.Collapsed : Visibility.Visible;
        SecretPanel.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        KeyPanel.Visibility = _protocol == HostProtocol.Ssh ? Visibility.Visible : Visibility.Collapsed;
        KeyPassphrasePanel.Visibility = _protocol == HostProtocol.Ssh ? Visibility.Visible : Visibility.Collapsed;

        if (serial)
            RefreshSerialPorts();

        SecretLabel.Text = vnc ? "VNC 密码"
            : rdp ? "密码(RDP 登录)"
            : _protocol == HostProtocol.Ssh ? "密码" : "密码(设备登录)";

        // 只在原来那个值还是旧协议的默认值时换,用户手填过的端口不动。
        var text = PortBox.Text.Trim();
        if (text.Length == 0 || text is "22" or "23" or "5900" or "3389")
            PortBox.Text = _protocol switch
            {
                HostProtocol.Telnet => "23",
                HostProtocol.Vnc => "5900",
                HostProtocol.Rdp => "3389",
                _ => "22",
            };

        ErrorText.Visibility = Visibility.Collapsed;
        CancelProbe();
        ClearProbeResult();
    }

    private void OnProbeInputChanged(object sender, TextChangedEventArgs e)
    {
        CancelProbe();
        ClearProbeResult();
    }

    private async void OnProbe(object sender, RoutedEventArgs e)
    {
        if (_probeRunning || _protocol == HostProtocol.Serial)
            return;

        var host = Host;
        if (host.Length == 0)
        {
            ShowProbeMessage("主机不能为空。", "DangerBrush");
            return;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            ShowProbeMessage("端口要是 1-65535 之间的数字。", "DangerBrush");
            return;
        }

        CancelProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _probeRunning = true;
        ProbeButton.IsEnabled = false;
        ShowProbeMessage("正在检测 DNS 和 TCP 端口…", "TextFaintBrush");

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
                ShowProbeMessage($"检测失败:{ex.Message}", "DangerBrush");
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
        ProbeResultText.Visibility = Visibility.Collapsed;
    }

    private void ShowProbeMessage(string message, string brush)
    {
        ProbeResultText.Text = message;
        ProbeResultText.SetResourceReference(TextBlock.ForegroundProperty, brush);
        ProbeResultText.Visibility = Visibility.Visible;
    }

    protected override void OnClosed(EventArgs e)
    {
        CancelProbe();
        base.OnClosed(e);
    }

    /// <summary>本机能看到的串口拼成一行胶囊,点一下填进口名。</summary>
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

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (Host.Length == 0)
        {
            Fail(_protocol == HostProtocol.Serial ? "串口不能为空,比如 COM3" : "主机不能为空");
            return;
        }

        if (Host.Any(char.IsWhiteSpace))
        {
            Fail("主机里不能有空格");
            return;
        }

        if (_protocol == HostProtocol.Serial)
        {
            if (!int.TryParse(BaudBox.Text.Trim(), out var baud) || baud is < 300 or > 921600)
            {
                Fail("波特率要是 300-921600 之间的数字");
                return;
            }

            BaudRate = baud;
            Port = 0;
            DialogResult = true;
            return;
        }

        if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is <= 0 or > 65535)
        {
            Fail("端口要是 1-65535 之间的数字");
            return;
        }

        if (_protocol != HostProtocol.Vnc && User.Length == 0)
        {
            Fail("用户名不能为空");
            return;
        }

        if (_protocol == HostProtocol.Ssh)
        {
            if (KeyPath.Length == 0 && Password.Length == 0)
            {
                Fail("先填账户密码,或选择一把 SSH 私钥");
                return;
            }
        }
        else if (_protocol != HostProtocol.Vnc && Password.Length == 0)
        {
            Fail("先填密码 —— 网络设备的 AAA 基本都是密码认证");
            return;
        }

        Port = port;
        DialogResult = true;
    }

    private void Fail(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>
    /// 按勾选项写进主机清单。SFTP 和终端共用这一处,
    /// 免得两边各写一份「临时添加」的字段配法。
    /// </summary>
    public void SaveIfRequested()
    {
        if (!SaveToVault)
            return;

        var record = new DeviceRecord
        {
            Name = Host,
            Host = Host,
            Port = Port,
            Protocol = _protocol,
            BaudRate = BaudRate,
            User = _protocol == HostProtocol.Vnc ? "" : User,
            KeyPath = _protocol == HostProtocol.Ssh ? KeyPath : "",
            Group = "临时添加",
            RememberPassword = _protocol != HostProtocol.Serial,
            RememberKeyPassphrase = _protocol == HostProtocol.Ssh && RememberKeyPassphrase,
            VerifyHostKey = _protocol == HostProtocol.Ssh,
        };

        // 密码得在 Upsert 之前写好:Upsert 内部才落盘。原先先 Upsert 后 WritePassword,
        // 存进去的记录 PasswordCipher 还是空的,重启就丢了这台主机的密码。
        // 串口没有认证,不必往凭据库里塞一条空密码。
        if (_protocol != HostProtocol.Serial)
            DeviceStore.WritePassword(record, Password);
        if (_protocol == HostProtocol.Ssh)
            DeviceStore.WriteKeyPassphrase(record, KeyPassphrase);

        DeviceStore.Instance.Upsert(record);
    }

    public static bool TryAsk(Window owner, out ManualConnectDialog dialog) =>
        TryAsk(owner, HostProtocol.Ssh, out dialog);

    public static bool TryAsk(Window owner, HostProtocol preset, out ManualConnectDialog dialog)
    {
        dialog = new ManualConnectDialog(preset) { Owner = owner };
        return dialog.ShowDialog() == true;
    }
}
