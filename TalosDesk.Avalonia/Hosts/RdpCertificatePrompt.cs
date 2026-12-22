using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Rdp;

namespace TalosDesk.Hosts;

/// <summary>
/// RDP 服务端证书指纹变化时的人工确认;后台线程调用时切回 UI 线程,
/// 同步模态的做法与 <see cref="HostKeyPrompt"/> 一致(建连在 ThreadPool 线程上跑)。
/// </summary>
public static class RdpCertificatePrompt
{
    public static bool Confirm(RdpCertificateVerification verification)
    {
        if (Application.Current is null)
            return false;

        if (Dispatcher.UIThread.CheckAccess())
            return Show(verification);

        try
        {
            return Dispatcher.UIThread.InvokeAsync(() => Show(verification)).GetAwaiter().GetResult();
        }
        catch
        {
            return false;
        }
    }

    private static bool Show(RdpCertificateVerification verification)
    {
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null)
            return false;

        var text = Loc.T("RDP 服务端证书指纹已变化") + "\n\n" +
                   Loc.T($"主机: {verification.Host}:{verification.Port}\n") +
                   Loc.T($"证书: {verification.Subject}\n") +
                   Loc.T($"当前指纹: {verification.ActualFingerprint}\n") +
                   Loc.T($"记录指纹: {verification.ExpectedFingerprint}\n\n") +
                   Loc.T("请通过设备控制台或可信渠道核对。变化可能表示设备重装或证书更换,也可能表示连接被劫持。\n");

        var dialog = new ConfirmDialog { Title = Loc.T("RDP 服务端证书") };
        dialog.BodyText.Text = text;

        var frame = new DispatcherFrame();
        var answer = false;
        void Finish(bool value)
        {
            answer = value;
            frame.Continue = false;
        }

        dialog.ShowDialog<bool>(owner).ContinueWith(t =>
            Dispatcher.UIThread.Post(() => Finish(t.IsCompletedSuccessfully && t.Result)));
        Dispatcher.UIThread.PushFrame(frame);
        return answer;
    }
}
