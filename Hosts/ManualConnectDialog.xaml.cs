using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TalosDesk.Chrome;
using TalosDesk.Net;

namespace TalosDesk.Hosts;

/// <summary>
/// 快速连接对话框。
///
/// 【两条路,同一个出口】
/// 上面一列已保存的主机:点一下就直接连(单子交出去,调用方去建会话)。
/// 下面照旧填地址:连上之后由 <see cref="Save"/> 自动存进主机清单 ——
/// 没有「临时连接」了,连过的机器下次点一下就能再进。
///
/// 密码先留在内存里,落盘只在 Save 里走 DPAPI,和新建主机的凭据同一条路。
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

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        _protocol = preset;
        ApplyProtocol();
        Loaded += (_, _) => RefreshSaved();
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

    // ---- 已保存的主机 ----

    /// <summary>
    /// 主机清单里的机器,最近连过的排前面 —— 常去的那几台就在最上面,
    /// 点一下直接连,不用再回想地址填一遍。
    ///
    /// 【一台都没有就落到表单】
    /// 没清单可挑的时候,清单状态是一个空窗口;这时直接把填地址那一套亮出来,
    /// 用户不必先找「新地址」在哪儿。
    /// </summary>
    private void RefreshSaved()
    {
        SavedList.Children.Clear();

        var devices = DeviceStore.Instance.Devices
            .Where(d => d.Host.Length > 0)
            .OrderByDescending(d => d.LastConnectedAt ?? DateTime.MinValue)
            .ThenBy(d => string.IsNullOrWhiteSpace(d.Name) ? d.Host : d.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        if (devices.Count == 0)
        {
            ShowForm();
            return;
        }

        foreach (var device in devices)
            SavedList.Children.Add(BuildSavedRow(device));
        ShowList();
    }

    /// <summary>清单状态:只露主机清单,右下角是「新地址」。</summary>
    private void ShowList()
    {
        FormPanel.Visibility = Visibility.Collapsed;
        SavedScroller.Visibility = Visibility.Visible;
        NewAddressButton.Visibility = Visibility.Visible;
        ConnectButton.Visibility = Visibility.Collapsed;
    }

    /// <summary>表单状态:铺开填地址那一套,右下角换成「连接」。</summary>
    private void ShowForm()
    {
        SavedScroller.Visibility = Visibility.Collapsed;
        FormPanel.Visibility = Visibility.Visible;
        NewAddressButton.Visibility = Visibility.Collapsed;
        ConnectButton.Visibility = Visibility.Visible;
        HostBox.Focus();
    }

    private void OnNewAddress(object sender, RoutedEventArgs e) => ShowForm();

    private Border BuildSavedRow(DeviceRecord device)
    {
        var title = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var meta = new TextBlock
        {
            Text = SavedMeta(device),
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var texts = new StackPanel();
        texts.Children.Add(title);
        texts.Children.Add(meta);

        var row = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 6, 9, 6),
            Margin = new Thickness(0, 0, 0, 3),
            Cursor = Cursors.Hand,
            Child = texts,
        };
        row.SetResourceReference(Border.BackgroundProperty, "BgInsetBrush");
        row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        // hover 只让描边亮一档:同一列里还有别的机器,整行翻底色会抢眼。
        row.MouseEnter += (_, _) => row.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
        row.MouseLeave += (_, _) => row.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        row.MouseLeftButtonUp += (_, _) => ConnectSaved(device);
        return row;
    }

    private static string SavedMeta(DeviceRecord device)
    {
        var target = device.Protocol == HostProtocol.Serial ? device.Host : $"{device.Target}:{device.Port}";
        return $"{device.ProtocolName} · {target}";
    }

    /// <summary>点了已保存的一行:记录交出去,由调用方走常规的连接中枢。</summary>
    private void ConnectSaved(DeviceRecord device)
    {
        SelectedDevice = device;
        DialogResult = true;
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
        var host = Host;
        var user = _protocol == HostProtocol.Vnc ? "" : User;
        var existing = DeviceStore.Instance.Devices.FirstOrDefault(d =>
            d.Protocol == _protocol
            && string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase)
            && d.Port == Port
            && string.Equals(NormalizedUser(d), user, StringComparison.OrdinalIgnoreCase));

        // 新记录先落「快速连接」这一组并标明是机器归的:连上认出类型之后,
        // 识别器可以把它挪到「服务器 / 网络设备」去,不用用户再动手。
        var record = existing ?? new DeviceRecord { Name = host, Group = "快速连接", GroupAuto = true };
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

    /// <summary>串口与 VNC 没有账户名,比对身份时两边都归成空串。</summary>
    private static string NormalizedUser(DeviceRecord device) =>
        device.Protocol is HostProtocol.Vnc or HostProtocol.Serial ? "" : device.User;

    public static bool TryAsk(Window owner, out ManualConnectDialog dialog) =>
        TryAsk(owner, HostProtocol.Ssh, out dialog);

    public static bool TryAsk(Window owner, HostProtocol preset, out ManualConnectDialog dialog)
    {
        dialog = new ManualConnectDialog(preset) { Owner = owner };
        return dialog.ShowDialog() == true;
    }
}
