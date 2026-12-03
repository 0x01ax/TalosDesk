using System.Net.Sockets;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using TalosDesk.Hosts;
using TalosDesk.Net;

namespace TalosDesk.Views;

/// <summary>
/// 工具页里的网络诊断入口:Ping / Tracepath / DNS / TCP / UDP,可选「连路」。
///
/// 【布局】第一行只回答「测什么」和「开始/取消」,第二行才回答「测谁、怎么测」。
/// 两件事挤在一行时,换测试类型会让整排控件跳位,眼睛每次都得重新找入口。
///
/// 【为什么先选类型再跑】五类测试的参数不是一套:次数和包大小只对 Ping 有意义,
/// 端口只对 TCP/UDP 有意义,地址族只对 DNS 有意义,跳数只对 Tracepath 有意义。
/// 并排摆出来共用一行,等于让人自己猜「端口填了会不会影响 Ping」。
///
/// 【连路】选了代理之后,Ping / Tracepath(ICMP)和 DNS(本机解析)都过不去,
/// 所以那三个 chip 直接禁用,并在下面写清楚原因 —— 不让人点了才知道。
///
/// 结果一律分三段:Tracepath 跳表、原始输出(等宽可复制)、分析,最后给下一步动作。
/// </summary>
public partial class NetworkDiagnosticsView : UserControl
{
    // UDP 载荷上限:探测包不是数据通道,几百字节足够触发应答,再大就变成压测了。
    private const int MaxUdpPayloadBytes = 512;

    private CancellationTokenSource? _probeCts;
    private bool _probeRunning;
    private bool _cancelRequested;
    private ProbeKind _kind = ProbeKind.Ping;
    private string _lastReport = "";
    private FontFamily? _monoFamily;

    // 一直 ping 的逐包回显:已写入原始输出的包数与收到的包数。
    private int _livePingSent;
    private int _livePingReceived;
    private bool _livePingActive;

    public NetworkDiagnosticsView()
    {
        InitializeComponent();
        LoadViaOptions();
        Unloaded += (_, _) => CancelProbe();
    }

    private enum ProbeKind
    {
        Ping,
        Tracepath,
        Dns,
        Tcp,
        Udp,
    }

    /// <summary>一条「接着这么查」的建议:换好类型与参数,点一下就跑。</summary>
    private sealed record ProbeStep(string Label, ProbeKind Kind, string Host, int? Port = null);

    /// <summary>一次探测要显示的全部东西。</summary>
    /// <param name="HideRaw">跳表已经把这堆行摆好了时不再重复贴一份原始输出(复制报告里仍有)。</param>
    private sealed record ProbeReport(
        string Title,
        string Meta,
        string Raw,
        string Analysis,
        ProbeTone Tone,
        IReadOnlyList<TraceHop>? Hops = null,
        IReadOnlyList<ProbeStep>? Next = null,
        bool HideRaw = false);

    // ---- 连路 ----

    private ProxyRecord? SelectedProxy => (ViaBox.SelectedItem as ProbeViaOption)?.Proxy;

    /// <summary>代理设置是全局清单,页面每次进来都重建一份,免得看到已经删掉的路。</summary>
    private void LoadViaOptions()
    {
        var options = new List<ProbeViaOption> { new("直连", null) };
        foreach (var proxy in ProxyStore.Instance.Proxies
                     .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            options.Add(new ProbeViaOption(proxy.MenuLabel, proxy));
        }

        ViaBox.ItemsSource = options;
        ViaBox.SelectedIndex = 0;
    }

    private void OnViaChanged(object sender, SelectionChangedEventArgs e)
    {
        var via = SelectedProxy;

        // 代理只转 TCP(UDP 只有 SOCKS5 能过):当前类型过不去就自动让到 TCP,
        // 不让「填完参数点了才开始报错」。
        if (via is not null && !KindSupportsVia(_kind, via))
            SwitchKind(ProbeKind.Tcp);
        else
        {
            CancelProbe();
            ClearResult();
        }

        UpdateKindAvailability();
    }

    private static bool KindSupportsVia(ProbeKind kind, ProxyRecord proxy) => kind switch
    {
        ProbeKind.Tcp => true,
        ProbeKind.Udp => proxy.Kind == ProxyKind.Socks5,
        _ => false,
    };

