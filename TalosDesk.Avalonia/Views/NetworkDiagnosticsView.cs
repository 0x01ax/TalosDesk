using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 工具页里的网络诊断入口:Ping / Tracepath / DNS / TCP / UDP,可选「连路」。
/// 对齐 WPF 壳 Views/NetworkDiagnosticsView.xaml(.cs)。
/// </summary>
public sealed class NetworkDiagnosticsView : UserControl
{
    // UDP 载荷上限:探测包不是数据通道,几百字节足够触发应答,再大就变成压测了。
    private const int MaxUdpPayloadBytes = 512;

    private readonly TextBox _hostBox;
    private readonly TextBox _countBox;
    private readonly TextBox _pingSizeBox;
    private readonly TextBox _pingTimeoutBox;
    private readonly TextBox _maxHopsBox;
    private readonly TextBox _hopTimeoutBox;
    private readonly CheckBox _mtuCheck;
    private readonly ComboBox _familyBox;
    private readonly TextBox _dnsTimeoutBox;
    private readonly TextBox _tcpPortBox;
    private readonly TextBox _tcpTimeoutBox;
    private readonly TextBox _udpPortBox;
    private readonly TextBox _udpPayloadBox;
    private readonly TextBox _udpTimeoutBox;
    private readonly ComboBox _viaBox;
    private readonly TextBox _viaHint;

    private readonly Button _kindPingButton;
    private readonly Button _kindTraceButton;
    private readonly Button _kindDnsButton;
    private readonly Button _kindTcpButton;
    private readonly Button _kindUdpButton;
    private readonly Button _startButton;

    private readonly StackPanel _pingParams;
    private readonly StackPanel _traceParams;
    private readonly StackPanel _dnsParams;
    private readonly StackPanel _tcpParams;
    private readonly StackPanel _udpParams;

    private readonly Border _resultPanel;
    private readonly Ellipse _statusDot;
    private readonly TextBox _resultTitle;
    private readonly TextBox _resultMeta;
    private readonly Button _copyButton;
    private readonly StackPanel _hopPanel;
    private readonly StackPanel _hopRows;
    private readonly Border _rawPanel;
    private readonly TextBox _rawText;
    private readonly TextBox _resultText;
    private readonly WrapPanel _nextSteps;

    private readonly List<ProbeViaOption> _viaOptions = new();

    private CancellationTokenSource? _probeCts;
    private bool _probeRunning;
    private bool _cancelRequested;
    private ProbeKind _kind = ProbeKind.Ping;
    private string _lastReport = "";

    // 一直 ping 的逐包回显:已写入原始输出的包数与收到的包数。
    private int _livePingSent;
    private int _livePingReceived;
    private bool _livePingActive;

