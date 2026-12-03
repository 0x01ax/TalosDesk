using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using TalosDesk.Sys;

namespace TalosDesk.Views;

/// <summary>
/// 「本机」页:这台机器自己现在怎么样。
///
/// 【为什么不并进「监控」页】两页的数据源完全不同:监控页是 SSH 上读 /proc,
/// 这里读的是本进程所在机器的系统 API。远程主机连不上时,本机数据仍然有用。
///
/// 【为什么每秒自己刷】本机指标是「此刻」。只在页面可见时开表,切走就停,
/// 不留后台线程空转 —— 离开页面后再写控件也一律不认。
///
/// 【版面】从上到下五块:
/// 1) 概览卡:头像 + 机器名 + 系统/CPU,再一排胶囊(权限、内存、磁盘、开机、IP);
/// 2) 实时指标:四块等宽磁贴,CPU 带一分钟曲线,内存/提交带占用条;
/// 3) 硬件与系统:整机型号、主板、BIOS、显卡、屏幕、电源、时区等静态项;
/// 4) 网络接口:真网卡在前、虚拟网卡在后,带地址/MAC/网关/DNS;
/// 5) 存储与进程:左卷占用、中进程内存、右进程 CPU,并排才不浪费横向空间。
///
/// 【取不到就空着】每项独立兜底:网卡读不到不影响 CPU,进程列表不全不影响内存。
/// </summary>
public partial class VaultView
{
    /// <summary>CPU 曲线留 60 个点,正好一分钟。</summary>
    private const int CpuHistory = 60;

    private readonly LocalProbe _localProbe = new();
    private readonly List<double> _cpuHistory = new(CpuHistory);

    private DispatcherTimer? _localTimer;
    private bool _localBusy;
    private LocalFacts? _localFacts;

    // 1 秒刷新的那些格子。页面一切走就置空,迟到的采样结果不再往旧控件上写。
    private TextBlock? _cpuValue;
    private TextBlock? _ramValue;
    private TextBlock? _ramDetail;
    private TextBlock? _ramExtra;
    private TextBlock? _commitValue;
    private TextBlock? _commitDetail;
    private TextBlock? _netValue;
    private TextBlock? _netDetail;
    private TextBlock? _localNote;
    private LocalBar? _ramBar;
    private LocalBar? _commitBar;
    private Polyline? _cpuLine;
    private Line? _cpuBase;
    private Canvas? _cpuGraph;
    private StackPanel? _volumeHost;
    private TextBlock? _procSummary;
    private StackPanel? _procHost;
    private StackPanel? _procCpuHost;

    private void RenderLocalPage()
    {
        PageHost.Children.Clear();
        ClearLocalRefs();

        // 基础信息不会在运行中变,采一次缓住;切走再回来不必重读注册表。
        _localFacts ??= LocalProbe.ReadFacts();
        PageHost.Children.Add(BuildLocalHeroCard(_localFacts));
        PageHost.Children.Add(BuildLocalLiveSection());
        PageHost.Children.Add(BuildLocalHardwareCard(_localFacts));
        PageHost.Children.Add(BuildLocalAdapterCard(_localFacts.Adapters));
        PageHost.Children.Add(BuildLocalDetailSection());

        _cpuHistory.Clear();
        _localProbe.Prime();
        DrawCpuGraph();
        StartLocalSampling();
    }

    // ---- 概览 ----

