using System.Windows;
using TalosDesk.Chrome;

namespace TalosDesk.Hosts;

/// <summary>
/// 设备没存口令时问一次。勾了「记住口令」就由调用方加密落盘,
/// 下次连接不再问;不勾就只用于本次连接。
/// </summary>
public partial class PasswordPrompt : Window
{
    public string Password => Input.Password;

    /// <summary>用户要不要把口令记下来。临时主机路径下恒为 false。</summary>
    public bool Remember => RememberBox.IsChecked == true;

    public PasswordPrompt(DeviceRecord device)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        // 带上协议名 —— SSH/RDP/VNC 的口令不是一回事,得让用户知道在给哪种登录输口令。
        TargetText.Text = $"{device.ProtocolName} · {device.Target}:{device.Port}";
        Loaded += (_, _) => Input.Focus();
    }

    /// <summary>
    /// 临时主机(不在清单里)的口令框。
    ///
    /// 「手动连接主机…」弹窗用得上 —— 那时没有 DeviceRecord,
    /// 但弹窗要照常显示「连的是哪台」,不然用户不知道自己在给谁输口令。
    /// 临时主机无处可存,「记住口令」藏掉。
    /// </summary>
    public PasswordPrompt(string target)
    {
        InitializeComponent();

        ChromeHost.Apply(this);

        TargetText.Text = target;
        RememberBox.Visibility = Visibility.Collapsed;
        Loaded += (_, _) => Input.Focus();
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    public static bool TryAsk(Window owner, DeviceRecord device, out string password)
    {
        var prompt = new PasswordPrompt(device) { Owner = owner };
        if (prompt.ShowDialog() == true)
        {
            password = prompt.Password;
            return true;
        }

        password = string.Empty;
        return false;
    }

    /// <summary>临时主机(不在清单里)的口令框。</summary>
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
