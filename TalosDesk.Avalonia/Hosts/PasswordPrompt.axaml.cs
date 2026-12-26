using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace TalosDesk.Hosts;

/// <summary>
/// 设备没存密码时问一次。勾了「记住密码」就由调用方加密落盘,
/// 下次连接不再问;不勾就只用于本次连接。
/// </summary>
public partial class PasswordPrompt : Window
{
    public PasswordPrompt() : this(new DeviceRecord())
    {
    }

    public string Password => Input.Text ?? "";

    /// <summary>弹窗里补填的用户名。SSH/RDP 才有这一格。</summary>
    public string User => (UserBox.Text ?? "").Trim();

    /// <summary>协议要不要用户名:SSH/RDP 是「账号 + 密码」,VNC/Telnet 不是。</summary>
    public bool NeedsUser { get; }

    /// <summary>用户要不要把密码记下来。</summary>
    public bool Remember => RememberBox.IsChecked == true;

    public PasswordPrompt(DeviceRecord device) : this(device, askKeyPassphrase: false)
    {
    }

    /// <summary>同一窗口也可询问私钥口令;此时用户名隐藏,记住选项只作用于私钥口令。</summary>
    public PasswordPrompt(DeviceRecord device, bool askKeyPassphrase)
    {
        InitializeComponent();

        // 带上协议名 —— SSH/RDP/VNC 的密码不是一回事,得让用户知道在给哪种登录输密码。
        TargetText.Text = Loc.T($"{device.ProtocolName} · {device.Target}:{device.Port}");

        NeedsUser = !askKeyPassphrase && device.Protocol is HostProtocol.Ssh or HostProtocol.Rdp;
        if (askKeyPassphrase)
        {
            SecretLabel.Text = Loc.T("私钥口令");
            RememberBox.Content = Loc.T("记住私钥口令");
            RememberBox.IsChecked = false;
            TargetText.Text = Loc.T($"{device.ProtocolName} 私钥 · {device.Target}:{device.Port} · {device.KeyPath}");
        }
        if (NeedsUser)
        {
            UserPanel.IsVisible = true;
            UserBox.Text = device.User;
        }

        // 没写用户名时光标先落在用户名上 —— 缺什么先补什么。
        Opened += (_, _) =>
        {
            if (NeedsUser && User.Length == 0)
                UserBox.Focus();
            else
                Input.Focus();
        };
    }

    private void OnConfirm(object? sender, RoutedEventArgs e)
    {
        if (Validate())
            Close(true);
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

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    /// <summary>询问账户密码。返回值 null = 取消;空串是合法的密码输入。</summary>
    public static async Task<string?> TryAskAsync(Window owner, DeviceRecord device,
        CancellationToken token = default)
    {
        var prompt = new PasswordPrompt(device);
        if (await ShowCancellableAsync(prompt, owner, token) != true)
            return null;

        // 弹窗里补的用户名带回设备 record,本次连接立刻用上。
        if (prompt.NeedsUser)
            device.User = prompt.User;
        return prompt.Password;
    }

    /// <summary>询问私钥口令。空口令允许用于未加密私钥,默认不持久化。返回值 null = 取消。</summary>
    public static async Task<string?> TryAskKeyPassphraseAsync(Window owner, DeviceRecord device,
        CancellationToken token = default)
    {
        var prompt = new PasswordPrompt(device, askKeyPassphrase: true);
        if (await ShowCancellableAsync(prompt, owner, token) != true)
            return null;

        var passphrase = prompt.Password;
        if (prompt.Remember && DeviceStore.Instance.Devices.Any(d => d.Id == device.Id))
        {
            device.RememberKeyPassphrase = true;
            DeviceStore.WriteKeyPassphrase(device, passphrase);
            DeviceStore.Instance.Upsert(device);
        }

        return passphrase;
    }

    private static async Task<bool> ShowCancellableAsync(PasswordPrompt prompt, Window owner, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var registration = token.Register(() => Dispatcher.UIThread.Post(() => prompt.Close(false)));
        var answer = await prompt.ShowDialog<bool>(owner);
        token.ThrowIfCancellationRequested();
        return answer;
    }
}
