using System.Windows;
using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 手动连接对话框的协议预置:shell 裸命令(只敲 ssh / rdp / com 这些)
/// 开弹窗时要直接落在对应协议页 —— 端口默认值、串口/网络字段切换都得跟着对,
/// 不然用户敲 com 弹窗却停在 SSH 页,还得自己点一次页签。
///
/// 【为什么不 ShowDialog】模态弹窗会阻塞测试线程,只构造不显示,断言界面状态。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与主题资源。同集合串行。
[Collection("WPF 共享 Application")]
public class ManualConnectDialogTests
{
    private static readonly Application App = TestApp.Ensure();

    private static void OnUi(Action action) => App.Dispatcher.Invoke(action);

    private static void EnsureTheme()
    {
        if (App.Resources.MergedDictionaries.Any(d =>
                d.Source?.OriginalString.Contains("Themes/Dark.xaml") == true))
            return;

        App.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
        });
    }

    private static ManualConnectDialog Make(HostProtocol preset)
    {
        EnsureTheme();
        return new ManualConnectDialog(preset);
    }

    [Fact]
    public void DefaultCtorStillLandsOnSsh() => OnUi(() =>
    {
        var dialog = Make(HostProtocol.Ssh);

        Assert.Equal(HostProtocol.Ssh, dialog.Protocol);
        Assert.Equal("active", dialog.ProtoSsh.Tag);
        Assert.Equal("22", dialog.PortBox.Text);
        Assert.Equal(Visibility.Visible, dialog.ProbePanel.Visibility);
        Assert.True(dialog.ProbeButton.IsEnabled);
        // SSH 才有私钥格。
        Assert.Equal(Visibility.Visible, dialog.KeyPanel.Visibility);
    });

    [Fact]
    public void PresetRdpLandsOnRdpPageWithDefaultPort() => OnUi(() =>
    {
        var dialog = Make(HostProtocol.Rdp);

        Assert.Equal(HostProtocol.Rdp, dialog.Protocol);
        Assert.Equal("active", dialog.ProtoRdp.Tag);
        Assert.Null(dialog.ProtoSsh.Tag);
        Assert.Equal("3389", dialog.PortBox.Text);
        // RDP 是账号 + 密码,两格都在。
        Assert.Equal(Visibility.Visible, dialog.UserPanel.Visibility);
        Assert.Equal(Visibility.Visible, dialog.SecretPanel.Visibility);
    });

    [Fact]
    public void PresetTelnetJumpsPortTo23() => OnUi(() =>
    {
        var dialog = Make(HostProtocol.Telnet);

        Assert.Equal(HostProtocol.Telnet, dialog.Protocol);
        Assert.Equal("23", dialog.PortBox.Text);
        Assert.Equal(Visibility.Collapsed, dialog.KeyPanel.Visibility);
    });

    [Fact]
    public void EditingProbeTargetClearsStaleResult() => OnUi(() =>
    {
        var dialog = Make(HostProtocol.Ssh);
        dialog.ProbeResultText.Text = "旧结果";
        dialog.ProbeResultText.Visibility = Visibility.Visible;

        dialog.HostBox.Text = "192.0.2.10";

        Assert.Equal(Visibility.Collapsed, dialog.ProbeResultText.Visibility);
        Assert.Equal("", dialog.ProbeResultText.Text);
    });

    [Fact]
    public void PresetSerialSwapsPortForBaudAndHidesCredentials() => OnUi(() =>
    {
        var dialog = Make(HostProtocol.Serial);

        Assert.Equal(HostProtocol.Serial, dialog.Protocol);
        Assert.Equal("串口", dialog.HostLabel.Text);
        Assert.Equal(Visibility.Visible, dialog.BaudPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, dialog.PortPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, dialog.ProbePanel.Visibility);
        // 串口没有账号密码那一套。
        Assert.Equal(Visibility.Collapsed, dialog.UserPanel.Visibility);
        Assert.Equal(Visibility.Collapsed, dialog.SecretPanel.Visibility);
    });
}