using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using TalosDesk.Net;

namespace TalosDesk.Views;

/// <summary>工具页里的网络诊断入口:DNS、TCP、UDP 分开测,结果和限制写清楚。</summary>
public partial class NetworkDiagnosticsView : UserControl
{
    private CancellationTokenSource? _probeCts;
    private bool _probeRunning;

    public NetworkDiagnosticsView()
    {
        InitializeComponent();
        Unloaded += (_, _) => CancelProbe();
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        CancelProbe();
        ClearResult();
    }

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        _ = RunTcpAsync();
    }

    private void OnDns(object sender, RoutedEventArgs e) => _ = RunDnsAsync();

    private void OnTcp(object sender, RoutedEventArgs e) => _ = RunTcpAsync();

    private void OnUdp(object sender, RoutedEventArgs e) => _ = RunUdpAsync();

    private async Task RunDnsAsync() =>
        await RunProbeAsync("dns", async ct =>
        {
            var result = await NetworkProbe.ResolveAsync(
                HostBox.Text.Trim(), NetworkProbe.DefaultTimeoutMs, ct).ConfigureAwait(true);
            return (result.Describe(), result.Status == DnsProbeStatus.Succeeded, false);
        }).ConfigureAwait(true);

    private async Task RunTcpAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadPort(out var port))
            return;

        await RunProbeAsync("tcp", async ct =>
        {
            var result = await NetworkProbe.RunAsync(
                host, port, NetworkProbe.DefaultTimeoutMs, ct).ConfigureAwait(true);
            return (result.Describe(), result.Status == NetworkProbeStatus.Succeeded, false);
        }).ConfigureAwait(true);
    }

    private async Task RunUdpAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadPort(out var port))
            return;

        await RunProbeAsync("udp", async ct =>
        {
            var result = await UdpProbe.RunAsync(
                host, port, NetworkProbe.DefaultTimeoutMs, ct).ConfigureAwait(true);
            var warning = result.Status is UdpProbeStatus.NoResponse;
            return (result.Describe(), result.Status == UdpProbeStatus.Replied, warning);
        }).ConfigureAwait(true);
    }

    private async Task RunProbeAsync(
        string kind,
        Func<CancellationToken, Task<(string Text, bool Success, bool Warning)>> probe)
    {
        if (_probeRunning)
            return;

        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            ShowMessage("主机地址不能为空。", "DangerBrush");
            return;
        }

        var port = 22;
        if (kind != "dns" && !TryReadPort(out port))
            return;

        CancelProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _probeRunning = true;
        UpdateButtons();
        ShowMessage(kind switch
        {
            "dns" => "正在解析 DNS…",
            "tcp" => "正在检测 TCP 端口…",
            _ => "正在发送 UDP 探测报文并等待回复…",
        }, "TextFaintBrush");

        try
        {
            var result = await probe(cts.Token).ConfigureAwait(true);
            if (cts.IsCancellationRequested || !ReferenceEquals(_probeCts, cts))
                return;

            ShowMessage(result.Text, result.Success
                ? "TextBrush"
                : result.Warning ? "WarnBrush" : "DangerBrush");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 修改输入、离开页面或关闭窗口时,旧结果直接丢弃。
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_probeCts, cts))
                ShowMessage($"检测失败:{ex.Message}", "DangerBrush");
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
                _probeRunning = false;
                UpdateButtons();
            }
            cts.Dispose();
        }
    }

    private bool TryReadPort(out int port)
    {
        if (int.TryParse(PortBox.Text.Trim(), out port) && port is >= 1 and <= 65535)
            return true;

        ShowMessage("端口要是 1-65535 之间的数字。", "DangerBrush");
        return false;
    }

    private void CancelProbe() => _probeCts?.Cancel();

    private void UpdateButtons()
    {
        DnsButton.IsEnabled = !_probeRunning;
        TcpButton.IsEnabled = !_probeRunning;
        UdpButton.IsEnabled = !_probeRunning;
    }

    private void ShowMessage(string text, string brushKey)
    {
        ResultText.Text = text;
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
        ResultPanel.Visibility = Visibility.Visible;
    }

    private void ClearResult()
    {
        // XAML 初始化文本框时也会触发 TextChanged,那时结果控件还没建好。
        if (ResultPanel is null || ResultText is null)
            return;

        ResultText.Text = "";
        ResultPanel.Visibility = Visibility.Collapsed;
    }
}
