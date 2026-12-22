using System.Linq;
using System.Reflection;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

public class NetworkDiagnosticsViewTests
{
    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    [Fact]
    public void EachKindShowsOnlyItsOwnParameters() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var pingParams = Field<StackPanel>(view, "_pingParams");
        var dnsParams = Field<StackPanel>(view, "_dnsParams");
        var tcpParams = Field<StackPanel>(view, "_tcpParams");
        var udpParams = Field<StackPanel>(view, "_udpParams");
        var kindPingButton = Field<Button>(view, "_kindPingButton");
        var kindTcpButton = Field<Button>(view, "_kindTcpButton");
        var kindUdpButton = Field<Button>(view, "_kindUdpButton");
        var kindDnsButton = Field<Button>(view, "_kindDnsButton");
        var startButton = Field<Button>(view, "_startButton");
        var tcpPortBox = Field<TextBox>(view, "_tcpPortBox");
        var udpPortBox = Field<TextBox>(view, "_udpPortBox");
        var familyBox = Field<ComboBox>(view, "_familyBox");

        // 默认 Ping:次数/包大小/超时,没有端口
        Assert.True(pingParams.IsVisible);
        Assert.False(dnsParams.IsVisible);
        Assert.False(tcpParams.IsVisible);
        Assert.False(udpParams.IsVisible);
        Assert.Equal("active", kindPingButton.Tag);
        Assert.Equal("开始测试", startButton.Content?.ToString());

        Click(kindTcpButton);
        Assert.False(pingParams.IsVisible);
        Assert.True(tcpParams.IsVisible);
        Assert.Equal("22", tcpPortBox.Text);
        Assert.Null(kindPingButton.Tag);
        Assert.Equal("active", kindTcpButton.Tag);

        Click(kindUdpButton);
        Assert.True(udpParams.IsVisible);
        Assert.Equal("53", udpPortBox.Text);

