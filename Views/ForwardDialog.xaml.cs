using System.Windows;
using System.Windows.Controls;
using TalosDesk.Hosts;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 新建 / 编辑一条转发规则。只选方向和两端,不在这里建连接 ——
/// 保存后由列表上的「启动」按钮去连,规则可以存着不用。
/// </summary>
public partial class ForwardDialog : Window
{
    private readonly ForwardRule _rule;
    private DeviceRecord? _device;
    private ForwardDirection _direction;

    /// <summary>点「保存」之后的规则;取消时这份修改不会被写回清单。</summary>
    public ForwardRule Result => _rule;

    public ForwardDialog(ForwardRule? existing)
    {
        InitializeComponent();

        _rule = existing is null ? new ForwardRule() : Clone(existing);
        _direction = _rule.Direction;
        _device = ForwardStore.Instance.FindDevice(_rule)
            ?? DeviceStore.Instance.Devices.FirstOrDefault(d => d.Protocol == HostProtocol.Ssh);

        Title = existing is null ? "新建转发规则" : "编辑转发规则";
        NameBox.Text = _rule.Name;
        ListenHostBox.Text = _rule.BindHost;
        ListenPortBox.Text = _rule.ListenPort.ToString();
        TargetHostBox.Text = _rule.TargetHost;
        TargetPortBox.Text = _rule.TargetPort.ToString();

        ApplyDirection();
        RefreshDeviceButton();

        Loaded += (_, _) => NameBox.Focus();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    private static ForwardRule Clone(ForwardRule source) => new()
    {
        Id = source.Id,
        DeviceId = source.DeviceId,
        Name = source.Name,
        Direction = source.Direction,
        BindHost = source.BindHost,
        ListenPort = source.ListenPort,
        TargetHost = source.TargetHost,
        TargetPort = source.TargetPort,
        Note = source.Note,
    };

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
            // 设备名后面带上地址:同名的两台机器(比如都叫"核心交换机")靠这一列才分得开。
            var item = new MenuItem
            {
                // Header 用 TextBlock:字符串里的下划线会被当成助记符吃掉(主机名带下划线时看得到)。
                Header = new TextBlock
                {
                    Text = $"{DisplayName(device)}    {device.Target}:{device.Port}",
                },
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

    private void OnPickLocal(object sender, RoutedEventArgs e) => SetDirection(ForwardDirection.Local);

    private void OnPickRemote(object sender, RoutedEventArgs e) => SetDirection(ForwardDirection.Remote);

    private void SetDirection(ForwardDirection direction)
    {
        _direction = direction;
        ApplyDirection();
    }

    private void ApplyDirection()
    {
        var local = _direction == ForwardDirection.Local;
        LocalButton.Tag = local ? "active" : null;
        RemoteButton.Tag = local ? null : "active";

        ListenHostLabel.Text = local ? "本机监听地址" : "服务端监听地址";
        TargetHostLabel.Text = local ? "目标地址(服务端视角)" : "目标地址(本机视角)";

        HintText.Text = local
            ? "连本机监听地址上的端口,就等于从服务端去连目标地址。目标地址是服务端那份网络视图里的地址。"
            : "由服务端开监听端口,凡连到服务端这个端口的连接,回连到本机的目标地址。防火墙要放行服务端那一侧的监听端口。";

        // 动态端口对两边都合法(0 = 自动分配),但 -R 时只有服务端知道自己分到了哪个,启动后看状态。
        ListenPortBox.ToolTip = local
            ? "填 0 由系统分配,实际端口在规则卡片上显示"
            : "填 0 交由 sshd 分配,实际端口在规则卡片上显示(部分老 sshd 不支持)";
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        if (_device is null)
        {
            MessageBox.Show(this, "先选一台 SSH 设备:转发是搭在它的连接上的。", "还缺设备",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var bindHost = ListenHostBox.Text.Trim();
        if (bindHost.Length == 0)
            bindHost = "127.0.0.1";

        if (!int.TryParse(ListenPortBox.Text.Trim(), out var listenPort) || listenPort is < 0 or > 65535)
        {
            MessageBox.Show(this, "监听端口要填 0~65535。0 表示自动分配。", "端口不合法",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            ListenPortBox.Focus();
            return;
        }

        var targetHost = TargetHostBox.Text.Trim();
        if (targetHost.Length == 0)
        {
            MessageBox.Show(this, "目标地址不能为空。", "还缺目标", MessageBoxButton.OK, MessageBoxImage.Warning);
            TargetHostBox.Focus();
            return;
        }

        if (!int.TryParse(TargetPortBox.Text.Trim(), out var targetPort) || targetPort is < 1 or > 65535)
        {
            MessageBox.Show(this, "目标端口要填 1~65535。", "端口不合法",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            TargetPortBox.Focus();
            return;
        }

        _rule.DeviceId = _device.Id;
        _rule.Direction = _direction;
        _rule.BindHost = bindHost;
        _rule.ListenPort = listenPort;
        _rule.TargetHost = targetHost;
        _rule.TargetPort = targetPort;

        var typed = NameBox.Text.Trim();
        // 名字空着就按时序本身生成一个,列表里不会出现一堆没标题的卡片。
        _rule.Name = typed.Length > 0 ? typed : $"{_rule.DirectionLabel} {_rule.RouteText}";

        DialogResult = true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>弹出对话框;确认时把规则写进清单并返回 true。</summary>
    public static bool TryAsk(Window? owner, ForwardRule? existing, out ForwardRule rule)
    {
        var dialog = new ForwardDialog(existing) { Owner = owner };
        if (dialog.ShowDialog() == true)
        {
            rule = dialog.Result;
            ForwardStore.Instance.Upsert(rule);
            return true;
        }

        rule = null!;
        return false;
    }
}