    public NetworkDiagnosticsView()
    {
        _hostBox = InputField(Loc.T("诊断主机地址"), 224);
        _countBox = NumberField(Loc.T("Ping 次数"), "4", 64);
        _pingSizeBox = NumberField(Loc.T("Ping 包大小"), "32", 92);
        _pingTimeoutBox = NumberField(Loc.T("Ping 超时"), "1000", 92);
        _maxHopsBox = NumberField(Loc.T("Tracepath 最大跳数"), "20", 76);
        _hopTimeoutBox = NumberField(Loc.T("Tracepath 每跳超时"), "1000", 92);
        _mtuCheck = new CheckBox
        {
            Classes = { "checkItem" },
            Content = Loc.T("同时探测路径 MTU"),
            IsChecked = true,
            Height = 30,
            VerticalAlignment = VerticalAlignment.Bottom,
        };
        AutomationProperties.SetName(_mtuCheck, Loc.T("Tracepath 探测路径 MTU"));

        _familyBox = new ComboBox
        {
            Classes = { "fieldCombo" },
            Width = 112,
            Height = 30,
            ItemsSource = new[] { Loc.T("全部"), Loc.T("仅 IPv4"), Loc.T("仅 IPv6") },
            SelectedIndex = 0,
        };
        AutomationProperties.SetName(_familyBox, Loc.T("DNS 地址族"));

        _dnsTimeoutBox = NumberField(Loc.T("DNS 超时"), "3000", 92);
        _tcpPortBox = NumberField(Loc.T("TCP 端口"), "22", 76);
        _tcpTimeoutBox = NumberField(Loc.T("TCP 超时"), "3000", 92);
        _udpPortBox = NumberField(Loc.T("UDP 端口"), "53", 76);
        _udpPayloadBox = InputField(Loc.T("UDP 载荷"), 160);
        _udpTimeoutBox = NumberField(Loc.T("UDP 等待"), "1500", 92);

        _viaBox = new ComboBox
        {
            Classes = { "fieldCombo" },
            Width = 212,
            Height = 30,
        };
        AutomationProperties.SetName(_viaBox, Loc.T("探测连路"));

        _viaHint = ViewText.Plain("", 11, "TextFaintBrush");
        _viaHint.Margin = new Thickness(0, 0, 0, 2);
        _viaHint.IsVisible = false;

        // ---- 固定条:测试类型 + 主操作 ----
        _kindPingButton = KindButton("Ping", ProbeKind.Ping);
        _kindTraceButton = KindButton("Tracepath", ProbeKind.Tracepath);
        _kindDnsButton = KindButton("DNS", ProbeKind.Dns);
        _kindTcpButton = KindButton("TCP", ProbeKind.Tcp);
        _kindUdpButton = KindButton("UDP", ProbeKind.Udp);

        var kindRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        kindRow.Children.Add(_kindPingButton);
        kindRow.Children.Add(_kindTraceButton);
        kindRow.Children.Add(_kindDnsButton);
        kindRow.Children.Add(_kindTcpButton);
        kindRow.Children.Add(_kindUdpButton);

        _startButton = new Button
        {
            Classes = { "accent" },
            Content = Loc.T("开始测试"),
            MinWidth = 96,
            Height = 28,
            Padding = new Thickness(14, 0),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        AutomationProperties.SetName(_startButton, Loc.T("开始测试"));
        _startButton.Click += (_, _) => StartOrCancel();

        var fixedBar = new Grid
        {
            MaxWidth = 980,
            Margin = new Thickness(18, 16, 18, 0),
        };
        fixedBar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        fixedBar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        fixedBar.Children.Add(kindRow);
        Grid.SetColumn(_startButton, 1);
        fixedBar.Children.Add(_startButton);

        // ---- 第二行:主机 + 各项自己的参数 + 连路 ----
        var inputWrap = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };

        var hostStack = new StackPanel { Width = 224, Margin = new Thickness(0, 0, 12, 8) };
        hostStack.Children.Add(Caption(Loc.T("主机 / IP / 域名")));
        hostStack.Children.Add(_hostBox);
        inputWrap.Children.Add(hostStack);

        _pingParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
        };
        _pingParams.Children.Add(CaptionField(Loc.T("次数"), _countBox));
        _pingParams.Children.Add(CaptionField(Loc.T("包大小(字节)"), _pingSizeBox, 10));
        _pingParams.Children.Add(CaptionField(Loc.T("每包超时(ms)"), _pingTimeoutBox, 10));
        inputWrap.Children.Add(_pingParams);

