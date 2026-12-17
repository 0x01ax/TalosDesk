using Avalonia.Controls;
using Avalonia.Interactivity;
using TalosDesk.Controls;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;

namespace TalosDesk.Views;

/// <summary>
/// 新建 / 编辑一份代理设置。四种中间站共用一个窗口,按类型只显示用得上的字段 ——
/// 分成四个对话框会让"改主意换个类型"变成关掉再开。
/// 对齐 WPF 壳 Views/ProxyDialog.xaml.cs。
/// </summary>
public partial class ProxyDialog : Window
{
    private readonly ProxyRecord _proxy;
    private ProxyKind _kind;
    private DeviceRecord? _device;

    /// <summary>点「保存」之后的结果;取消时这份修改不会被写回清单。</summary>
    public ProxyRecord Result => _proxy;

    public ProxyDialog() : this(null)
    {
    }

    public ProxyDialog(ProxyRecord? existing)
    {
        InitializeComponent();

        _proxy = existing is null ? new ProxyRecord() : existing.Clone();
        _kind = _proxy.Kind;
        _device = DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == _proxy.DeviceId);

        Title = existing is null ? Loc.T("新建代理设置") : Loc.T("编辑代理设置");
        NameBox.Text = _proxy.Name;
        HostBox.Text = _proxy.Host;
        PortBox.Text = (_proxy.Port == 0 ? _proxy.DefaultPort : _proxy.Port).ToString();
        UserBox.Text = _proxy.User;

        // 密码不回填到输入框:它不是给人看的。留空表示沿用已存的那份。
        if (!string.IsNullOrEmpty(_proxy.PasswordCipher))
            ToolTip.SetTip(PasswordBox, Loc.T("已存密码,留空表示不改"));

        ApplyKind();
        RefreshDeviceButton();