    private void UpdateKindAvailability()
    {
        var via = SelectedProxy;
        var socks = via is not null && via.Kind == ProxyKind.Socks5;

        KindPingButton.IsEnabled = via is null;
        KindTraceButton.IsEnabled = via is null;
        KindDnsButton.IsEnabled = via is null;
        KindUdpButton.IsEnabled = via is null || socks;

        if (via is null)
        {
            ViaHint.Text = "";
            ViaHint.Visibility = Visibility.Collapsed;
            return;
        }

        ViaHint.Text = socks
            ? $"已选连路「{ProxyProbe.DescribeVia(via)}」:TCP 与 UDP 都经它转发;Ping / Tracepath 靠 ICMP、DNS 用本机解析,都不经过代理。"
            : $"已选连路「{ProxyProbe.DescribeVia(via)}」:只有 TCP 能过(HTTP CONNECT 与跳板机只转 TCP);Ping / Tracepath 靠 ICMP、DNS 用本机解析,都不经过代理。";
        ViaHint.Visibility = Visibility.Visible;
    }

    // ---- 类型切换 ----

    private void OnKindPing(object sender, RoutedEventArgs e) => SwitchKind(ProbeKind.Ping);

    private void OnKindTrace(object sender, RoutedEventArgs e) => SwitchKind(ProbeKind.Tracepath);

    private void OnKindDns(object sender, RoutedEventArgs e) => SwitchKind(ProbeKind.Dns);

    private void OnKindTcp(object sender, RoutedEventArgs e) => SwitchKind(ProbeKind.Tcp);

    private void OnKindUdp(object sender, RoutedEventArgs e) => SwitchKind(ProbeKind.Udp);

    /// <summary>换测试类型:参数区跟着换,上一项的结果立刻作废(它已经不是当前这项的结果了)。</summary>
    private void SwitchKind(ProbeKind kind)
    {
        if (_kind == kind)
            return;

        _kind = kind;

        KindPingButton.Tag = kind == ProbeKind.Ping ? "active" : null;
        KindTraceButton.Tag = kind == ProbeKind.Tracepath ? "active" : null;
        KindDnsButton.Tag = kind == ProbeKind.Dns ? "active" : null;
        KindTcpButton.Tag = kind == ProbeKind.Tcp ? "active" : null;
        KindUdpButton.Tag = kind == ProbeKind.Udp ? "active" : null;

        PingParams.Visibility = Visible(kind == ProbeKind.Ping);
        TraceParams.Visibility = Visible(kind == ProbeKind.Tracepath);
        DnsParams.Visibility = Visible(kind == ProbeKind.Dns);
        TcpParams.Visibility = Visible(kind == ProbeKind.Tcp);
        UdpParams.Visibility = Visible(kind == ProbeKind.Udp);

        CancelProbe();
        ClearResult();
    }

    private static Visibility Visible(bool visible) =>
        visible ? Visibility.Visible : Visibility.Collapsed;

    // ---- 运行 ----

    private void OnStart(object sender, RoutedEventArgs e) => StartOrCancel();