        _traceParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
            IsVisible = false,
        };
        _traceParams.Children.Add(CaptionField(Loc.T("最大跳数"), _maxHopsBox));
        _traceParams.Children.Add(CaptionField(Loc.T("每跳超时(ms)"), _hopTimeoutBox, 10));
        _traceParams.Children.Add(ControlField("", _mtuCheck, 10, VerticalAlignment.Bottom));
        inputWrap.Children.Add(_traceParams);

        _dnsParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
            IsVisible = false,
        };
        _dnsParams.Children.Add(CaptionField(Loc.T("地址族"), _familyBox));
        _dnsParams.Children.Add(CaptionField(Loc.T("超时(ms)"), _dnsTimeoutBox, 10));
        inputWrap.Children.Add(_dnsParams);

        _tcpParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
            IsVisible = false,
        };
        _tcpParams.Children.Add(CaptionField(Loc.T("端口"), _tcpPortBox));
        _tcpParams.Children.Add(CaptionField(Loc.T("超时(ms)"), _tcpTimeoutBox, 10));
        inputWrap.Children.Add(_tcpParams);

        _udpParams = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(0, 0, 12, 8),
            IsVisible = false,
        };
        _udpParams.Children.Add(CaptionField(Loc.T("端口"), _udpPortBox));
        _udpParams.Children.Add(CaptionField(Loc.T("载荷"), _udpPayloadBox, 10));
        _udpParams.Children.Add(CaptionField(Loc.T("等待回复(ms)"), _udpTimeoutBox, 10));
        inputWrap.Children.Add(_udpParams);

        inputWrap.Children.Add(CaptionField(Loc.T("连路"), _viaBox, 0, 0, 8));

        // ---- 结果卡 ----
        _statusDot = new Ellipse
        {
            Classes = { "statusDot" },
            Fill = ThemeLookup.Brush("TextFaintBrush"),
        };
        _resultTitle = ViewText.Plain("", 12.5, wrap: false);
        _resultTitle.FontWeight = FontWeight.SemiBold;
        _resultTitle.Margin = new Thickness(9, 0, 0, 0);
        _resultTitle.VerticalAlignment = VerticalAlignment.Center;

        var titleRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };
        titleRow.Children.Add(_statusDot);
        titleRow.Children.Add(_resultTitle);

        _resultMeta = ViewText.Plain("", 11, "TextFaintBrush", mono: true, wrap: false);
        _resultMeta.VerticalAlignment = VerticalAlignment.Center;

        _copyButton = new Button
        {
            Classes = { "outline" },
            Content = Loc.T("复制报告"),
            Margin = new Thickness(12, 0, 0, 0),
            Padding = new Thickness(10, 0),
            Height = 24,
            MinWidth = 0,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            IsEnabled = false,
        };
        AutomationProperties.SetName(_copyButton, Loc.T("复制诊断报告"));
        _copyButton.Click += (_, _) => OnCopy();

        var rightRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rightRow.Children.Add(_resultMeta);
        rightRow.Children.Add(_copyButton);

        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.Children.Add(titleRow);
        Grid.SetColumn(rightRow, 1);
        headGrid.Children.Add(rightRow);

        _hopRows = new StackPanel();
        _hopPanel = new StackPanel
        {
            Margin = new Thickness(0, 11, 0, 0),
            IsVisible = false,
        };
        var hopHeader = new Grid { Margin = new Thickness(0, 0, 0, 5) };
        hopHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        hopHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });
        hopHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(78) });
        hopHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hopHeader.Children.Add(HopHeader("", 0));
        hopHeader.Children.Add(HopHeader(Loc.T("地址"), 1));
        hopHeader.Children.Add(HopHeader(Loc.T("耗时"), 2));
        hopHeader.Children.Add(HopHeader(Loc.T("备注"), 3));

        var hopBody = new StackPanel();
        hopBody.Children.Add(hopHeader);
        hopBody.Children.Add(_hopRows);
        _hopPanel.Children.Add(new Border
        {
            Padding = new Thickness(12, 9),
            CornerRadius = new CornerRadius(6),
            Background = ThemeLookup.Brush("BgInsetBrush"),
            Child = hopBody,
        });

        _rawText = new TextBox
        {
            IsReadOnly = true,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinHeight = 0,
            FontFamily = ThemeLookup.Font("MonoFont"),
            FontSize = 10.5,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            TextWrapping = TextWrapping.NoWrap,
            MaxHeight = 240,
        };
        ScrollViewer.SetVerticalScrollBarVisibility(_rawText, ScrollBarVisibility.Auto);
        ScrollViewer.SetHorizontalScrollBarVisibility(_rawText, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(_rawText, Loc.T("诊断原始输出"));

        _rawPanel = new Border
        {
            Margin = new Thickness(0, 11, 0, 0),
            Padding = new Thickness(12, 10),
            CornerRadius = new CornerRadius(6),
            Background = ThemeLookup.Brush("BgInsetBrush"),
            IsVisible = false,
            Child = _rawText,
        };

        _resultText = ViewText.Plain("", 12);
        _resultText.Margin = new Thickness(0, 12, 0, 0);

        _nextSteps = new WrapPanel
        {
            Margin = new Thickness(0, 12, 0, 0),
            IsVisible = false,
        };

        var cardStack = new StackPanel();
        cardStack.Children.Add(headGrid);
        cardStack.Children.Add(_hopPanel);
        cardStack.Children.Add(_rawPanel);
        cardStack.Children.Add(_resultText);
        cardStack.Children.Add(_nextSteps);

        _resultPanel = new Border
        {
            Margin = new Thickness(0, 16, 0, 0),
            Padding = new Thickness(16, 13),
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Background = ThemeLookup.Brush("BgElevBrush"),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            IsVisible = false,
            Child = cardStack,
        };

        var body = new StackPanel
        {
            MaxWidth = 980,
            Margin = new Thickness(18, 10, 18, 24),
        };
        body.Children.Add(inputWrap);
        body.Children.Add(_viaHint);
        body.Children.Add(_resultPanel);

        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body,
        };
        Grid.SetRow(scroll, 1);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(fixedBar);
        root.Children.Add(scroll);
        Content = root;

        LoadViaOptions();

        _viaBox.SelectionChanged += (_, _) => OnViaChanged();
        foreach (var box in new[]
                 {
                     _hostBox, _countBox, _pingSizeBox, _pingTimeoutBox, _maxHopsBox, _hopTimeoutBox,
                     _dnsTimeoutBox, _tcpPortBox, _tcpTimeoutBox, _udpPortBox, _udpTimeoutBox,
                 })
        {
            box.TextChanged += (_, _) => OnInputChanged();
            box.KeyDown += OnInputKeyDown;
        }

        SwitchKindVisuals();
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
    private sealed record ProbeReport(
        string Title,
        string Meta,
        string Raw,
        string Analysis,
        ProbeTone Tone,
        IReadOnlyList<TraceHop>? Hops = null,
        IReadOnlyList<ProbeStep>? Next = null,
        bool HideRaw = false);

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelProbe();
        base.OnDetachedFromVisualTree(e);
    }

    // ---- 控件工厂 ----

    private static TextBlock Caption(string text) => new()
    {
        Text = text,
        FontSize = 11,
        Margin = new Thickness(0, 0, 0, 6),
        Foreground = ThemeLookup.Brush("TextFaintBrush"),
    };

    private static TextBox InputField(string name, double width)
    {
        var box = new TextBox
        {
            Classes = { "field" },
            Width = width,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            CornerRadius = new CornerRadius(8),
        };
        AutomationProperties.SetName(box, name);
        return box;
    }

    private static TextBox NumberField(string name, string value, double width)
    {
        var box = InputField(name, width);
        box.Text = value;
        return box;
    }

    private static StackPanel CaptionField(string caption, Control field, double marginLeft = 0,
        double marginRight = 0, double marginBottom = 0)
    {
        var stack = new StackPanel { Margin = new Thickness(marginLeft, 0, marginRight, marginBottom) };
        stack.Children.Add(Caption(caption));
        stack.Children.Add(field);
        return stack;
    }

    private static StackPanel ControlField(string caption, Control field, double marginLeft,
        VerticalAlignment align)
    {
        var stack = new StackPanel
        {
            Margin = new Thickness(marginLeft, 0, 0, 0),
            VerticalAlignment = align,
        };
        if (caption.Length > 0)
            stack.Children.Add(Caption(caption));
        stack.Children.Add(field);
        return stack;
    }

    private static TextBlock HopHeader(string text, int column)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        };
        Grid.SetColumn(block, column);
        return block;
    }

    private Button KindButton(string text, ProbeKind kind)
    {
        var button = new Button
        {
            Classes = { "groupTab" },
            Content = text,
            Margin = new Thickness(2, 0, 0, 0),
        };
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => SwitchKind(kind);
        return button;
    }

    // ---- 连路 ----

    private ProxyRecord? SelectedProxy
    {
        get
        {
            var index = _viaBox.SelectedIndex;
            return index >= 0 && index < _viaOptions.Count ? _viaOptions[index].Proxy : null;
        }
    }

    /// <summary>代理设置是全局清单,页面每次进来都重建一份,免得看到已经删掉的路。</summary>
    private void LoadViaOptions()
    {
        _viaOptions.Clear();
        _viaOptions.Add(new ProbeViaOption(Loc.T("直连"), null));
        foreach (var proxy in ProxyStore.Instance.Proxies
                     .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase))
        {
            _viaOptions.Add(new ProbeViaOption(proxy.MenuLabel, proxy));
        }

        _viaBox.ItemsSource = _viaOptions.Select(option => option.Label).ToList();
        _viaBox.SelectedIndex = 0;
    }

    private void OnViaChanged()
    {
        var via = SelectedProxy;

        // 代理只转 TCP(UDP 只有 SOCKS5 能过):当前类型过不去就自动让到 TCP,
        // 不让「填完参数点了才开始报错」。
        if (via is not null && !KindSupportsVia(_kind, via))
        {
            SwitchKind(ProbeKind.Tcp);
        }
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

        _kindPingButton.IsEnabled = via is null;
        _kindTraceButton.IsEnabled = via is null;
        _kindDnsButton.IsEnabled = via is null;
        _kindUdpButton.IsEnabled = via is null || socks;

        if (via is null)
        {
            _viaHint.Text = "";
            _viaHint.IsVisible = false;
            return;
        }

        _viaHint.Text = socks
            ? Loc.T($"已选连路「{ProxyProbe.DescribeVia(via)}」:TCP 与 UDP 都经它转发;Ping / Tracepath 靠 ICMP、DNS 用本机解析,都不经过代理。")
            : Loc.T($"已选连路「{ProxyProbe.DescribeVia(via)}」:只有 TCP 能过(HTTP CONNECT 与跳板机只转 TCP);Ping / Tracepath 靠 ICMP、DNS 用本机解析,都不经过代理。");
        _viaHint.IsVisible = true;
    }

    // ---- 类型切换 ----

    /// <summary>换测试类型:参数区跟着换,上一项的结果立刻作废(它已经不是当前这项的结果了)。</summary>
    private void SwitchKind(ProbeKind kind)
    {
        if (_kind == kind)
            return;

        _kind = kind;
        SwitchKindVisuals();

        CancelProbe();
        ClearResult();
    }

    private void SwitchKindVisuals()
    {
        _kindPingButton.Tag = _kind == ProbeKind.Ping ? "active" : null;
        _kindTraceButton.Tag = _kind == ProbeKind.Tracepath ? "active" : null;
        _kindDnsButton.Tag = _kind == ProbeKind.Dns ? "active" : null;
        _kindTcpButton.Tag = _kind == ProbeKind.Tcp ? "active" : null;
        _kindUdpButton.Tag = _kind == ProbeKind.Udp ? "active" : null;

        _pingParams.IsVisible = _kind == ProbeKind.Ping;
        _traceParams.IsVisible = _kind == ProbeKind.Tracepath;
        _dnsParams.IsVisible = _kind == ProbeKind.Dns;
        _tcpParams.IsVisible = _kind == ProbeKind.Tcp;
        _udpParams.IsVisible = _kind == ProbeKind.Udp;
    }

    // ---- 运行 ----

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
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
            _startButton.Content = Loc.T("取消中…");
            _startButton.IsEnabled = false;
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
        var host = Text(_hostBox);
        if (!TryReadNumber(_countBox, Loc.T("次数"), PingProbe.UnlimitedCount, PingProbe.MaxCount, out var count,
                Loc.T("0 表示一直 ping,点「取消」才停。")))
            return;
        if (!TryReadNumber(_pingSizeBox, Loc.T("包大小"), 0, PingProbe.MaxPayloadBytes, out var payloadBytes))
            return;
        if (!TryReadNumber(_pingTimeoutBox, Loc.T("每包超时"), NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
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
                return new ProbeReport($"Ping {result.Host}", Loc.T("0 发送"), "",
                    Loc.T("一个包还没发出去就取消了。"), ProbeTone.Warn);
            }

            var next = new List<ProbeStep>();
            if (result.Received == 0)
            {
                next.Add(new(Loc.T("Tracepath 看卡在哪一跳"), ProbeKind.Tracepath, result.Host));
                next.Add(new(Loc.T("TCP 22 确认端口"), ProbeKind.Tcp, result.Host, 22));
            }
            else if (result.Lost > 0)
            {
                next.Add(new(Loc.T("Tracepath 看卡在哪一跳"), ProbeKind.Tracepath, result.Host));
            }
            else
            {
                next.Add(new(Loc.T("Tracepath 看路径与 MTU"), ProbeKind.Tracepath, result.Host));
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

        if (!_rawPanel.IsVisible)
        {
            _rawText.Text = PingProbe.Heading(host, sample.Address, payloadBytes) + Environment.NewLine;
            _rawPanel.IsVisible = true;
        }

        _rawText.Text = (_rawText.Text ?? "") + PingProbe.Describe(sample) + Environment.NewLine;
        _rawText.CaretIndex = (_rawText.Text ?? "").Length;

        _livePingSent++;
        if (sample.IsSuccess)
            _livePingReceived++;

        _resultMeta.Text = unlimited
            ? Loc.T($"一直 Ping · 已发送 {_livePingSent} · 已接收 {_livePingReceived}")
            : Loc.T($"{_livePingSent} 发送 / {_livePingReceived} 接收");
    }

    private async Task RunTracepathAsync()
    {
        var host = Text(_hostBox);
        if (!TryReadNumber(_maxHopsBox, Loc.T("最大跳数"),
                TracepathProbe.MinMaxHops, TracepathProbe.MaxMaxHops, out var maxHops))
            return;
        if (!TryReadNumber(_hopTimeoutBox, Loc.T("每跳超时"),
                TracepathProbe.MinHopTimeoutMs, TracepathProbe.MaxHopTimeoutMs, out var hopTimeoutMs))
            return;

        var probeMtu = _mtuCheck.IsChecked == true;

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
                next.Add(new(Loc.T("TCP 22 确认端口"), ProbeKind.Tcp, result.Host, 22));
                if (result.PathMtuBytes is int mtu && mtu < 1500)
                    next.Add(new(Loc.T("Ping 看丢包"), ProbeKind.Ping, result.Host));
                break;

            case TracepathStatus.Incomplete:
                next.Add(new(Loc.T("TCP 22 确认端口"), ProbeKind.Tcp, result.Host, 22));
                next.Add(new(Loc.T("Ping 看丢包"), ProbeKind.Ping, result.Host));
                break;

            default:
                next.Add(new(Loc.T("Ping 看丢包"), ProbeKind.Ping, result.Host));
                break;
        }

        return next;
    }

    private async Task RunDnsAsync()
    {
        var host = Text(_hostBox);
        if (!TryReadNumber(_dnsTimeoutBox, Loc.T("超时"), NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        var family = _familyBox.SelectedIndex switch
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
                next.Add(new(Loc.T("Tracepath 看路"), ProbeKind.Tracepath, result.Host));

            return new ProbeReport(
                $"DNS {result.Host}", result.Meta(), result.RawText(), result.Analysis(), result.Tone(),
                null, next);
        }).ConfigureAwait(true);
    }

    private async Task RunTcpAsync()
    {
        var host = Text(_hostBox);
        if (!TryReadNumber(_tcpPortBox, Loc.T("端口"), 1, 65535, out var port))
            return;
        if (!TryReadNumber(_tcpTimeoutBox, Loc.T("超时"), NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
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
                next.Add(new(Loc.T("Tracepath 看完整路径"), ProbeKind.Tracepath, result.Host));
            }
            else
            {
                // 经代理失败时先摘掉代理对照一次:分清是目标不通,还是代理出口不通。
                if (via is not null)
                    next.Add(new(Loc.T("同一端口改直连对照"), ProbeKind.Tcp, result.Host, port));
                next.Add(new(Loc.T("Ping 看路通不通"), ProbeKind.Ping, result.Host));
            }

            return new ProbeReport(
                $"TCP {result.Host}:{result.Port}", result.Meta(), result.RawText(), result.Analysis(),
                result.Tone(), null, next);
        }).ConfigureAwait(true);
    }

    private async Task RunUdpAsync()
    {
        var host = Text(_hostBox);
        if (!TryReadNumber(_udpPortBox, Loc.T("端口"), 1, 65535, out var port))
            return;
        if (!TryReadNumber(_udpTimeoutBox, Loc.T("等待回复"), NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs, out var timeoutMs))
            return;

        var payload = Encoding.UTF8.GetBytes(_udpPayloadBox.Text ?? "");
        if (payload.Length > MaxUdpPayloadBytes)
        {
            ShowError(Loc.T($"载荷最多 {MaxUdpPayloadBytes} 字节(现在 {payload.Length} 字节)。"));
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
                next.Add(new(Loc.T("Tracepath 看路径"), ProbeKind.Tracepath, result.Host));
            }
            else
            {
                next.Add(new(Loc.T("TCP 同端口确认服务"), ProbeKind.Tcp, result.Host, port));
                next.Add(new(Loc.T("Ping 看主机是否在线"), ProbeKind.Ping, result.Host));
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

        var host = Text(_hostBox);
        if (host.Length == 0)
        {
            ShowError(Loc.T("主机地址不能为空。"));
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
                ShowInfo(Loc.T("已取消"), Loc.T("这次探测没跑完,结果作废。"));
        }
        catch (Exception ex)
        {
            if (!cts.IsCancellationRequested && ReferenceEquals(_probeCts, cts))
                ShowError(Loc.T($"检测失败:{ex.Message}"));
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
        if (int.TryParse(Text(box), out value) && value >= min && value <= max)
            return true;

        ShowError(Loc.T($"{what}要填 {min}-{max} 之间的数字。{hint}"));
        return false;
    }

    private static string Text(TextBox box) => (box.Text ?? "").Trim();

    /// <summary>复制的是整份报告(标题 + 参数 + 原始输出 + 分析),不是半截证据。</summary>
    private async void OnCopy()
    {
        if (_lastReport.Length == 0)
            return;

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;

        try
        {
            await clipboard.SetTextAsync(_lastReport);
        }
        catch (Exception)
        {
            // 剪贴板被别的进程锁着时 SetText 会抛 —— 这只是个便利入口,失败就算失败。
            return;
        }

        _copyButton.Content = Loc.T("已复制");
        await Task.Delay(1200).ConfigureAwait(true);
        _copyButton.Content = Loc.T("复制报告");
    }

    private void CancelProbe() => _probeCts?.Cancel();

    private void UpdateButtons()
    {
        _startButton.Content = _probeRunning ? Loc.T("取消") : Loc.T("开始测试");
        // 已经点了取消就别再让人重复点,等这次探测真正退出来。
        _startButton.IsEnabled = !_probeRunning || !_cancelRequested;
    }

    private void OnInputChanged()
    {
        CancelProbe();
        ClearResult();
    }

    // ---- 结果卡 ----

    private void ShowPending(string title)
    {
        _resultTitle.Text = title;
        _resultMeta.Text = Loc.T("检测中…");
        SetStatusTone(null);
        ShowHops(null);
        ShowRaw("");
        _livePingSent = 0;
        _livePingReceived = 0;
        _resultText.Text = "";
        ShowNextSteps(null);
        _lastReport = "";
        _copyButton.Content = Loc.T("复制报告");
        _copyButton.IsEnabled = false;
        _resultPanel.IsVisible = true;
    }

    private void ShowReport(ProbeReport report)
    {
        _resultTitle.Text = report.Title;
        _resultMeta.Text = report.Meta;
        SetStatusTone(report.Tone);
        ShowHops(report.Hops);
        ShowRaw(report.HideRaw ? "" : report.Raw);
        _resultText.Text = report.Analysis;
        ShowNextSteps(report.Next);

        _lastReport = BuildReportText(report);
        _copyButton.Content = Loc.T("复制报告");
        _copyButton.IsEnabled = _lastReport.Length > 0;
        _resultPanel.IsVisible = true;
    }

    /// <summary>取消、参数不合法一类的提示:不带原始输出,也不给下一步。</summary>
    private void ShowInfo(string title, string message)
    {
        _resultTitle.Text = title;
        _resultMeta.Text = "";
        SetStatusTone(null);
        ShowHops(null);
        ShowRaw("");
        _resultText.Text = message;
        ShowNextSteps(null);
        _lastReport = "";
        _copyButton.Content = Loc.T("复制报告");
        _copyButton.IsEnabled = false;
        _resultPanel.IsVisible = true;
    }

    private void ShowError(string message)
    {
        _resultTitle.Text = Loc.T("无法完成检测");
        _resultMeta.Text = "";
        SetStatusTone(ProbeTone.Danger);
        ShowHops(null);
        ShowRaw("");
        _resultText.Foreground = ThemeLookup.Brush("DangerBrush");
        _resultText.Text = message;
        ShowNextSteps(null);
        _lastReport = message;
        _copyButton.Content = Loc.T("复制报告");
        _copyButton.IsEnabled = message.Length > 0;
        _resultPanel.IsVisible = true;
    }

    /// <summary>原始输出为空时整块收起,别留一个空黑框。</summary>
    private void ShowRaw(string raw)
    {
        var hasRaw = !string.IsNullOrWhiteSpace(raw);
        _rawText.Text = hasRaw ? raw : "";
        _rawPanel.IsVisible = hasRaw;
        _resultText.Foreground = ThemeLookup.Brush("TextBrush");
    }

    private void ShowNextSteps(IReadOnlyList<ProbeStep>? steps)
    {
        _nextSteps.Children.Clear();
        if (steps is null || steps.Count == 0)
        {
            _nextSteps.IsVisible = false;
            return;
        }

        foreach (var step in steps)
        {
            var button = new Button
            {
                Classes = { "outline" },
                Content = step.Label,
                FontSize = 10.5,
                Height = 28,
                Padding = new Thickness(10, 0),
                Margin = new Thickness(0, 0, 8, 6),
                Cursor = new Cursor(StandardCursorType.Hand),
            };
            ToolTip.SetTip(button, Loc.T($"换成 {KindLabel(step.Kind)} 并直接开始"));
            var captured = step;
            button.Click += (_, _) => ApplyStep(captured);
            _nextSteps.Children.Add(button);
        }

        _nextSteps.IsVisible = true;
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

        if (_hostBox.Text != step.Host)
            _hostBox.Text = step.Host;

        switch (step.Kind)
        {
            case ProbeKind.Tcp when step.Port is int tcpPort:
                _tcpPortBox.Text = tcpPort.ToString();
                break;
            case ProbeKind.Udp when step.Port is int udpPort:
                _udpPortBox.Text = udpPort.ToString();
                break;
        }

        SwitchKind(step.Kind);
        StartOrCancel();
    }

    /// <summary>Tracepath 的跳表:一行一跳,跑的时候逐跳往里加。</summary>
    private void ShowHops(IReadOnlyList<TraceHop>? hops)
    {
        _hopRows.Children.Clear();

        if (hops is null || hops.Count == 0)
        {
            _hopPanel.IsVisible = false;
            return;
        }

        foreach (var hop in hops)
            _hopRows.Children.Add(BuildHopRow(hop));

        _hopPanel.IsVisible = true;
    }

    /// <summary>流式回报的一跳:旧探测已经作废时直接丢掉,别往清空过的表里补。</summary>
    private void AppendHop(TraceHop hop, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _probeCts is null || _probeCts.Token != ct)
            return;

        _hopRows.Children.Add(BuildHopRow(hop));
        _hopPanel.IsVisible = true;
        _resultMeta.Text = Loc.T($"第 {hop.Ttl} 跳…");
    }

    private Control BuildHopRow(TraceHop hop)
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
                note.Foreground = ThemeLookup.Brush("OkBrush");
                break;
            case TraceHopKind.Unreachable:
                note.Foreground = ThemeLookup.Brush("DangerBrush");
                address.Foreground = ThemeLookup.Brush("DangerBrush");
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

    private static TextBox Cell(string text, bool mono, bool faint)
    {
        var cell = ViewText.Plain(text, 11.5, faint ? "TextFaintBrush" : "TextBrush", mono, wrap: false);
        cell.VerticalAlignment = VerticalAlignment.Center;
        return cell;
    }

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
        _statusDot.Fill = ThemeLookup.Brush(tone switch
        {
            ProbeTone.Ok => "OkBrush",
            ProbeTone.Warn => "WarnBrush",
            ProbeTone.Danger => "DangerBrush",
            _ => "TextFaintBrush",
        });

    private void ClearResult()
    {
        _lastReport = "";
        _resultText.Text = "";
        _resultTitle.Text = "";
        _resultMeta.Text = "";
        _livePingActive = false;
        _copyButton.Content = Loc.T("复制报告");
        _copyButton.IsEnabled = false;
        ShowHops(null);
        ShowNextSteps(null);
        ShowRaw("");
        _resultPanel.IsVisible = false;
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
