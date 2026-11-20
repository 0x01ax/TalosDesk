using System.Windows;
using TalosDesk.Chrome;

namespace TalosDesk.Hosts;

/// <summary>
/// 设备没存密码时问一次。勾了「记住密码」就由调用方加密落盘,
/// 下次连接不再问;不勾就只用于本次连接。
/// </summary>
public partial class PasswordPrompt : Window
{
    public string Password => Input.Password;

    /// <summary>弹窗里补填的用户名。SSH/RDP 才有这一格。</summary>
    public string User => UserBox.Text.Trim();

    /// <summary>协议要不要用户名:SSH/RDP 是「账号 + 密码」,VNC/Telnet 不是。</summary>
    public bool NeedsUser { get; }

    /// <summary>用户要不要把密码记下来。临时主机路径下恒为 false。</summary>
    public bool Remember => RememberBox.IsChecked == true;

    public PasswordPrompt(DeviceRecord device)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        // 带上协议名 —— SSH/RDP/VNC 的密码不是一回事,得让用户知道在给哪种登录输密码。
        TargetText.Text = $"{device.ProtocolName} · {device.Target}:{device.Port}";

        NeedsUser = device.Protocol is HostProtocol.Ssh or HostProtocol.Rdp;
        if (NeedsUser)
        {
            UserPanel.Visibility = Visibility.Visible;
            UserBox.Text = device.User;
        }

        // 没写用户名时光标先落在用户名上 —— 缺什么先补什么。
        Loaded += (_, _) =>
        {
            if (NeedsUser && User.Length == 0)
                UserBox.Focus();
            else
                Input.Focus();
        };
    }

    /// <summary>
    /// 临时主机(不在清单里)的密码框。
    ///
    /// 「手动连接主机…」弹窗用得上 —— 那时没有 DeviceRecord,
    /// 但弹窗要照常显示「连的是哪台」,不然用户不知道自己在给谁输密码。
    /// 临时主机无处可存,「记住密码」藏掉。
    /// </summary>
    public PasswordPrompt(string target)
    {
        InitializeComponent();

        ChromeHost.Apply(this);

        TargetText.Text = target;
        RememberBox.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => Input.Focus();
    }

    private void OnConfirm(object sender, RoutedEventArgs e)
    {
        if (Validate())
            DialogResult = true;
    }

    /// <summary>SSH/RDP 空用户名不放行:焦点落回用户名格,弹窗不关。</summary>
    internal bool Validate()
    {
        if (NeedsUser && User.Length == 0)
        {
            UserBox.Focus();
            return false;
        }

        return true;
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    public static bool TryAsk(Window owner, DeviceRecord device, out string password)
    {
        var prompt = new PasswordPrompt(device) { Owner = owner };
        if (prompt.ShowDialog() == true)
        {
            password = prompt.Password;
            // 弹窗里补的用户名带回设备 record,本次连接立刻用上。
            if (prompt.NeedsUser)
                device.User = prompt.User;
            return true;
        }

        password = string.Empty;
        return false;
    }

    /// <summary>临时主机(不在清单里)的密码框。</summary>
    public static bool TryAsk(Window owner, string target, out string password)
    {
        var prompt = new PasswordPrompt(target) { Owner = owner };
        if (prompt.ShowDialog() == true)
        {
            password = prompt.Password;
            return true;
        }

        password = string.Empty;
        return false;
    }
}
