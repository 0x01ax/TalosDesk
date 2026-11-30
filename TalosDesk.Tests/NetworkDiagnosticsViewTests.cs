using System.Windows;
using System.Windows.Controls;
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
    public void ShowsSeparateDnsTcpUdpButtons() => OnUi(() =>
    {
        var view = Make();

        Assert.Equal("DNS 测试", view.DnsButton.Content);
        Assert.Equal("TCP 测试", view.TcpButton.Content);
        Assert.Equal("UDP 探测", view.UdpButton.Content);
        Assert.Equal(Visibility.Collapsed, view.ResultPanel.Visibility);
        Assert.True(view.DnsButton.IsEnabled);
        Assert.True(view.TcpButton.IsEnabled);
        Assert.True(view.UdpButton.IsEnabled);
    });

    [Fact]
    public void VaultShowsNetworkDiagnosticsPage() => OnUi(() =>
    {
        var view = new VaultView();

        view.ShowSection(VaultSection.NetworkDiagnostics);

        Assert.IsType<NetworkDiagnosticsView>(Assert.Single(view.PageHost.Children));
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
    });

    [Fact]
    public void EmptyHostShowsVisibleError() => OnUi(() =>
    {
        var view = Make();

        view.DnsButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

        Assert.Equal(Visibility.Visible, view.ResultPanel.Visibility);
        Assert.Contains("主机地址不能为空", view.ResultText.Text);
    });
}
