using System.Windows;
using System.Windows.Controls;
using TalosDesk.Hosts;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 新建 / 编辑一份代理档。三类中间站共用一个窗口,按类型只显示用得上的字段 ——
/// 分成三个对话框会让"改主意换个类型"变成关掉再开。
/// </summary>
public partial class ProxyDialog : Window
{
    private readonly ProxyRecord _proxy;
    private ProxyKind _kind;
    private DeviceRecord? _device;

    /// <summary>点「保存」之后的结果;取消时这份修改不会被写回清单。</summary>
    public ProxyRecord Result => _proxy;

    public ProxyDialog(ProxyRecord? existing)
    {
        InitializeComponent();

        _proxy = existing is null ? new ProxyRecord() : Clone(existing);
        _kind = _proxy.Kind;
        _device = DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == _proxy.DeviceId);

        Title = existing is null ? "新建代理档" : "编辑代理档";
        NameBox.Text = _proxy.Name;
        HostBox.Text = _proxy.Host;
        PortBox.Text = (_proxy.Port == 0 ? _proxy.DefaultPort : _proxy.Port).ToString();
        UserBox.Text = _proxy.User;

        // 口令不回填到输入框:它不是给人看的。留空表示沿用已存的那份。
        if (!string.IsNullOrEmpty(_proxy.PasswordCipher))
            PasswordBox.ToolTip = "已存口令,留空表示不改";

        ApplyKind();
        RefreshDeviceButton();

        Loaded += (_, _) => NameBox.Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    private static ProxyRecord Clone(ProxyRecord source) => new()
    {
        Id = source.Id,
        Name = source.Name,
        Kind = source.Kind,
        DeviceId = source.DeviceId,
        Host = source.Host,
        Port = source.Port,
        User = source.User,
        PasswordCipher = source.PasswordCipher,
        Note = source.Note,
    };

    private void OnPickJump(object sender, RoutedEventArgs e) => SetKind(ProxyKind.Jump);

    private void OnPickSocks(object sender, RoutedEventArgs e) => SetKind(ProxyKind.Socks5);

    private void OnPickHttp(object sender, RoutedEventArgs e) => SetKind(ProxyKind.Http);

    private void SetKind(ProxyKind kind)
    {
        _kind = kind;
        ApplyKind();
    }

    private void ApplyKind()
    {
        var jump = _kind == ProxyKind.Jump;
        JumpButton.Tag = jump ? "active" : null;
        SocksButton.Tag = _kind == ProxyKind.Socks5 ? "active" : null;
        HttpButton.Tag = _kind == ProxyKind.Http ? "active" : null;

        JumpPanel.Visibility = jump ? Visibility.Visible : Visibility.Collapsed;
        SocketPanel.Visibility = jump ? Visibility.Collapsed : Visibility.Visible;

        if (!jump && string.IsNullOrWhiteSpace(PortBox.Text))
            PortBox.Text = _proxy.DefaultPort.ToString();

        HintText.Text = _kind switch
        {
            ProxyKind.Jump =>
                "先登到这台设备,再用它的 SSH 通道往目标拨。跳板设备自己也可以挂代理档,多跳就是这样串起来的。",
            ProxyKind.Socks5 =>
                "只做 SOCKS5 的 CONNECT,不走 UDP。私有代理要用户名口令的话填在下面两格。",
            _ =>
                "只做 HTTP CONNECT 隧道,不转发普通 HTTP 请求。代理要认证时填用户名与口令(Basic)。",
        };
    }

    private void RefreshDeviceButton()
    {
        DeviceButton.Content = _device is null
            ? "还没有 SSH 设备,先去工作区加一台"
            : $"{DisplayName(_device)}    {_device.Target}:{_device.Port}";
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    private void OnPickDevice(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };

        foreach (var device in DeviceStore.Instance.Devices.Where(d => d.Protocol == HostProtocol.Ssh))
        {
            var item = new MenuItem
            {
                Header = new TextBlock { Text = $"{DisplayName(device)}    {device.Target}:{device.Port}" },
                Style = (Style)FindResource("MenuItemDark"),
                Tag = device,
            };
            item.Click += (_, _) =>
            {
                _device = device;
                RefreshDeviceButton();
            };
            menu.Items.Add(item);
        }

        if (menu.Items.Count == 0)
        {
            MessageBox.Show(this, "主机清单里还没有 SSH 设备。", "没有可用设备",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        menu.PlacementTarget = DeviceButton;
        menu.IsOpen = true;
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_kind == ProxyKind.Jump)
        {
            if (_device is null)
            {
                MessageBox.Show(this, "跳板机要选一台 SSH 设备,否则没有地方跳。", "还缺设备",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            // 最直接的一环:这条代理档已经被某台设备用着,又让它去跳那台设备自己。
            var selfLoop = DeviceStore.Instance.Devices
                .FirstOrDefault(d => d.ProxyId == _proxy.Id && d.Id == _device.Id);
            if (selfLoop is not null)
            {
                MessageBox.Show(this,
                    $"「{DisplayName(selfLoop)}」正在用这条代理档,不能让它再经自己跳。换一台跳板设备。",
                    "成了个环", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(HostBox.Text))
            {
                MessageBox.Show(this, "代理地址不能为空。", "还缺地址",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                HostBox.Focus();
                return;
            }

            if (!int.TryParse(PortBox.Text.Trim(), out var port) || port is < 1 or > 65535)
            {
                MessageBox.Show(this, "端口要填 1~65535。", "端口不合法",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                PortBox.Focus();
                return;
            }
        }

        _proxy.Kind = _kind;
        _proxy.DeviceId = _kind == ProxyKind.Jump ? _device!.Id : "";
        _proxy.Host = _kind == ProxyKind.Jump ? "" : HostBox.Text.Trim();
        _proxy.Port = _kind == ProxyKind.Jump
            ? 22
            : int.Parse(PortBox.Text.Trim());
        _proxy.User = _kind == ProxyKind.Jump ? "" : UserBox.Text.Trim();

        // 留空 = 不改:编辑时不该因为没重新输入就把已存口令抹掉。
        var typed = PasswordBox.Password;
        if (typed.Length > 0)
            _proxy.WritePassword(typed);

        var name = NameBox.Text.Trim();
        _proxy.Name = name.Length > 0 ? name : $"{_proxy.KindName} {_proxy.Endpoint}";

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>弹出对话框;确认时把代理档写进清单并返回 true。</summary>
    public static bool TryAsk(Window? owner, ProxyRecord? existing, out ProxyRecord proxy)
    {
        var dialog = new ProxyDialog(existing) { Owner = owner };
        if (dialog.ShowDialog() == true)
        {
            proxy = dialog.Result;
            ProxyStore.Instance.Upsert(proxy);
            return true;
        }

        proxy = null!;
        return false;
    }
}