    private FrameworkElement BuildLocalHeroCard(LocalFacts facts)
    {
        var avatar = new Border
        {
            Width = 46,
            Height = 46,
            CornerRadius = new CornerRadius(12),
            VerticalAlignment = VerticalAlignment.Top,
        };
        avatar.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");

        var initial = new TextBlock
        {
            Text = MachineInitial(facts.Machine),
            FontSize = 20,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        initial.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        avatar.Child = initial;

        var name = new TextBlock
        {
            Text = facts.Machine.Length > 0 ? facts.Machine : "本机",
            FontSize = 16,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var os = new TextBlock
        {
            Text = facts.Os.Length > 0 ? facts.Os : "未知系统",
            FontSize = 11.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        os.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var cpu = new TextBlock
        {
            Text = $"{facts.Cpu} · {facts.Cores} 线程",
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        cpu.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        // 胶囊按「是什么 → 有多少 → 在哪」排;地址用等宽字,IP 里数字对齐才好扫。
        var chips = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        chips.Children.Add(BuildBadge(facts.Elevated ? "管理员" : "普通权限", facts.Elevated));
        chips.Children.Add(BuildFactChip(facts.User));
        chips.Children.Add(BuildFactChip($"内存 {LocalFormat.Bytes(facts.RamTotal)}"));
        chips.Children.Add(BuildFactChip($"磁盘 {LocalFormat.Bytes(facts.DiskTotal)}"));
        chips.Children.Add(BuildFactChip($"已开机 {LocalFormat.Span(facts.Uptime)}"));
        foreach (var address in facts.Addresses)
            chips.Children.Add(BuildMonoChip(address));

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(name);
        texts.Children.Add(os);
        texts.Children.Add(cpu);
        texts.Children.Add(chips);

        if (facts.Note.Length > 0)
            texts.Children.Add(FactLine(facts.Note, "WarnBrush"));

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(avatar);

        texts.Margin = new Thickness(14, 0, 0, 0);
        Grid.SetColumn(texts, 1);
        grid.Children.Add(texts);

        return LocalCard(grid);
    }

    private static string MachineInitial(string machine) =>
        machine.Length > 0 ? char.ToUpperInvariant(machine[0]).ToString() : "本";

    // ---- 实时指标磁贴 ----

    private FrameworkElement BuildLocalLiveSection()
    {
        var section = new StackPanel();

        // 小标题:一个常亮绿点说明这页在自己动,右边的字交代口径。
        var head = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Margin = new Thickness(2, 8, 0, 8),
        };
        head.Children.Add(new Ellipse
        {
            Style = (Style)FindResource("StatusDot"),
            Fill = (Brush)FindResource("OkBrush"),
            Margin = new Thickness(0, 0, 7, 0),
        });

        var title = new TextBlock
        {
            Text = "实时",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        head.Children.Add(title);

        var note = new TextBlock
        {
            Text = "每秒刷新 · 离开本页停止",
            FontSize = 10.5,
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        head.Children.Add(note);
        section.Children.Add(head);

        var tiles = new Grid();
        for (var i = 0; i < 4; i++)
            tiles.ColumnDefinitions.Add(new ColumnDefinition());

        AddTile(tiles, 0, BuildCpuTile());
        AddTile(tiles, 1, BuildRamTile());
        AddTile(tiles, 2, BuildNetTile());
        AddTile(tiles, 3, BuildCommitTile());
        section.Children.Add(tiles);

        _localNote = new TextBlock
        {
            FontSize = 10.5,
            Margin = new Thickness(2, 8, 0, 0),
            Visibility = Visibility.Collapsed,
            TextWrapping = TextWrapping.Wrap,
        };
        _localNote.SetResourceReference(TextBlock.ForegroundProperty, "WarnBrush");
        section.Children.Add(_localNote);

        return section;
    }

    private Border BuildCpuTile()
    {
        var stack = new StackPanel();
        stack.Children.Add(TileCaption("CPU · 最近 60 秒"));
        _cpuValue = TileValue("—");
        stack.Children.Add(_cpuValue);

        // 曲线铺满磁贴:宽度由布局给,SizeChanged 时按实际宽高重算折点。
        _cpuGraph = new Canvas
        {
            Height = 34,
            Margin = new Thickness(0, 8, 0, 0),
            ClipToBounds = true,
        };
        _cpuGraph.SizeChanged += (_, _) => DrawCpuGraph();

        // 底槽线:刚开页面只有一两个点时,先给一条横线,免得看起来像没画出来。
        _cpuBase = new Line { StrokeThickness = 1 };
        _cpuBase.SetResourceReference(Shape.StrokeProperty, "LineBrush");
        _cpuGraph.Children.Add(_cpuBase);

        _cpuLine = new Polyline
        {
            StrokeThickness = 1.5,
            StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
        };
        _cpuLine.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        _cpuGraph.Children.Add(_cpuLine);
        stack.Children.Add(_cpuGraph);

        return BuildTile(stack);
    }

    private Border BuildRamTile()
    {
        var stack = new StackPanel();
        stack.Children.Add(TileCaption("内存"));
        _ramValue = TileValue("—");
        stack.Children.Add(_ramValue);

        _ramDetail = TileDetail("—");
        stack.Children.Add(_ramDetail);

        _ramExtra = TileDetail("—");
        stack.Children.Add(_ramExtra);

        _ramBar = NewLocalBar();
        _ramBar.Track.Margin = new Thickness(0, 9, 0, 0);
        stack.Children.Add(_ramBar.Track);
        return BuildTile(stack);
    }

    private Border BuildNetTile()
    {
        var stack = new StackPanel();
        stack.Children.Add(TileCaption("网络 · 全机合计"));

        _netValue = TileValue("—");
        stack.Children.Add(_netValue);

        _netDetail = TileDetail("—");
        _netDetail.Margin = new Thickness(0, 6, 0, 0);
        stack.Children.Add(_netDetail);
        return BuildTile(stack);
    }

    private Border BuildCommitTile()
    {
        var stack = new StackPanel();
        stack.Children.Add(TileCaption("提交内存"));
        _commitValue = TileValue("—");
        stack.Children.Add(_commitValue);

        _commitDetail = TileDetail("—");
        stack.Children.Add(_commitDetail);

        _commitBar = NewLocalBar();
        _commitBar.Track.Margin = new Thickness(0, 9, 0, 0);
        stack.Children.Add(_commitBar.Track);
        return BuildTile(stack);
    }

    private void AddTile(Grid grid, int column, Border tile)
    {
        // Grid 没有列间距,磁贴之间靠左外边距分开。
        tile.Margin = new Thickness(column == 0 ? 0 : 10, 0, 0, 0);
        Grid.SetColumn(tile, column);
        grid.Children.Add(tile);
    }

    private Border BuildTile(FrameworkElement content)
    {
        var tile = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(14, 11, 14, 12),
            MinHeight = 104,
            Child = content,
        };
        tile.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        tile.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return tile;
    }

    private static TextBlock TileCaption(string text)
    {
        var block = new TextBlock { Text = text, FontSize = 10.5 };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        return block;
    }

    private static TextBlock TileValue(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 18,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        return block;
    }

    private static TextBlock TileDetail(string text)
    {
        var block = new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        return block;
    }

    // ---- 硬件与系统 ----

    private FrameworkElement BuildLocalHardwareCard(LocalFacts facts)
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("硬件与系统"));

        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        AddFact(wrap, "整机型号", Fallback(facts.SystemModel));
        AddFact(wrap, "主板", Fallback(facts.Board));
        AddFact(wrap, "BIOS", Fallback(facts.Bios));
        AddFact(wrap, "显卡", Fallback(facts.Gpu));
        AddFact(wrap, "处理器", Fallback(facts.Cpu));
        AddFact(wrap, "核心",
            $"{facts.PhysicalCores} 物理 / {facts.Cores} 线程" +
            (facts.CpuMhz > 0 ? $" · {facts.CpuMhz / 1000.0:0.0#} GHz" : ""));
        AddFact(wrap, "屏幕", facts.ScreenWidth > 0
            ? $"{facts.ScreenWidth} × {facts.ScreenHeight} · {facts.Dpi * 100 / 96}%"
            : "—");
        AddFact(wrap, "电源", PowerText(facts));
        AddFact(wrap, "系统安装", facts.InstalledAt?.ToString("yyyy-MM-dd") ?? "—");
        AddFact(wrap, "启动时间", facts.BootAt.ToString("MM-dd HH:mm"));
        AddFact(wrap, "时区", Fallback(facts.TimeZone));
        AddFact(wrap, "语言", Fallback(facts.Culture));
        AddFact(wrap, "架构", Fallback(facts.Arch));
        AddFact(wrap, "运行库", Fallback(facts.Runtime));
        AddFact(wrap, "系统目录", Environment.SystemDirectory);
        stack.Children.Add(wrap);

        return LocalCard(stack);
    }

    /// <summary>一个字段块:小标题在上、值在下。宽度固定,靠 WrapPanel 自动换行。</summary>
    private static void AddFact(WrapPanel wrap, string label, string value)
    {
        var caption = new TextBlock { Text = label, FontSize = 10.5 };
        caption.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var text = new TextBlock
        {
            Text = value,
            FontSize = 11.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var cell = new StackPanel { Width = 246, Margin = new Thickness(0, 0, 18, 12) };
        cell.Children.Add(caption);
        cell.Children.Add(text);
        wrap.Children.Add(cell);
    }

    private static string Fallback(string value) => value.Length > 0 ? value : "—";

    private static string PowerText(LocalFacts facts)
    {
        if (!facts.HasBattery)
            return facts.OnAc ? "交流供电" : "无电池";

        var percent = facts.BatteryPercent >= 0 ? $" · 电池 {facts.BatteryPercent}%" : "";
        return (facts.OnAc ? "交流供电" : "电池供电") + percent;
    }

    // ---- 网络接口 ----

    private FrameworkElement BuildLocalAdapterCard(IReadOnlyList<AdapterInfo> adapters)
    {
        // 采集层已把 NDIS 筛选器/协议驱动滤掉,剩下的真实+虚拟网卡通常十几条。
        // 上限 16 只是兜底:虚拟机开得多的机器可能会更多,截掉的都是排在最后的。
        const int shown = 16;
        var visible = adapters.Take(shown).ToList();
        var note = adapters.Count > visible.Count
            ? $"{adapters.Count} 个 · 显示前 {visible.Count}"
            : adapters.Count > 0 ? $"{adapters.Count} 个适配器" : null;

        var stack = new StackPanel();
        stack.Children.Add(CardHeader("网络接口", note));

        if (visible.Count == 0)
        {
            stack.Children.Add(FactLine("没有可读的网卡", "TextFaintBrush"));
            return LocalCard(stack);
        }

        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var adapter in visible)
            wrap.Children.Add(BuildAdapterBlock(adapter));
        stack.Children.Add(wrap);

        return LocalCard(stack);
    }

    private FrameworkElement BuildAdapterBlock(AdapterInfo adapter)
    {
        var dot = new Ellipse
        {
            Style = (Style)FindResource("StatusDot"),
            Margin = new Thickness(0, 4, 8, 0),
            VerticalAlignment = VerticalAlignment.Top,
        };
        dot.SetResourceReference(Shape.FillProperty, adapter.Up ? "OkBrush" : "TextFaintBrush");

        var name = new TextBlock
        {
            Text = adapter.Name,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

        var meta = new TextBlock
        {
            Text = BuildAdapterMeta(adapter),
            FontSize = 10.5,
            Margin = new Thickness(0, 2, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        meta.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");

        var detail = new TextBlock
        {
            Text = BuildAdapterDetail(adapter),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 10.5,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        detail.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

        var texts = new StackPanel();
        texts.Children.Add(name);
        texts.Children.Add(meta);
        texts.Children.Add(detail);

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.Children.Add(dot);
        Grid.SetColumn(texts, 1);
        row.Children.Add(texts);

        return new StackPanel { Width = 520, Margin = new Thickness(0, 0, 24, 14), Children = { row } };
    }

    private static string BuildAdapterMeta(AdapterInfo adapter)
    {
        var parts = new List<string> { adapter.Kind };
        if (adapter.Speed > 0)
            parts.Add(FormatSpeed(adapter.Speed));
        parts.Add(adapter.Up ? "已连接" : "未连接");
        if (adapter.Description.Length > 0)
            parts.Add(adapter.Description);
        return string.Join(" · ", parts);
    }

    private static string FormatSpeed(long bitsPerSecond) => bitsPerSecond switch
    {
        >= 1_000_000_000 => $"{bitsPerSecond / 1_000_000_000.0:0.#} Gbps",
        >= 1_000_000 => $"{bitsPerSecond / 1_000_000.0:0.#} Mbps",
        >= 1000 => $"{bitsPerSecond / 1000.0:0.#} Kbps",
        _ => $"{bitsPerSecond} bps",
    };

    private static string BuildAdapterDetail(AdapterInfo adapter)
    {
        var parts = new List<string>();
        if (adapter.Addresses.Length > 0)
            parts.Add(adapter.Addresses);
        if (adapter.Mac.Length > 0)
            parts.Add(adapter.Mac);
        if (adapter.Gateway.Length > 0)
            parts.Add($"网关 {adapter.Gateway}");
        if (adapter.Dns.Length > 0)
            parts.Add($"DNS {adapter.Dns}");
        return parts.Count > 0 ? string.Join(" · ", parts) : "无地址";
    }

    // ---- 存储与进程 ----

    private FrameworkElement BuildLocalDetailSection()
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var volumes = BuildLocalVolumeCard();
        volumes.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(volumes);

        var processes = BuildLocalProcessCard();
        processes.Margin = new Thickness(0, 0, 10, 0);
        Grid.SetColumn(processes, 1);
        grid.Children.Add(processes);

        var cpuTop = BuildLocalCpuProcessCard();
        Grid.SetColumn(cpuTop, 2);
        grid.Children.Add(cpuTop);

        // 三张卡各按自己的行数长高:卷少的时候不该被进程卡撑出一块空底。
        volumes.VerticalAlignment = VerticalAlignment.Top;
        processes.VerticalAlignment = VerticalAlignment.Top;
        cpuTop.VerticalAlignment = VerticalAlignment.Top;

        return grid;
    }

    private FrameworkElement BuildLocalVolumeCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("磁盘"));

        var host = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        _volumeHost = host;
        stack.Children.Add(host);
        return LocalCard(stack);
    }

    private FrameworkElement BuildLocalProcessCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("进程 · 内存"));

        _procSummary = new TextBlock
        {
            Text = "—",
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 4),
        };
        _procSummary.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        stack.Children.Add(_procSummary);

        var host = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        _procHost = host;
        stack.Children.Add(host);
        return LocalCard(stack);
    }

