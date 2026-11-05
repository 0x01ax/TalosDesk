using System.Windows;
using TalosDesk.Theming;

namespace TalosDesk.Hosts;

/// <summary>设备没存口令时临时问一次,输完只用于本次连接,不落盘。</summary>
public partial class PasswordPrompt : Window
{
    public string Password => Input.Password;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    public PasswordPrompt(DeviceRecord device)
    {
        InitializeComponent();
        TargetText.Text = $"{device.Target}:{device.Port}";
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
}
