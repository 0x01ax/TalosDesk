using System.Windows;
using System.Windows.Controls;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

// 【不能和其他 WPF 类并行跑】共用进程级 Application 与主题资源。同集合串行。
[Collection("WPF 共享 Application")]
public class NetworkDiagnosticsViewTests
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

    private static NetworkDiagnosticsView Make()
    {
        EnsureTheme();
        return new NetworkDiagnosticsView();
    }

    [Fact]
    public void EachKindShowsOnlyItsOwnParameters() => OnUi(() =>
    {
        var view = Make();

        // 默认 Ping:次数/包大小/超时,没有端口
        Assert.Equal(Visibility.Visible, view.PingParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.DnsParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.TcpParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.UdpParams.Visibility);
        Assert.Equal("active", view.KindPingButton.Tag);
        Assert.Equal("开始测试", view.StartButton.Content);

        view.KindTcpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Collapsed, view.PingParams.Visibility);
        Assert.Equal(Visibility.Visible, view.TcpParams.Visibility);
        Assert.Equal("22", view.TcpPortBox.Text);
        Assert.Null(view.KindPingButton.Tag);
        Assert.Equal("active", view.KindTcpButton.Tag);

        view.KindUdpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, view.UdpParams.Visibility);
        Assert.Equal("53", view.UdpPortBox.Text);

        view.KindDnsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Visibility.Visible, view.DnsParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.UdpParams.Visibility);
        Assert.Equal(0, view.FamilyBox.SelectedIndex);
    });

    [Fact]
    public void SwitchingKindDropsTheOldResult() => OnUi(() =>
    {
        var view = Make();
        view.ResultText.Text = "Ping 的结果";
        view.ResultPanel.Visibility = Visibility.Visible;

        view.KindTcpButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        // 换成TCP 后,上一条 Ping 的结果不能再留着冒充 TCP 的结论。
        Assert.Equal(Visibility.Collapsed, view.ResultPanel.Visibility);
        Assert.Equal("", view.ResultText.Text);
    });

    [Fact]
    public void RawOutputBlockIsHiddenUntilThereIsSome() => OnUi(() =>
    {
        var view = Make();
        Assert.Equal(Visibility.Collapsed, view.RawPanel.Visibility);

        // 报错时没有原始输出,黑框不该空着。
        view.RawPanel.Visibility = Visibility.Visible;
        view.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(Visibility.Collapsed, view.RawPanel.Visibility);
    });

    [Fact]
    public void VaultShowsNetworkDiagnosticsPage() => OnUi(() =>
    {
        // 单独跑这个用例时没人先加载主题,UiFont 这类 StaticResource 就找不到。
        EnsureTheme();
        var view = new VaultView();

        view.ShowSection(VaultSection.NetworkDiagnostics);

        // 这一页自带内层滚动:整页进铺满槽、外层滚动让开,类型标签才不会跟着结果滚走。
        Assert.IsType<NetworkDiagnosticsView>(Assert.Single(view.PageFillHost.Children));
        Assert.Equal(Visibility.Collapsed, view.PageScroll.Visibility);
    });

    [Fact]
    public void NetworkSettingsTabsSitOutsideTheScrollingBody() => OnUi(() =>
    {
        EnsureTheme();
        var view = new VaultView();

        view.ShowSection(VaultSection.NetworkSettings);

        // 三段标签挂在滚动区上方的固定槽里,正文怎么滚它们都不动。
        var tabs = Assert.IsType<StackPanel>(Assert.Single(view.PageTabsHost.Children));
        Assert.Equal(3, tabs.Children.Count);
        Assert.Equal("路由", ((Button)tabs.Children[0]).Content);
        Assert.Equal("系统代理", ((Button)tabs.Children[2]).Content);

        // 换到没有二级分段的页:标签槽收起来,外层滚动还回来。
        view.ShowSection(VaultSection.Logs);
        Assert.Equal(Visibility.Collapsed, view.PageTabsHost.Visibility);
        Assert.Equal(Visibility.Visible, view.PageScroll.Visibility);
    });

    [Fact]
    public void EditingTargetClearsStaleResult() => OnUi(() =>
    {
        var view = Make();
        view.ResultText.Text = "旧结果";
        view.ResultPanel.Visibility = Visibility.Visible;

        view.HostBox.Text = "192.0.2.10";

        Assert.Equal(Visibility.Collapsed, view.ResultPanel.Visibility);
        Assert.Equal("", view.ResultText.Text);
        Assert.Equal("", view.RawText.Text);
    });

    [Fact]
    public void CopyIsOnlyOfferedWhenSomethingCameBack() => OnUi(() =>
    {
        var view = Make();
        Assert.False(view.CopyButton.IsEnabled);

        // 报错文案也是可以复制的。
        view.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.True(view.CopyButton.IsEnabled);

        // 改输入就把旧结果连同复制入口一起收掉。
        view.HostBox.Text = "192.0.2.10";
        Assert.False(view.CopyButton.IsEnabled);
    });

    [Fact]
    public void OutOfRangeParameterIsReportedNotSilentlyClamped() => OnUi(() =>
    {
        var view = Make();
        view.HostBox.Text = "192.0.2.7";
        // 0 现在代表「一直 ping」,越界得用超过上限的数来验。
        view.CountBox.Text = (PingProbe.MaxCount + 1).ToString();

        view.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(Visibility.Visible, view.ResultPanel.Visibility);
        Assert.Contains("次数", view.ResultText.Text);
        Assert.Equal(Visibility.Collapsed, view.RawPanel.Visibility);
    });

    [Fact]
    public void EmptyHostShowsVisibleError() => OnUi(() =>
    {
        var view = Make();

        view.StartButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(Visibility.Visible, view.ResultPanel.Visibility);
        Assert.Contains("主机地址不能为空", view.ResultText.Text);
    });

    [Fact]
    public void TracepathHasItsOwnParameters() => OnUi(() =>
    {
        var view = Make();

        view.KindTraceButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(Visibility.Visible, view.TraceParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.PingParams.Visibility);
        Assert.Equal(Visibility.Collapsed, view.TcpParams.Visibility);
        Assert.Equal("20", view.MaxHopsBox.Text);
        Assert.Equal("1000", view.HopTimeoutBox.Text);
        Assert.True(view.MtuCheck.IsChecked);
        Assert.Equal("active", view.KindTraceButton.Tag);
    });

    [Fact]
    public void ChoosingAProxyDisablesIcmpKindsAndFallsBackToTcp() => OnUi(() =>
    {
        var view = Make();
        view.ViaBox.ItemsSource = new[]
        {
            new ProbeViaOption("直连", null),
            new ProbeViaOption("办公室", new ProxyRecord
            {
                Kind = ProxyKind.Socks5,
                Host = "10.0.0.9",
                Port = 1080,
            }),
        };

        view.ViaBox.SelectedIndex = 1;

        // Ping / Tracepath 走 ICMP、DNS 用本机解析:选了连路就不能再选它们。
        Assert.False(view.KindPingButton.IsEnabled);
        Assert.False(view.KindTraceButton.IsEnabled);
        Assert.False(view.KindDnsButton.IsEnabled);
        Assert.True(view.KindTcpButton.IsEnabled);
        Assert.True(view.KindUdpButton.IsEnabled);
        Assert.Equal("active", view.KindTcpButton.Tag);
        Assert.Equal(Visibility.Visible, view.ViaHint.Visibility);
        Assert.Contains("SOCKS5", view.ViaHint.Text);

        // 换回直连:全部恢复。
        view.ViaBox.SelectedIndex = 0;
        Assert.True(view.KindPingButton.IsEnabled);
        Assert.Equal(Visibility.Collapsed, view.ViaHint.Visibility);
    });

    [Fact]
    public void HttpProxyLeavesUdpUnavailable() => OnUi(() =>
    {
        var view = Make();
        view.ViaBox.ItemsSource = new[]
        {
            new ProbeViaOption("直连", null),
            new ProbeViaOption("公司出口", new ProxyRecord
            {
                Kind = ProxyKind.Http,
                Host = "10.0.0.9",
                Port = 8080,
            }),
        };

        view.ViaBox.SelectedIndex = 1;

        // HTTP CONNECT 只转 TCP,UDP 只能走 SOCKS5。
        Assert.True(view.KindTcpButton.IsEnabled);
        Assert.False(view.KindUdpButton.IsEnabled);
        Assert.Contains("只有 TCP", view.ViaHint.Text);
    });
}