    private FrameworkElement BuildLocalCpuProcessCard()
    {
        var stack = new StackPanel();
        stack.Children.Add(CardHeader("进程 · CPU", "本拍"));

        var host = new StackPanel { Margin = new Thickness(0, 2, 0, 0) };
        _procCpuHost = host;
        stack.Children.Add(host);
        return LocalCard(stack);
    }

    private static FrameworkElement CardHeader(string title, string? note = null)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var name = new TextBlock
        {
            Text = title,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        };
        name.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        row.Children.Add(name);

        if (note is not null)
        {
            var hint = new TextBlock
            {
                Text = note,
                FontSize = 10.5,
                VerticalAlignment = VerticalAlignment.Center,
            };
            hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            Grid.SetColumn(hint, 1);
            row.Children.Add(hint);
        }

        return row;
    }

    private void RebuildVolumes(IReadOnlyList<VolumeStat> volumes)
    {
        if (_volumeHost is null)
            return;

        _volumeHost.Children.Clear();
        if (volumes.Count == 0)
        {
            _volumeHost.Children.Add(FactLine("没有可读的卷", "TextFaintBrush"));
            return;
        }

        foreach (var volume in volumes)
        {
            var used = Math.Max(0, volume.Total - volume.Free);
            var percent = LocalFormat.Percent(used, volume.Total);

            var label = new TextBlock
            {
                Text = volume.Label,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");

            // 文件系统与卷类型不是主角,但看磁盘时经常要:挂在盘符下面一行小字。
            var formatText = volume.Kind.Length > 0
                ? $"{volume.Format} · {volume.Kind}"
                : volume.Format;
            var format = new TextBlock
            {
                Text = formatText,
                FontSize = 9.5,
                Margin = new Thickness(0, 1, 0, 0),
                Visibility = formatText.Length > 0 ? Visibility.Visible : Visibility.Collapsed,
            };
            format.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");

            var labelStack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            labelStack.Children.Add(label);
            labelStack.Children.Add(format);

            var grid = new Grid { Margin = new Thickness(0, 9, 0, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(62) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            grid.Children.Add(labelStack);

            var bar = NewLocalBar();
            bar.Track.Margin = new Thickness(10, 0, 12, 0);
            SetBar(bar, percent, percent >= 90 ? "DangerBrush" : percent >= 80 ? "WarnBrush" : "AccentBrush");
            Grid.SetColumn(bar.Track, 1);
            grid.Children.Add(bar.Track);

            var value = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
            };

            var percentText = new TextBlock
            {
                Text = $"{percent:0}%",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
            };
            percentText.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            value.Children.Add(percentText);

            var freeText = new TextBlock
            {
                Text = $"剩 {LocalFormat.Bytes(volume.Free)} / {LocalFormat.Bytes(volume.Total)}",
                FontSize = 10.5,
                Margin = new Thickness(8, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            freeText.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            value.Children.Add(freeText);

            Grid.SetColumn(value, 2);
            grid.Children.Add(value);
            _volumeHost.Children.Add(grid);
        }
    }

    private void RebuildProcesses(
        int count,
        IReadOnlyList<ProcessStat> topMemory,
        IReadOnlyList<ProcessCpuStat> topCpu,
        long ramTotal,
        uint threads,
        uint handles)
    {
        if (_procHost is null || _procCpuHost is null)
            return;

        _procHost.Children.Clear();
        _procCpuHost.Children.Clear();

        if (_procSummary is not null)
        {
            _procSummary.Text = count > 0
                ? $"共 {count} 个进程 · {threads:N0} 线程 · {handles:N0} 句柄"
                : "进程列表读不到";
        }

        for (var i = 0; i < topMemory.Count; i++)
        {
            var process = topMemory[i];
            var share = ramTotal > 0 ? process.WorkingSet * 100.0 / ramTotal : 0;
            _procHost.Children.Add(ProcessRow(
                i + 1,
                process.Name,
                LocalFormat.Bytes(process.WorkingSet),
                $"{share:0.#}%"));
        }

        // 第一拍没有累计时间的基线,CPU 榜从第二拍才有数。
        if (topCpu.Count == 0)
        {
            _procCpuHost.Children.Add(FactLine("首拍基线,下一秒出现", "TextFaintBrush"));
            return;
        }

        for (var i = 0; i < topCpu.Count; i++)
        {
            var process = topCpu[i];
            _procCpuHost.Children.Add(ProcessRow(i + 1, process.Name, $"{process.Percent:0.#}%", null));
        }
    }

    /// <summary>一行进程:序号、名字、右侧数值,可选的占比第三列。</summary>
    private Grid ProcessRow(int index, string name, string value, string? share)
    {
        var grid = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (share is not null)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(44) });

        var rank = new TextBlock
        {
            Text = index.ToString(),
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
        };
        rank.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
        grid.Children.Add(rank);

        var label = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var amount = new TextBlock
        {
            Text = value,
            FontFamily = (FontFamily)FindResource("MonoFont"),
            FontSize = 11,
            Margin = new Thickness(12, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        amount.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        Grid.SetColumn(amount, 2);
        grid.Children.Add(amount);

        if (share is not null)
        {
            var shareText = new TextBlock
            {
                Text = share,
                FontFamily = (FontFamily)FindResource("MonoFont"),
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center,
            };
            shareText.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            Grid.SetColumn(shareText, 3);
            grid.Children.Add(shareText);
        }

        return grid;
    }

    // ---- 采样循环 ----

    private void StartLocalSampling()
    {
        StopLocalSampling();

        _localTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1),
        };
        _localTimer.Tick += OnLocalTick;
        _localTimer.Start();
    }

    private void StopLocalSampling()
    {
        if (_localTimer is not null)
        {
            _localTimer.Stop();
            _localTimer.Tick -= OnLocalTick;
            _localTimer = null;
        }

        _localBusy = false;
        _cpuHistory.Clear();
    }

    private void OnLocalTick(object? sender, EventArgs e) => _ = RefreshLocalAsync();

    private async Task RefreshLocalAsync()
    {
        // 上一拍还没回来就跳过这一拍:进程枚举偶尔会卡在受保护的进程上。
        if (_localBusy || CurrentSection != VaultSection.Local)
            return;

        _localBusy = true;
        try
        {
            var tick = await Task.Run(_localProbe.Next);
            if (CurrentSection == VaultSection.Local)
                ApplyLocalTick(tick);
        }
        catch (Exception ex)
        {
            // 采集失败不该把页面打死:保留上一拍,只把原因写在卡片底部。
            if (CurrentSection == VaultSection.Local && _localNote is not null)
            {
                _localNote.Text = "采样失败:" + ex.Message;
                _localNote.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            _localBusy = false;
        }
    }

    private void ApplyLocalTick(LocalTick tick)
    {
        if (_cpuValue is null || _ramValue is null || _ramDetail is null || _ramExtra is null
            || _commitValue is null || _commitDetail is null
            || _netValue is null || _netDetail is null || _localNote is null)
        {
            return;
        }

        _cpuValue.Text = $"{tick.CpuPercent:0}%";

        var ramPercent = LocalFormat.Percent(tick.RamUsed, tick.RamTotal);
        _ramValue.Text = $"{ramPercent:0}%";
        _ramDetail.Text = $"{LocalFormat.Bytes(tick.RamUsed)} / {LocalFormat.Bytes(tick.RamTotal)}";
        _ramExtra.Text = $"可用 {LocalFormat.Bytes(tick.RamAvailable)} · 缓存 {LocalFormat.Bytes(tick.CacheBytes)}";
        SetBar(_ramBar, ramPercent, ramPercent >= 90 ? "DangerBrush" : "AccentBrush");

        _commitValue.Text = LocalFormat.Bytes(tick.CommitUsed);
        _commitDetail.Text = $"上限 {LocalFormat.Bytes(tick.CommitLimit)}";
        var commitPercent = LocalFormat.Percent(tick.CommitUsed, tick.CommitLimit);
        SetBar(_commitBar, commitPercent, commitPercent >= 90 ? "DangerBrush" : "AccentBrush");

        _netValue.Text = $"↓ {LocalFormat.Rate(tick.NetDown)}";
        _netDetail.Text = $"↑ {LocalFormat.Rate(tick.NetUp)}";

        _cpuHistory.Add(tick.CpuPercent);
        while (_cpuHistory.Count > CpuHistory)
            _cpuHistory.RemoveAt(0);
        DrawCpuGraph();

        RebuildVolumes(tick.Volumes);
        RebuildProcesses(tick.ProcessCount, tick.TopProcesses, tick.TopCpuProcesses,
            tick.RamTotal, tick.Threads, tick.Handles);

        _localNote.Text = tick.Note;
        _localNote.Visibility = tick.Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>最新的点贴右边;点数不足一分钟时曲线从右往左长。</summary>
    private void DrawCpuGraph()
    {
        if (_cpuLine is null || _cpuGraph is null)
            return;

        var width = _cpuGraph.ActualWidth;
        var height = _cpuGraph.ActualHeight;
        if (width < 2 || height < 2)
            return;

        if (_cpuBase is not null)
        {
            _cpuBase.X1 = 0;
            _cpuBase.X2 = width;
            _cpuBase.Y1 = height - 0.5;
            _cpuBase.Y2 = height - 0.5;
        }

        var points = new PointCollection();
        var count = _cpuHistory.Count;
        if (count > 0)
        {
            var step = width / (CpuHistory - 1);
            for (var i = 0; i < count; i++)
            {
                var x = width - (count - 1 - i) * step;
                var y = height - 1.5 - _cpuHistory[i] / 100.0 * (height - 3);
                points.Add(new Point(x, y));
            }
        }

        _cpuLine.Points = points;
    }

    // ---- 小件 ----

    private Border LocalCard(UIElement child)
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(16, 14, 16, 14),
            Margin = new Thickness(0, 0, 0, 10),
            BorderThickness = new Thickness(1),
            Child = child,
        };
        card.SetResourceReference(Border.BackgroundProperty, "BgElevBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "LineBrush");
        return card;
    }

    private static TextBlock FactLine(string text, string brush = "TextDimBrush")
    {
        var line = new TextBlock
        {
            Text = text,
            FontSize = 11,
            Margin = new Thickness(0, 3, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        line.SetResourceReference(TextBlock.ForegroundProperty, brush);
        return line;
    }

    /// <summary>一条事实胶囊(用户名、内存、开机时长…)。和转发页那个静态同名件刻意分名。</summary>
    private Border BuildFactChip(string text)
    {
        var chip = new Border
        {
            Style = (Style)FindResource("ChipBorder"),
            Margin = new Thickness(0, 0, 6, 6),
        };

        var label = new TextBlock { Text = text, Style = (Style)FindResource("ChipText") };
        chip.Child = label;
        return chip;
    }

    private Border BuildMonoChip(string text)
    {
        var chip = new Border
        {
            Style = (Style)FindResource("ChipBorder"),
            Margin = new Thickness(0, 0, 6, 6),
        };

        var label = new TextBlock
        {
            Text = text,
            Style = (Style)FindResource("ChipText"),
            FontFamily = (FontFamily)FindResource("MonoFont"),
        };
        chip.Child = label;
        return chip;
    }

    /// <summary>权限胶囊:管理员才点强调色 —— 普通权限是常态,不该整排都是亮色。</summary>
    private Border BuildBadge(string text, bool accent)
    {
        var badge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(7, 2, 7, 2),
            Margin = new Thickness(0, 0, 6, 6),
            VerticalAlignment = VerticalAlignment.Center,
        };
        badge.SetResourceReference(Border.BackgroundProperty, accent ? "AccentFillBrush" : "BgInsetBrush");

        var label = new TextBlock { Text = text, FontSize = 10.5 };
        label.SetResourceReference(TextBlock.ForegroundProperty, accent ? "AccentBrush" : "TextFaintBrush");
        badge.Child = label;
        return badge;
    }

    private LocalBar NewLocalBar()
    {
        var bar = new LocalBar();
        bar.Track.ColumnDefinitions.Add(bar.On);
        bar.Track.ColumnDefinitions.Add(bar.Off);
        bar.Fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
        Grid.SetColumn(bar.Fill, 0);
        bar.Track.Children.Add(bar.Fill);
        return bar;
    }

    /// <summary>条形用两段星号列表达占比,不靠算像素宽度 —— 窗口缩放时自然跟着走。</summary>
    private static void SetBar(LocalBar? bar, double percent, string brush)
    {
        if (bar is null)
            return;

        var on = Math.Clamp(percent, 0, 100);
        bar.On.Width = new GridLength(Math.Max(on, 0.01), GridUnitType.Star);
        bar.Off.Width = new GridLength(Math.Max(100 - on, 0.01), GridUnitType.Star);
        bar.Fill.SetResourceReference(Border.BackgroundProperty, brush);
    }

    private void ClearLocalRefs()
    {
        _cpuValue = null;
        _ramValue = null;
        _ramDetail = null;
        _ramExtra = null;
        _commitValue = null;
        _commitDetail = null;
        _netValue = null;
        _netDetail = null;
        _localNote = null;
        _ramBar = null;
        _commitBar = null;
        _cpuLine = null;
        _cpuBase = null;
        _cpuGraph = null;
        _volumeHost = null;
        _procSummary = null;
        _procHost = null;
        _procCpuHost = null;
    }

    /// <summary>一条指标的底槽 + 填充。两段列宽由 <see cref="SetBar"/> 改。</summary>
    private sealed class LocalBar
    {
        public Grid Track { get; } = new()
        {
            Height = 5,
            VerticalAlignment = VerticalAlignment.Center,
        };

        public ColumnDefinition On { get; } = new();

        public ColumnDefinition Off { get; } = new();

        public Border Fill { get; } = new() { CornerRadius = new CornerRadius(2.5) };
    }
}
