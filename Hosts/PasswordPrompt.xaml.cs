using System.Windows;
using TalosDesk.Chrome;

namespace TalosDesk.Hosts;

/// <summary>设备没存口令时临时问一次,输完只用于本次连接,不落盘。</summary>
public partial class PasswordPrompt : Window
{
    public string Password => Input.Password;

    public PasswordPrompt(DeviceRecord device)
    {
        InitializeComponent();

        // 单层外壳:去掉系统标题栏,我们自己画一层。
        ChromeHost.Apply(this);

        TargetText.Text = $"{device.Target}:{device.Port}";
        Loaded += (_, _) => Input.Focus();
    }

    /// <summary>
    /// 临时主机(不在清单里)的口令框。
    ///
    /// 快捷连接条输一个没保存过的地址时用得上 —— 那时没有 DeviceRecord,
    /// 但弹窗要照常显示「连的是哪台」,不然用户不知道自己在给谁输口令。
    /// </summary>
    public PasswordPrompt(string target)
    {
        InitializeComponent();

        ChromeHost.Apply(this);

        TargetText.Text = target;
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
