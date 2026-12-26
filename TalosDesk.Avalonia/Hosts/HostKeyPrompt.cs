using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>严格模式下有界面连接共用的指纹确认;后台线程调用时切回 UI 线程。</summary>
public static class HostKeyPrompt
{
    private static readonly SemaphoreSlim PromptGate = new(1, 1);

    public static bool Confirm(HostKeyVerification verification) => Confirm(verification, CancellationToken.None);

    public static bool Confirm(HostKeyVerification verification, CancellationToken token)
    {
        if (Application.Current is null)
            return false;

        var entered = false;
        try
        {
            if (Dispatcher.UIThread.CheckAccess())
            {
                // UI 线程不能等待后台线程持有的弹窗锁。
                entered = PromptGate.Wait(0, token);
                return entered && Show(verification, token);
            }
            PromptGate.Wait(token);
            entered = true;
            return Dispatcher.UIThread.InvokeAsync(() =>
                !token.IsCancellationRequested && Show(verification, token)).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (entered)
                PromptGate.Release();
        }
    }

    /// <summary>
    /// 同步模态确认:Avalonia 的 ShowDialog 是异步的,连接握手却要一个同步答案。
    /// 弹窗挂起后压一个 DispatcherFrame,等窗口关掉(回调里置 Continue=false)再取结果。
    /// </summary>
    private static bool Show(HostKeyVerification verification, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        if (owner is null)
            return false;

        var endpoint = verification.Endpoint;
        var heading = verification.IsChanged ? Loc.T("主机密钥已变化") : Loc.T("首次连接,请确认主机密钥");
        var text = $"{heading}\n\n" +
                   Loc.T($"用户: {endpoint.User}@{endpoint.Host}:{endpoint.Port}\n") +
                   Loc.T($"算法: {verification.KeySummary}\n") +
                   Loc.T($"指纹: {verification.ActualFingerprint}\n");
        if (verification.IsChanged)
            text += Loc.T($"旧指纹: {verification.ExpectedFingerprint}\n\n") +
                    Loc.T("请通过设备控制台、管理页面或可信渠道核对。变化可能表示设备重装,也可能表示连接被劫持。\n");
        else
            text += Loc.T("\n请通过可信渠道核对后继续。未知指纹默认拒绝。\n");

        var dialog = new ConfirmDialog { Title = Loc.T("SSH 主机密钥") };
        dialog.BodyText.Text = text;

        var frame = new DispatcherFrame();
        var answer = false;
        void Finish(bool value)
        {
            answer = value;
            frame.Continue = false;
        }

        using var registration = token.Register(() => Dispatcher.UIThread.Post(() => dialog.Close(false)));
        dialog.ShowDialog<bool>(owner).ContinueWith(t =>
            Dispatcher.UIThread.Post(() => Finish(t.IsCompletedSuccessfully && t.Result)));
        Dispatcher.UIThread.PushFrame(frame);
        return answer;
    }
}
