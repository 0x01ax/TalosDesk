using System.Windows;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>严格模式下有界面连接共用的指纹确认;后台线程调用时会切回 UI Dispatcher。</summary>
public static class HostKeyPrompt
{
    public static bool Confirm(HostKeyVerification verification)
    {
        var app = Application.Current;
        var uiDispatcher = app?.Dispatcher;
        if (app is null || uiDispatcher is null || uiDispatcher.HasShutdownStarted)
            return false;

        return uiDispatcher.Invoke(() =>
        {
            var owner = app.MainWindow;
            var endpoint = verification.Endpoint;
            var heading = verification.IsChanged ? "主机密钥已变化" : "首次连接,请确认主机密钥";
            var text = $"{heading}\n\n" +
                       $"用户: {endpoint.User}@{endpoint.Host}:{endpoint.Port}\n" +
                       $"算法: {verification.KeySummary}\n" +
                       $"指纹: {verification.ActualFingerprint}\n";
            if (verification.IsChanged)
                text += $"旧指纹: {verification.ExpectedFingerprint}\n\n" +
                        "请通过设备控制台、管理页面或可信渠道核对。变化可能表示设备重装,也可能表示连接被劫持。\n";
            else
                text += "\n请通过可信渠道核对后继续。未知指纹默认拒绝。\n";

            var answer = owner is null
                ? MessageBox.Show(text, "SSH 主机密钥", MessageBoxButton.YesNo, MessageBoxImage.Warning)
                : MessageBox.Show(owner, text, "SSH 主机密钥", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            return answer == MessageBoxResult.Yes;
        });
    }
}