    private void OnInputKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        e.Handled = true;
        StartOrCancel();
    }

    /// <summary>同一个按钮两副身份:空闲时开始,跑起来就是取消 —— 少一个按钮,也少一次找。</summary>
    private void StartOrCancel()
    {
        if (_probeRunning)
        {
            _cancelRequested = true;
            CancelProbe();
            StartButton.Content = "取消中…";
            StartButton.IsEnabled = false;
            return;
        }

        _ = _kind switch
        {
            ProbeKind.Tracepath => RunTracepathAsync(),
            ProbeKind.Dns => RunDnsAsync(),
            ProbeKind.Tcp => RunTcpAsync(),
            ProbeKind.Udp => RunUdpAsync(),
            _ => RunPingAsync(),
        };
    }

    private async Task RunPingAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadNumber(CountBox, "次数", PingProbe.UnlimitedCount, PingProbe.MaxCount, out var count,
                "0 表示一直 ping,点「取消」才停。"))
            return;
        if (!TryReadNumber(PingSizeBox, "包大小", 0, PingProbe.MaxPayloadBytes, out var payloadBytes))
            return;
        if (!TryReadNumber(PingTimeoutBox, "每包超时", NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        // 0 = 不限次数。它只能靠「取消」收尾,所以要让结果卡一边跑一边写。
        var unlimited = count == PingProbe.UnlimitedCount;
        // 次数上限已经到 9999,跑满要好几个小时 —— 不管有限无限都一包一行地写。
        _livePingActive = true;

        await RunProbeAsync($"Ping {host}", async ct =>
        {
            var progress = new Progress<PingSample>(
                sample => AppendPingSample(host, payloadBytes, sample, unlimited));

            var result = await PingProbe
                .RunAsync(host, count, timeoutMs, payloadBytes, ct, progress).ConfigureAwait(true);

            if (unlimited && result.Samples.Count == 0)
            {
                return new ProbeReport($"Ping {result.Host}", "0 发送", "",
                    "一个包还没发出去就取消了。", ProbeTone.Warn);
            }

            var next = new List<ProbeStep>();
            if (result.Received == 0)
            {
                next.Add(new("Tracepath 看卡在哪一跳", ProbeKind.Tracepath, result.Host));
                next.Add(new("TCP 22 确认端口", ProbeKind.Tcp, result.Host, 22));
            }
            else if (result.Lost > 0)
            {
                next.Add(new("Tracepath 看卡在哪一跳", ProbeKind.Tracepath, result.Host));
            }
            else
            {
                next.Add(new("Tracepath 看路径与 MTU", ProbeKind.Tracepath, result.Host));
            }

            return new ProbeReport(
                $"Ping {result.Host}", result.Meta(), result.RawText(), result.Analysis(), result.Tone(),
                null, next);
        }, keepOnCancel: unlimited).ConfigureAwait(true);
    }

    /// <summary>
    /// 边 ping 边写回显:不等整轮跑完,回来一包写一行,右上角跟着报已发送/已接收。
    /// 开头的「正在 Ping …」只在第一包时补一次;面板由隐藏转显示时这行就是开头。
    /// </summary>
    private void AppendPingSample(string host, int payloadBytes, PingSample sample, bool unlimited)
    {
        // 输入改过、页面重画过之后迟到的回报直接丢掉,别往清空过的面板里补。
        if (!_livePingActive)
            return;

        if (RawPanel.Visibility != Visibility.Visible)
        {
            RawText.Text = PingProbe.Heading(host, sample.Address, payloadBytes) + Environment.NewLine;
            RawPanel.Visibility = Visibility.Visible;
        }

        RawText.AppendText(PingProbe.Describe(sample) + Environment.NewLine);
        RawText.ScrollToEnd();

        _livePingSent++;
        if (sample.IsSuccess)
            _livePingReceived++;

        ResultMeta.Text = unlimited
            ? $"一直 Ping · 已发送 {_livePingSent} · 已接收 {_livePingReceived}"
            : $"{_livePingSent} 发送 / {_livePingReceived} 接收";
    }

    private async Task RunTracepathAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadNumber(MaxHopsBox, "最大跳数",
                TracepathProbe.MinMaxHops, TracepathProbe.MaxMaxHops, out var maxHops))
            return;
        if (!TryReadNumber(HopTimeoutBox, "每跳超时",
                TracepathProbe.MinHopTimeoutMs, TracepathProbe.MaxHopTimeoutMs, out var hopTimeoutMs))
            return;

        var probeMtu = MtuCheck.IsChecked == true;

        await RunProbeAsync($"Tracepath {host}", async ct =>
        {
            // 边探边填:一路沉默到第 20 跳才有输出,人会以为卡死了。
            var progress = new Progress<TraceHop>(hop => AppendHop(hop, ct));
            var result = await TracepathProbe
                .RunAsync(host, maxHops, hopTimeoutMs, probeMtu, ct, progress)
                .ConfigureAwait(true);

            return new ProbeReport(
                $"Tracepath {result.Host} → {result.TargetText}",
                result.Meta(), result.RawText(), result.Analysis(), result.Tone(),
                result.Hops, TracepathNext(result), HideRaw: true);
        }).ConfigureAwait(true);
    }

    private static List<ProbeStep> TracepathNext(TracepathResult result)
    {
        var next = new List<ProbeStep>();
        switch (result.Status)
        {
            case TracepathStatus.Reached:
                next.Add(new("TCP 22 确认端口", ProbeKind.Tcp, result.Host, 22));
                if (result.PathMtuBytes is int mtu && mtu < 1500)
                    next.Add(new("Ping 看丢包", ProbeKind.Ping, result.Host));
                break;

            case TracepathStatus.Incomplete:
                next.Add(new("TCP 22 确认端口", ProbeKind.Tcp, result.Host, 22));
                next.Add(new("Ping 看丢包", ProbeKind.Ping, result.Host));
                break;

            default:
                next.Add(new("Ping 看丢包", ProbeKind.Ping, result.Host));
                break;
        }

        return next;
    }

    private async Task RunDnsAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadNumber(DnsTimeoutBox, "超时", NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        var family = FamilyBox.SelectedIndex switch
        {
            1 => AddressFamily.InterNetwork,
            2 => AddressFamily.InterNetworkV6,
            _ => (AddressFamily?)null,
        };

        await RunProbeAsync($"DNS {host}", async ct =>
        {
            var result = await NetworkProbe
                .ResolveAsync(host, timeoutMs, ct, family).ConfigureAwait(true);

            var next = new List<ProbeStep>();
            if (result.Status == DnsProbeStatus.Succeeded && result.Addresses.Count > 0)
                next.Add(new($"Ping {result.Addresses[0]}", ProbeKind.Ping, result.Addresses[0].ToString()));
            else
                next.Add(new("Tracepath 看路", ProbeKind.Tracepath, result.Host));

            return new ProbeReport(
                $"DNS {result.Host}", result.Meta(), result.RawText(), result.Analysis(), result.Tone(),
                null, next);
        }).ConfigureAwait(true);
    }

    private async Task RunTcpAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadNumber(TcpPortBox, "端口", 1, 65535, out var port))
            return;
        if (!TryReadNumber(TcpTimeoutBox, "超时", NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        var via = SelectedProxy;

        await RunProbeAsync($"TCP {host}:{port}", async ct =>
        {
            var result = via is null
                ? await NetworkProbe.RunAsync(host, port, timeoutMs, ct).ConfigureAwait(true)
                : await ProxyProbe.RunTcpAsync(host, port, timeoutMs, via, ct).ConfigureAwait(true);

            var next = new List<ProbeStep>();
            if (result.Status == NetworkProbeStatus.Succeeded)
            {
                next.Add(new("Tracepath 看完整路径", ProbeKind.Tracepath, result.Host));
            }
            else
            {
                // 经代理失败时先摘掉代理对照一次:分清是目标不通,还是代理出口不通。
                if (via is not null)
                    next.Add(new("同一端口改直连对照", ProbeKind.Tcp, result.Host, port));
                next.Add(new("Ping 看路通不通", ProbeKind.Ping, result.Host));
            }

            return new ProbeReport(
                $"TCP {result.Host}:{result.Port}", result.Meta(), result.RawText(), result.Analysis(),
                result.Tone(), null, next);
        }).ConfigureAwait(true);
    }

    private async Task RunUdpAsync()
    {
        var host = HostBox.Text.Trim();
        if (!TryReadNumber(UdpPortBox, "端口", 1, 65535, out var port))
            return;
        if (!TryReadNumber(UdpTimeoutBox, "等待回复", NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        var payload = Encoding.UTF8.GetBytes(UdpPayloadBox.Text);
        if (payload.Length > MaxUdpPayloadBytes)
        {
            ShowError($"载荷最多 {MaxUdpPayloadBytes} 字节(现在 {payload.Length} 字节)。");
            return;
        }

        var via = SelectedProxy;

        await RunProbeAsync($"UDP {host}:{port}", async ct =>
        {
            var result = via is null
                ? await UdpProbe.RunAsync(host, port, timeoutMs, payload, ct).ConfigureAwait(true)
                : await ProxyProbe.RunUdpAsync(host, port, timeoutMs, payload, via, ct).ConfigureAwait(true);

            var next = new List<ProbeStep>();
            if (result.Status == UdpProbeStatus.Replied)
            {
                next.Add(new("Tracepath 看路径", ProbeKind.Tracepath, result.Host));
            }
            else
            {
                next.Add(new("TCP 同端口确认服务", ProbeKind.Tcp, result.Host, port));
                next.Add(new("Ping 看主机是否在线", ProbeKind.Ping, result.Host));
            }

            return new ProbeReport(
                $"UDP {result.Host}:{result.Port}", result.Meta(), result.RawText(), result.Analysis(),
                result.Tone(), null, next);
        }).ConfigureAwait(true);
    }

    /// <param name="keepOnCancel">
    /// 点「取消」时仍然展示已经跑出来的报告。一直 ping 只能靠取消收尾 ——
    /// 把攒下的回包丢掉只留一句「已作废」,等于白跑一场。
    /// </param>
    private async Task RunProbeAsync(string runningTitle, Func<CancellationToken, Task<ProbeReport>> probe,
        bool keepOnCancel = false)
    {
        if (_probeRunning)
            return;

        var host = HostBox.Text.Trim();
        if (host.Length == 0)
        {
            ShowError("主机地址不能为空。");
            return;
        }

        try
        {
            NetworkProbe.NormalizeHost(host);
        }
        catch (ArgumentException ex)
        {
            ShowError(ex.Message);
            return;
        }

        CancelProbe();
        var cts = new CancellationTokenSource();
        _probeCts = cts;
        _probeRunning = true;
        _cancelRequested = false;
        UpdateButtons();
        ShowPending(runningTitle);

        try
        {
            var report = await probe(cts.Token).ConfigureAwait(true);
            if (!ReferenceEquals(_probeCts, cts))
                return;

            // 改输入、换类型、离开页面时结果已经清掉了,别再把旧报告补回来。
            if (cts.IsCancellationRequested && !(keepOnCancel && _cancelRequested))
                return;

            ShowReport(report);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // 用户按了「取消」要留一句话交代;改输入、换类型、离开页面时结果已由调用方清掉。
            if (_cancelRequested && ReferenceEquals(_probeCts, cts))
                ShowInfo("已取消", "这次探测没跑完,结果作废。");
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_probeCts, cts))
                ShowError($"检测失败:{ex.Message}");
        }
        finally
        {
            if (ReferenceEquals(_probeCts, cts))
            {
                _probeCts = null;
                _probeRunning = false;
                _livePingActive = false;
                UpdateButtons();
            }
            cts.Dispose();
        }
    }

    /// <summary>参数框里的数字:越界就把话说清楚,而不是悄悄夹取。</summary>
    private bool TryReadNumber(TextBox box, string what, int min, int max, out int value, string hint = "")
    {
        if (int.TryParse(box.Text.Trim(), out value) && value >= min && value <= max)
            return true;

        ShowError($"{what}要填 {min}-{max} 之间的数字。{hint}");
        return false;
    }

    /// <summary>复制的是整份报告(标题 + 参数 + 原始输出 + 分析),不是半截证据。</summary>
    private async void OnCopy(object sender, RoutedEventArgs e)
    {
        if (_lastReport.Length == 0)
            return;

        try
        {
            Clipboard.SetText(_lastReport);
        }
        catch (Exception)
        {
            // 剪贴板被别的进程锁着时 SetText 会抛 —— 这只是个便利入口,失败就算失败。
            return;
        }

        CopyButton.Content = "已复制";
        await Task.Delay(1200).ConfigureAwait(true);
        CopyButton.Content = "复制报告";
    }

    private void CancelProbe() => _probeCts?.Cancel();

    private void UpdateButtons()
    {
        StartButton.Content = _probeRunning ? "取消" : "开始测试";
        // 已经点了取消就别再让人重复点,等这次探测真正退出来。
        StartButton.IsEnabled = !_probeRunning || !_cancelRequested;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        CancelProbe();
        ClearResult();
    }

    // ---- 结果卡 ----

    private void ShowPending(string title)
    {
        ResultTitle.Text = title;
        ResultMeta.Text = "检测中…";
        SetStatusTone(null);
        ShowHops(null);
        ShowRaw("");
        _livePingSent = 0;
        _livePingReceived = 0;
        ResultText.Text = "";
        ShowNextSteps(null);
        _lastReport = "";
        CopyButton.Content = "复制报告";
        CopyButton.IsEnabled = false;
        ResultPanel.Visibility = Visibility.Visible;
    }

    private void ShowReport(ProbeReport report)
    {
        ResultTitle.Text = report.Title;
        ResultMeta.Text = report.Meta;
        SetStatusTone(report.Tone);
        ShowHops(report.Hops);
        ShowRaw(report.HideRaw ? "" : report.Raw);
        ResultText.Text = report.Analysis;
        ShowNextSteps(report.Next);

        _lastReport = BuildReportText(report);
        CopyButton.Content = "复制报告";
        CopyButton.IsEnabled = _lastReport.Length > 0;
        ResultPanel.Visibility = Visibility.Visible;
    }

    /// <summary>取消、参数不合法一类的提示:不带原始输出,也不给下一步。</summary>
    private void ShowInfo(string title, string message)
    {
        ResultTitle.Text = title;
        ResultMeta.Text = "";
        SetStatusTone(null);
        ShowHops(null);
        ShowRaw("");
        ResultText.Text = message;
        ShowNextSteps(null);
        _lastReport = "";
        CopyButton.Content = "复制报告";
        CopyButton.IsEnabled = false;
        ResultPanel.Visibility = Visibility.Visible;
    }

    private void ShowError(string message)
    {
        ResultTitle.Text = "无法完成检测";
        ResultMeta.Text = "";
        SetStatusTone(ProbeTone.Danger);
        ShowHops(null);
        ShowRaw("");
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
        ResultText.Text = message;
        ShowNextSteps(null);
        _lastReport = message;
        CopyButton.Content = "复制报告";
        CopyButton.IsEnabled = message.Length > 0;
        ResultPanel.Visibility = Visibility.Visible;
    }

    /// <summary>原始输出为空时整块收起,别留一个空黑框。</summary>
    private void ShowRaw(string raw)
    {
        var hasRaw = !string.IsNullOrWhiteSpace(raw);
        RawText.Text = hasRaw ? raw : "";
        RawPanel.Visibility = Visible(hasRaw);
        ResultText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
    }

    private void ShowNextSteps(IReadOnlyList<ProbeStep>? steps)
    {
        NextSteps.Children.Clear();
        if (steps is null || steps.Count == 0)
        {
            NextSteps.Visibility = Visibility.Collapsed;
            return;
        }

        var style = (Style)FindResource("OutlineButton");
        foreach (var step in steps)
        {
            var button = new Button
            {
                Content = step.Label,
                Style = style,
                FontSize = 11.5,
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 8, 6),
                Cursor = Cursors.Hand,
                ToolTip = $"换成 {KindLabel(step.Kind)} 并直接开始",
            };
            var captured = step;
            button.Click += (_, _) => ApplyStep(captured);
            NextSteps.Children.Add(button);
        }

        NextSteps.Visibility = Visibility.Visible;
    }

    private static string KindLabel(ProbeKind kind) => kind switch
    {
        ProbeKind.Tracepath => "Tracepath",
        ProbeKind.Dns => "DNS",
        ProbeKind.Tcp => "TCP",
        ProbeKind.Udp => "UDP",
        _ => "Ping",
    };

    /// <summary>点建议:换好类型与参数,立刻跑一次 —— 不让人对着提示自己再摆一遍控件。</summary>
    private void ApplyStep(ProbeStep step)
    {
        if (_probeRunning)
            return;

        if (HostBox.Text != step.Host)
            HostBox.Text = step.Host;

        switch (step.Kind)
        {
            case ProbeKind.Tcp when step.Port is int tcpPort:
                TcpPortBox.Text = tcpPort.ToString();
                break;
            case ProbeKind.Udp when step.Port is int udpPort:
                UdpPortBox.Text = udpPort.ToString();
                break;
        }

        SwitchKind(step.Kind);
        StartOrCancel();
    }

    /// <summary>Tracepath 的跳表:一行一跳,跑的时候逐跳往里加。</summary>
    private void ShowHops(IReadOnlyList<TraceHop>? hops)
    {
        HopRows.Children.Clear();

        if (hops is null || hops.Count == 0)
        {
            HopPanel.Visibility = Visibility.Collapsed;
            return;
        }

        foreach (var hop in hops)
            HopRows.Children.Add(BuildHopRow(hop));

        HopPanel.Visibility = Visibility.Visible;
    }

    /// <summary>流式回报的一跳:旧探测已经作废时直接丢掉,别往清空过的表里补。</summary>
    private void AppendHop(TraceHop hop, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _probeCts is null || _probeCts.Token != ct)
            return;

        HopRows.Children.Add(BuildHopRow(hop));
        HopPanel.Visibility = Visibility.Visible;
        ResultMeta.Text = $"第 {hop.Ttl} 跳…";
    }

    private UIElement BuildHopRow(TraceHop hop)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var ttl = Cell(hop.Ttl.ToString(), mono: true, faint: true);
        var address = Cell(hop.AddressText, mono: true,
            faint: hop.Kind is TraceHopKind.Silent or TraceHopKind.Unreachable);
        var time = Cell(hop.Kind == TraceHopKind.Silent ? "*" : $"{hop.ElapsedMilliseconds} ms",
            mono: true, faint: true);
        var note = Cell(hop.NoteText, mono: false, faint: true);

        switch (hop.Kind)
        {
            case TraceHopKind.Destination:
                note.SetResourceReference(TextBlock.ForegroundProperty, "OkBrush");
                break;
            case TraceHopKind.Unreachable:
                note.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                address.SetResourceReference(TextBlock.ForegroundProperty, "DangerBrush");
                break;
        }

        Grid.SetColumn(address, 1);
        Grid.SetColumn(time, 2);
        Grid.SetColumn(note, 3);
        grid.Children.Add(ttl);
        grid.Children.Add(address);
        grid.Children.Add(time);
        grid.Children.Add(note);
        return grid;
    }

    private TextBlock Cell(string text, bool mono, bool faint)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };

        if (mono)
            block.FontFamily = MonoFamily;

        block.SetResourceReference(TextBlock.ForegroundProperty, faint ? "TextFaintBrush" : "TextBrush");
        return block;
    }

    private FontFamily MonoFamily =>
        _monoFamily ??= TryFindResource("MonoFont") as FontFamily ?? new FontFamily("Consolas");

    private static string BuildReportText(ProbeReport report)
    {
        var text = new StringBuilder();
        text.AppendLine(report.Title);
        if (!string.IsNullOrWhiteSpace(report.Meta))
            text.AppendLine(report.Meta);
        text.AppendLine();

        if (!string.IsNullOrWhiteSpace(report.Raw))
        {
            text.AppendLine(report.Raw);
            text.AppendLine();
        }

        if (!string.IsNullOrWhiteSpace(report.Analysis))
            text.AppendLine(report.Analysis);

        return text.ToString().TrimEnd();
    }

    private void SetStatusTone(ProbeTone? tone) =>
        StatusDot.SetResourceReference(Shape.FillProperty, tone switch
        {
            ProbeTone.Ok => "OkBrush",
            ProbeTone.Warn => "WarnBrush",
            ProbeTone.Danger => "DangerBrush",
            _ => "TextFaintBrush",
        });

    private void ClearResult()
    {
        // XAML 初始化文本框时也会触发 TextChanged,那时结果控件还没建好。
        if (ResultPanel is null || ResultText is null)
            return;

        _lastReport = "";
        ResultText.Text = "";
        ResultTitle.Text = "";
        ResultMeta.Text = "";
        _livePingActive = false;
        CopyButton.Content = "复制报告";
        CopyButton.IsEnabled = false;
        ShowHops(null);
        ShowNextSteps(null);
        ShowRaw("");
        ResultPanel.Visibility = Visibility.Collapsed;
    }
}

/// <summary>连路下拉的一项:直连(Proxy 为 null)或一条代理设置。</summary>
internal sealed class ProbeViaOption
{
    public ProbeViaOption(string label, ProxyRecord? proxy)
    {
        Label = label;
        Proxy = proxy;
    }

    public string Label { get; }

    public ProxyRecord? Proxy { get; }
}
