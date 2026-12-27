using Avalonia.Threading;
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
public class ManualConnectDialogTests
{
    private static ManualConnectDialog Make(HostProtocol preset) => new(preset);

    [Fact]
    public void DefaultCtorStillLandsOnSsh() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.Ssh);

        Assert.Equal(HostProtocol.Ssh, dialog.Protocol);
        Assert.Equal("active", dialog.ProtoSsh.Tag);
        Assert.Equal("22", dialog.PortBox.Text);
        Assert.True(dialog.ProbePanel.IsVisible);
        Assert.True(dialog.ProbeButton.IsEnabled);
        // SSH 才有私钥格。
        Assert.True(dialog.KeyPanel.IsVisible);
    });

    [Fact]
    public void PresetRdpLandsOnRdpPageWithDefaultPort() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.Rdp);

        Assert.Equal(HostProtocol.Rdp, dialog.Protocol);
        Assert.Equal("active", dialog.ProtoRdp.Tag);
        Assert.Null(dialog.ProtoSsh.Tag);
        Assert.Equal("3389", dialog.PortBox.Text);
        // RDP 是账号 + 密码,两格都在。
        Assert.True(dialog.UserPanel.IsVisible);
        Assert.True(dialog.SecretPanel.IsVisible);
    });

    [Fact]
    public void PresetTelnetJumpsPortTo23() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.Telnet);

        Assert.Equal(HostProtocol.Telnet, dialog.Protocol);
        Assert.Equal("23", dialog.PortBox.Text);
        Assert.False(dialog.KeyPanel.IsVisible);
    });

    [Fact]
    public void EditingProbeTargetClearsStaleResult() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.Ssh);
        dialog.ProbeResultText.Text = "旧结果";
        dialog.ProbeResultText.IsVisible = true;

        dialog.HostBox.Text = "192.0.2.10";
        Dispatcher.UIThread.RunJobs(null);

        Assert.False(dialog.ProbeResultText.IsVisible);
        Assert.Equal("", dialog.ProbeResultText.Text);
    });

    [Fact]
    public void PresetSerialSwapsPortForBaudAndHidesCredentials() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.Serial);

        Assert.Equal(HostProtocol.Serial, dialog.Protocol);
        Assert.Equal("串口", dialog.HostLabel.Text);
        Assert.True(dialog.BaudPanel.IsVisible);
        Assert.False(dialog.PortPanel.IsVisible);
        Assert.False(dialog.ProbePanel.IsVisible);
        // 串口没有账号密码那一套。
        Assert.False(dialog.UserPanel.IsVisible);
        Assert.False(dialog.SecretPanel.IsVisible);
    });

    [Fact]
    public void PresetTalosLinkInlineWithoutAddressOrCredentials() => AvaloniaUi.Run(() =>
    {
        var dialog = Make(HostProtocol.TalosLink);

        Assert.Equal(HostProtocol.TalosLink, dialog.Protocol);
        Assert.Equal("active", dialog.ProtoTalosLink.Tag);
        Assert.Equal("36971", dialog.PortBox.Text);
        Assert.True(dialog.TalosLinkPanel.IsVisible);
        Assert.False(dialog.HostGrid.IsVisible);
        Assert.False(dialog.ProbePanel.IsVisible);
        Assert.False(dialog.UserPanel.IsVisible);
        Assert.False(dialog.SecretPanel.IsVisible);
        Assert.False(dialog.KeyPanel.IsVisible);
        Assert.False(dialog.KeyPassphrasePanel.IsVisible);
    });
}