        Click(kindDnsButton);
        Assert.True(dnsParams.IsVisible);
        Assert.False(udpParams.IsVisible);
        Assert.Equal(0, familyBox.SelectedIndex);
    });

    [Fact]
    public void SwitchingKindDropsTheOldResult() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var resultText = Field<TextBox>(view, "_resultText");
        var resultPanel = Field<Border>(view, "_resultPanel");
        resultText.Text = "Ping 的结果";
        resultPanel.IsVisible = true;

        Click(Field<Button>(view, "_kindTcpButton"));

        // 换成TCP 后,上一条 Ping 的结果不能再留着冒充 TCP 的结论。
        Assert.False(resultPanel.IsVisible);
        Assert.Equal("", resultText.Text ?? "");
    });

    [Fact]
    public void RawOutputBlockIsHiddenUntilThereIsSome() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var rawPanel = Field<Border>(view, "_rawPanel");
        Assert.False(rawPanel.IsVisible);

        // 报错时没有原始输出,黑框不该空着。
        rawPanel.IsVisible = true;
        Click(Field<Button>(view, "_startButton"));

        Assert.False(rawPanel.IsVisible);
    });

    [Fact]
    public void VaultShowsNetworkDiagnosticsPage() => AvaloniaUi.Run(() =>
    {
        var view = new VaultView();

        view.ShowSection(VaultSection.NetworkDiagnostics);

        // 这一页自带内层滚动:整页进铺满槽、外层滚动让开,类型标签才不会跟着结果滚走。
        Assert.IsType<NetworkDiagnosticsView>(Assert.Single(view.PageFillHost.Children));
        Assert.False(view.PageScroll.IsVisible);
    });

    [Fact]
    public void NetworkSettingsTabsSitOutsideTheScrollingBody() => AvaloniaUi.Run(() =>
    {
        var view = new VaultView();

        view.ShowSection(VaultSection.NetworkSettings);

        // 三段标签挂在滚动区上方的固定槽里,正文怎么滚它们都不动。
        var tabs = Assert.IsType<StackPanel>(Assert.Single(view.PageTabsHost.Children));
        Assert.Equal(3, tabs.Children.Count);
        Assert.Equal("路由", ((Button)tabs.Children[0]).Content?.ToString());
        Assert.Equal("系统代理", ((Button)tabs.Children[2]).Content?.ToString());

        // 换到没有二级分段的页:标签槽收起来,外层滚动还回来。
        view.ShowSection(VaultSection.Logs);
        Assert.False(view.PageTabsHost.IsVisible);
        Assert.True(view.PageScroll.IsVisible);
    });

    [Fact]
    public void EditingTargetClearsStaleResult() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var resultText = Field<TextBox>(view, "_resultText");
        var resultPanel = Field<Border>(view, "_resultPanel");
        var rawText = Field<TextBox>(view, "_rawText");
        resultText.Text = "旧结果";
        resultPanel.IsVisible = true;

        Field<TextBox>(view, "_hostBox").Text = "192.0.2.10";
        Dispatcher.UIThread.RunJobs(null);

        Assert.False(resultPanel.IsVisible);
        Assert.Equal("", resultText.Text ?? "");
        Assert.Equal("", rawText.Text ?? "");
    });

    [Fact]
    public void CopyIsOnlyOfferedWhenSomethingCameBack() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var copyButton = Field<Button>(view, "_copyButton");
        Assert.False(copyButton.IsEnabled);

        // 报错文案也是可以复制的。
        Click(Field<Button>(view, "_startButton"));
        Assert.True(copyButton.IsEnabled);

        // 改输入就把旧结果连同复制入口一起收掉。
        Field<TextBox>(view, "_hostBox").Text = "192.0.2.10";
        Dispatcher.UIThread.RunJobs(null);
        Assert.False(copyButton.IsEnabled);
    });

    [Fact]
    public void OutOfRangeParameterIsReportedNotSilentlyClamped() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        Field<TextBox>(view, "_hostBox").Text = "192.0.2.7";
        // 0 现在代表「一直 ping」,越界得用超过上限的数来验。
        Field<TextBox>(view, "_countBox").Text = (PingProbe.MaxCount + 1).ToString();
        Dispatcher.UIThread.RunJobs(null);

        Click(Field<Button>(view, "_startButton"));

        Assert.True(Field<Border>(view, "_resultPanel").IsVisible);
        Assert.Contains("次数", Field<TextBox>(view, "_resultText").Text ?? "");
        Assert.False(Field<Border>(view, "_rawPanel").IsVisible);
    });

    [Fact]
    public void EmptyHostShowsVisibleError() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();

        Click(Field<Button>(view, "_startButton"));

        Assert.True(Field<Border>(view, "_resultPanel").IsVisible);
        Assert.Contains("主机地址不能为空", Field<TextBox>(view, "_resultText").Text ?? "");
    });

    [Fact]
    public void TracepathHasItsOwnParameters() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        var traceParams = Field<StackPanel>(view, "_traceParams");
        var pingParams = Field<StackPanel>(view, "_pingParams");
        var tcpParams = Field<StackPanel>(view, "_tcpParams");
        var maxHopsBox = Field<TextBox>(view, "_maxHopsBox");
        var hopTimeoutBox = Field<TextBox>(view, "_hopTimeoutBox");
        var mtuCheck = Field<CheckBox>(view, "_mtuCheck");
        var kindTraceButton = Field<Button>(view, "_kindTraceButton");

        Click(kindTraceButton);

        Assert.True(traceParams.IsVisible);
        Assert.False(pingParams.IsVisible);
        Assert.False(tcpParams.IsVisible);
        Assert.Equal("20", maxHopsBox.Text);
        Assert.Equal("1000", hopTimeoutBox.Text);
        Assert.True(mtuCheck.IsChecked);
        Assert.Equal("active", kindTraceButton.Tag);
    });

    [Fact]
    public void ChoosingAProxyDisablesIcmpKindsAndFallsBackToTcp() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        SetViaOptions(view,
        [
            new ProbeViaOption("直连", null),
            new ProbeViaOption("办公室", new ProxyRecord
            {
                Kind = ProxyKind.Socks5,
                Host = "10.0.0.9",
                Port = 1080,
            }),
        ]);

        var kindPingButton = Field<Button>(view, "_kindPingButton");
        var kindTraceButton = Field<Button>(view, "_kindTraceButton");
        var kindDnsButton = Field<Button>(view, "_kindDnsButton");
        var kindTcpButton = Field<Button>(view, "_kindTcpButton");
        var kindUdpButton = Field<Button>(view, "_kindUdpButton");
        var viaHint = Field<TextBox>(view, "_viaHint");

        // Ping / Tracepath 走 ICMP、DNS 用本机解析:选了连路就不能再选它们。
        Assert.False(kindPingButton.IsEnabled);
        Assert.False(kindTraceButton.IsEnabled);
        Assert.False(kindDnsButton.IsEnabled);
        Assert.True(kindTcpButton.IsEnabled);
        Assert.True(kindUdpButton.IsEnabled);
        Assert.Equal("active", kindTcpButton.Tag);
        Assert.True(viaHint.IsVisible);
        Assert.Contains("SOCKS5", viaHint.Text ?? "");

        // 换回直连:全部恢复。
        Field<ComboBox>(view, "_viaBox").SelectedIndex = 0;
        Assert.True(kindPingButton.IsEnabled);
        Assert.False(viaHint.IsVisible);
    });

    [Fact]
    public void HttpProxyLeavesUdpUnavailable() => AvaloniaUi.Run(() =>
    {
        var view = new NetworkDiagnosticsView();
        SetViaOptions(view,
        [
            new ProbeViaOption("直连", null),
            new ProbeViaOption("公司出口", new ProxyRecord
            {
                Kind = ProxyKind.Http,
                Host = "10.0.0.9",
                Port = 8080,
            }),
        ]);

        // HTTP CONNECT 只转 TCP,UDP 只能走 SOCKS5。
        Assert.True(Field<Button>(view, "_kindTcpButton").IsEnabled);
        Assert.False(Field<Button>(view, "_kindUdpButton").IsEnabled);
        Assert.Contains("只有 TCP", Field<TextBox>(view, "_viaHint").Text ?? "");
    });

    private static void SetViaOptions(NetworkDiagnosticsView view, List<ProbeViaOption> options)
    {
        var stored = Field<List<ProbeViaOption>>(view, "_viaOptions");
        stored.Clear();
        stored.AddRange(options);

        var viaBox = Field<ComboBox>(view, "_viaBox");
        viaBox.ItemsSource = stored.Select(option => option.Label).ToList();
        viaBox.SelectedIndex = 0;
        viaBox.SelectedIndex = 1;
    }
}