        Opened += (_, _) => NameBox.Focus();
    }

    private void OnPickJump(object? sender, RoutedEventArgs e) => SetKind(ProxyKind.Jump);

    private void OnPickSocks(object? sender, RoutedEventArgs e) => SetKind(ProxyKind.Socks5);

    private void OnPickHttp(object? sender, RoutedEventArgs e) => SetKind(ProxyKind.Http);

    private void OnPickTunnel(object? sender, RoutedEventArgs e) => SetKind(ProxyKind.Tunnel);

    private void SetKind(ProxyKind kind)
    {
        _kind = kind;
        ApplyKind();
    }

    private void ApplyKind()
    {
        var jump = _kind == ProxyKind.Jump;
        var tunnel = _kind == ProxyKind.Tunnel;

        JumpButton.Tag = jump ? "active" : null;
        SocksButton.Tag = _kind == ProxyKind.Socks5 ? "active" : null;
        HttpButton.Tag = _kind == ProxyKind.Http ? "active" : null;
        TunnelButton.Tag = tunnel ? "active" : null;

        JumpPanel.IsVisible = jump;
        SocketPanel.IsVisible = !jump && !tunnel;
        TunnelPanel.IsVisible = tunnel;

        if (!jump && !tunnel && string.IsNullOrWhiteSpace(PortBox.Text))
            PortBox.Text = _proxy.DefaultPort.ToString();

        if (tunnel)
            TunnelDetail.Text = DescribeNode(_proxy.Node);

        HintText.Text = _kind switch
        {
            ProxyKind.Jump =>
                Loc.T("先登到这台设备,再用它的 SSH 通道往目标拨。跳板设备自己也可以挂代理设置,多跳就是这样串起来的。"),
            ProxyKind.Socks5 =>
                Loc.T("只做 SOCKS5 的 CONNECT,不走 UDP。私有代理要用户名密码的话填在下面两格。"),
            ProxyKind.Tunnel =>
                Loc.T("节点参数由订阅导入,这个窗口只改名字与备注。要换节点请在「代理设置」里重新导入订阅;") +
                Loc.T("改成其他类型会丢掉这个节点的参数。"),
            _ =>
                Loc.T("只做 HTTP CONNECT 隧道,不转发普通 HTTP 请求。代理要认证时填用户名与密码(Basic)。"),
        };
    }

    private static string DescribeNode(TunnelNode? node)
    {
        if (node is null)
            return Loc.T("(这条设置里没有节点参数 —— 重新导入订阅,或删掉它重建)");

        var lines = new List<string>
        {
            Loc.T($"协议    {node.ProtocolName}"),
            Loc.T($"传输    {node.TransportName}"),
            Loc.T($"地址    {node.Endpoint}"),
            Loc.T($"加密    {(node.Method.Length > 0 ? node.Method : "—")}"),
        };

        if (node.Sni.Length > 0)
            lines.Add($"SNI     {node.Sni}");
        if (node.Path.Length > 0)
            lines.Add(Loc.T($"路径    {node.Path}"));
        if (node.ServiceName.Length > 0)
            lines.Add(Loc.T($"服务名  {node.ServiceName}"));

        if (node.SourceId.Length > 0)
        {
            var source = SubscriptionStore.Instance.Find(node.SourceId);
            lines.Add(Loc.T($"来源    {source?.DisplayName ?? Loc.T("(订阅已删除)")}"));
        }

        var problem = TunnelRules.Unusable(node);
        if (problem is not null)
            lines.Add(Loc.T($"不可用  {problem}"));

        return string.Join("\n", lines);
    }

    private void RefreshDeviceButton()
    {
        DeviceButton.Content = _device is null
            ? Loc.T("还没有 SSH 设备,先去工作区加一台")
            : $"{DisplayName(_device)}    {_device.Target}:{_device.Port}";
    }

    private static string DisplayName(DeviceRecord device) =>
        string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

    private async void OnPickDevice(object? sender, RoutedEventArgs e)
    {
        var entries = new List<(string Text, Action? Action)>();
        foreach (var device in DeviceStore.Instance.Devices.Where(d => d.Protocol == HostProtocol.Ssh))
        {
            var picked = device;
            entries.Add(($"{DisplayName(picked)}    {picked.Target}:{picked.Port}", () =>
            {
                _device = picked;
                RefreshDeviceButton();
            }));
        }

        if (entries.Count == 0)
        {
            await MessageDialog.ShowAsync(this, Loc.T("没有可用设备"), Loc.T("主机清单里还没有 SSH 设备。"));
            return;
        }

        PopupMenu.Show(PopupHost, DeviceButton, entries);
    }

    private async void OnSave(object? sender, RoutedEventArgs e)
    {
        if (_kind == ProxyKind.Tunnel)
        {
            if (_proxy.Node is null)
            {
                await MessageDialog.ShowAsync(this, Loc.T("没有节点"), Loc.T("这条设置里没有节点参数,先在「代理设置」里导入订阅再来改名字。"));
                return;
            }
        }
        else if (_kind == ProxyKind.Jump)
        {
            if (_device is null)
            {
                await MessageDialog.ShowAsync(this, Loc.T("跳板机要选一台 SSH 设备,否则没有地方跳。"), Loc.T("还缺设备"));
                return;
            }

            // 最直接的一环:这条代理设置已经被某台设备用着,又让它去跳那台设备自己。
            var selfLoop = DeviceStore.Instance.Devices
                .FirstOrDefault(d => d.ProxyId == _proxy.Id && d.Id == _device.Id);
            if (selfLoop is not null)
            {
                await MessageDialog.ShowAsync(this, Loc.T("成了个环"),
                    Loc.T($"「{DisplayName(selfLoop)}」正在用这条代理设置,不能让它再经自己跳。换一台跳板设备。"));
                return;
            }
        }
        else
        {
            if (string.IsNullOrWhiteSpace(HostBox.Text))
            {
                await MessageDialog.ShowAsync(this, Loc.T("代理地址不能为空。"), Loc.T("还缺地址"));
                HostBox.Focus();
                return;
            }

            if (!int.TryParse((PortBox.Text ?? "").Trim(), out var port) || port is < 1 or > 65535)
            {
                await MessageDialog.ShowAsync(this, Loc.T("端口要填 1~65535。"), Loc.T("端口不合法"));
                PortBox.Focus();
                return;
            }
        }

        _proxy.Kind = _kind;

        if (_kind == ProxyKind.Tunnel)
        {
            // 节点参数原样留着,只改名。从别的类型转过来时没有节点,这里会保持 null,
            // 上面的校验已经拦住了那种情况。
            _proxy.DeviceId = "";
            _proxy.Host = "";
            _proxy.Port = _proxy.Node?.Port ?? 443;
            _proxy.User = "";
        }
        else
        {
            // 换类型就把节点丢掉:留着会让另一条协议拿着别人的参数去拨,比丢更危险。
            _proxy.Node = null;
            _proxy.DeviceId = _kind == ProxyKind.Jump ? _device!.Id : "";
            _proxy.Host = _kind == ProxyKind.Jump ? "" : (HostBox.Text ?? "").Trim();
            _proxy.Port = _kind == ProxyKind.Jump ? 22 : int.Parse((PortBox.Text ?? "").Trim());
            _proxy.User = _kind == ProxyKind.Jump ? "" : (UserBox.Text ?? "").Trim();
        }

        // 留空 = 不改:编辑时不该因为没重新输入就把已存密码抹掉。
        // 隧道节点的口令在节点参数里,这一格对它没意义。
        var typed = PasswordBox.Text ?? "";
        if (typed.Length > 0 && _kind != ProxyKind.Tunnel)
            _proxy.WritePassword(typed);

        var name = (NameBox.Text ?? "").Trim();
        _proxy.Name = name.Length > 0
            ? name
            : _kind == ProxyKind.Tunnel
                ? $"{_proxy.Node!.ProtocolName} {_proxy.Node.Endpoint}"
                : $"{_proxy.KindName} {_proxy.Endpoint}";

        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    /// <summary>弹出对话框;确认时把代理设置写进清单并返回 true。</summary>
    public static async Task<bool> TryAskAsync(Window? owner, ProxyRecord? existing)
    {
        if (owner is null)
            return false;

        var dialog = new ProxyDialog(existing);
        if (await dialog.ShowDialog<bool>(owner) != true)
            return false;

        ProxyStore.Instance.Upsert(dialog.Result);
        return true;
    }
}
