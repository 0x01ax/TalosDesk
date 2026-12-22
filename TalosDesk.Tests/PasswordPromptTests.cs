using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 密码弹窗的用户名格测试。
///
/// 【为什么钉这一层】
/// shell 里敲 ssh 裸主机(不带 user@)时,旧弹窗只问密码不问用户名,
/// 空用户名上线只会被设备拒掉,用户还以为是密码错。
/// 现在 SSH/RDP 的弹窗必须带用户名格:缺用户名先补用户名,补了才放行。
///
/// 【为什么不 ShowDialog】
/// 模态弹窗会阻塞测试线程。这里只构造不显示,直接断言可见性/预填/校验逻辑;
/// DialogResult 那一下由 OnConfirm 走 Validate,Validate 单独钉。
/// </summary>
public class PasswordPromptTests
{
    private static PasswordPrompt MakePrompt(DeviceRecord device) => new(device);

    [Fact]
    public void SshPromptShowsUserAndPrefillsKnownOne() => AvaloniaUi.Run(() =>
    {
        var prompt = MakePrompt(new DeviceRecord
        {
            Protocol = HostProtocol.Ssh, Host = "10.0.0.1", Port = 22, User = "root",
        });

        Assert.True(prompt.NeedsUser);
        Assert.True(prompt.UserPanel.IsVisible);
        Assert.Equal("root", prompt.User);
        // 用户名已知:密码空着也先谈校验放行(密码要不要另说,用户名这关已过)。
        Assert.True(prompt.Validate());
    });

    [Fact]
    public void SshWithoutUserBlocksUntilFilled() => AvaloniaUi.Run(() =>
    {
        var prompt = MakePrompt(new DeviceRecord
        {
            Protocol = HostProtocol.Ssh, Host = "10.0.0.1", Port = 22,
        });

        Assert.True(prompt.NeedsUser);
        Assert.True(prompt.UserPanel.IsVisible);
        // 空用户名点「连接」不放行。
        Assert.False(prompt.Validate());

        prompt.UserBox.Text = "  admin  ";
        Assert.True(prompt.Validate());
        Assert.Equal("admin", prompt.User);
    });

    [Fact]
    public void RdpPromptAlsoAsksUser() => AvaloniaUi.Run(() =>
    {
        var prompt = MakePrompt(new DeviceRecord
        {
            Protocol = HostProtocol.Rdp, Host = "10.0.0.2", Port = 3389,
        });

        Assert.True(prompt.NeedsUser);
        Assert.False(prompt.Validate());
    });

    [Fact]
    public void VncPromptHidesUserBox() => AvaloniaUi.Run(() =>
    {
        var prompt = MakePrompt(new DeviceRecord
        {
            Protocol = HostProtocol.Vnc, Host = "10.0.0.3", Port = 5900,
        });

        // VNC 只有密码,没有用户名这一格。
        Assert.False(prompt.NeedsUser);
        Assert.False(prompt.UserPanel.IsVisible);
        Assert.True(prompt.Validate());
    });

    [Fact]
    public void RememberLabelIsPlainAndEnterConfirms() => AvaloniaUi.Run(() =>
    {
        var prompt = MakePrompt(new DeviceRecord
        {
            Protocol = HostProtocol.Ssh, Host = "10.0.0.1", Port = 22, User = "root",
        });

        // 「本机加密存储」字样去掉:勾选框只说「记住密码」,所有协议同一个弹窗。
        Assert.Equal("记住密码", prompt.RememberBox.Content?.ToString());
        // 回车等同点「连接」(默认按钮),Esc 取消 —— 输完不用摸鼠标。
        Assert.True(prompt.ConfirmButton.IsDefault);
        Assert.True(prompt.CancelButton.IsCancel);
    });
}
