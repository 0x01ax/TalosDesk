using TalosDesk.Rdp;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 断线自动重连的判定与被挤下线(ERRINFO 0x5)的断开原因。
/// 以前被别处登录挤下线也 1 秒后自动重连,同账户两个客户端互顶没完,
/// 服务端会话还会卡在登录过渡界面。
/// </summary>
public class RemoteReconnectTests
{
    [Fact]
    public void AbruptCloseAutoReconnects()
    {
        Assert.True(RemotePane.ShouldAutoReconnect(1, null));
    }

    [Fact]
    public void NormalLogoutDoesNotAutoReconnect()
    {
        Assert.False(RemotePane.ShouldAutoReconnect(0, null));
    }

    [Fact]
    public void DisconnectedByOtherConnectionDoesNotAutoReconnect()
    {
        Assert.False(RemotePane.ShouldAutoReconnect(1, RdpErrorInfo.DisconnectedByOtherConnection));
    }

    [Fact]
    public void ServerErrorInfoNeverAutoReconnects()
    {
        // 服务端给了 Set Error Info 就是它主动终止了本次连接:空闲超时、用户注销、
        // 没给原因(0x0)、关机都一样。立刻重连会把对方顶掉或原地打转,远端卡在登录过渡界面。
        Assert.False(RemotePane.ShouldAutoReconnect(1, 0x00000003u));
        Assert.False(RemotePane.ShouldAutoReconnect(1, RdpErrorInfo.None));
        Assert.False(RemotePane.ShouldAutoReconnect(1, 0x0000000Cu));
        Assert.False(RemotePane.ShouldAutoReconnect(1, RdpErrorInfo.ServerShutdown));
    }

    [Fact]
    public void DisconnectReasonDescribesEmptyErrorInfo()
    {
        var reason = RemotePane.DescribeDisconnect(1, RdpErrorInfo.None);
        Assert.Contains("服务端主动断开", reason);
        Assert.DoesNotContain("退出码", reason);
    }

    [Fact]
    public void DisconnectReasonShowsServerErrorInfo()
    {
        var reason = RemotePane.DescribeDisconnect(1, RdpErrorInfo.DisconnectedByOtherConnection);
        Assert.Contains("挤下线", reason);
        Assert.DoesNotContain("退出码", reason);
    }

    [Fact]
    public void DisconnectReasonWithoutErrorInfoFallsBackToCode()
    {
        Assert.Contains("退出码 1", RemotePane.DescribeDisconnect(1));
    }

    [Fact]
    public void DisconnectUltimatumMatchesMcsTemplate()
    {
        // 02 F0 80 = X.224 Data;21 80 = disconnectProviderUltimatum,
        // reason=rn-user-requested(按 FreeRDP 注释的 T.125 PER 模板)。
        Assert.Equal([0x02, 0xF0, 0x80, 0x21, 0x80], RdpMcs.BuildDisconnectProviderUltimatum());
    }

    [Fact]
    public void FocusedAlivePaneGrabsKeyboard()
    {
        Assert.True(RemotePane.ShouldGrabKeyboard(isFocused: true, isAlive: true));
    }

    [Fact]
    public void FocusedDisconnectedPaneDoesNotGrabKeyboard()
    {
        // 已断开的窗格被点击/聚焦时,以前照样挂键盘托管:没有会话可转发,
        // 钩子却把本地击键吞掉,用户点别处打字全丢。
        Assert.False(RemotePane.ShouldGrabKeyboard(isFocused: true, isAlive: false));
    }

    [Fact]
    public void UnfocusedPaneNeverGrabsKeyboard()
    {
        Assert.False(RemotePane.ShouldGrabKeyboard(isFocused: false, isAlive: true));
        Assert.False(RemotePane.ShouldGrabKeyboard(isFocused: false, isAlive: false));
    }
}
