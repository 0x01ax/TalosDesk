using System.Diagnostics;
using System.IO;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// Qoder 式轻量折叠头:小箭头图标 + 淡字标签,整行可点。
/// 工具组与思考块共用,保证面板里所有折叠块长一个样。
/// </summary>
internal sealed class AgentFoldHeader : Border
{
    private readonly AgentIcon _chevron;
    private readonly TextBlock _label;
    private bool _expanded;

    public event Action? Toggled;

    public AgentFoldHeader(bool expanded)
    {
        _expanded = expanded;
        Background = Brushes.Transparent;
        Cursor = new Cursor(StandardCursorType.Hand);
        HorizontalAlignment = HorizontalAlignment.Left;

        _chevron = new AgentIcon("IconChevronDown", AgentUi.IconSmall).WithBrush("TextFaintBrush");
        _label = new TextBlock
        {
            FontSize = AgentUi.MetaFont,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
        };

        Child = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { _chevron, _label },
        };

        PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                Toggled?.Invoke();
        };
        PointerEntered += (_, _) => SetHover(true);
        PointerExited += (_, _) => SetHover(false);
        Apply();
    }

    public bool Expanded
    {
        get => _expanded;
        set
        {
            if (_expanded == value)
                return;
            _expanded = value;
            Apply();
        }
    }

    public string Text
    {
        get => _label.Text ?? "";
        set => _label.Text = value;
    }

    private void Apply() => _chevron.SetIcon(_expanded ? "IconChevronDown" : "IconChevronRight");

    private void SetHover(bool hover)
    {
        var key = hover ? "TextDimBrush" : "TextFaintBrush";
        _label.Foreground = ThemeLookup.Brush(key);
        _chevron.WithBrush(key);
    }
}

/// <summary>
/// 一轮里的工具调用合成一组 —— 一个问题跑过哪些命令、结果是什么,
/// 收起时只占一行(「4 条命令 · 0.6s」),点标题才展开按执行顺序列出。
/// 对齐 WPF 壳 AgentPanel.Stream 的 ToolGroupRow。
/// </summary>
internal sealed class AgentToolGroup
{
    /// <summary>界面展示上限:结果入历史时已限长,这里再收一道,免得一次展开重排几万字符。</summary>
    private const int MaxShownChars = 4000;

    private readonly AgentFoldHeader _header;
    private readonly StackPanel _list;
    private readonly Border _body;
    private int _count;
    private TimeSpan _total;
    private bool _onlyCommands = true;
    private bool _expanded;

    public StackPanel Root { get; }

    public AgentToolGroup(bool expanded)
    {
        _header = new AgentFoldHeader(expanded);
        _header.Margin = new Thickness(0, 0, 0, 2);
        _header.Toggled += Toggle;

        _list = new StackPanel();
        _body = new Border
        {
            Child = _list,
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 3, 0, 0),
            Margin = new Thickness(0, 0, 0, 4),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
        };

        Root = new StackPanel { Margin = new Thickness(0, 0, 6, 3) };
        Root.Children.Add(_header);
        Root.Children.Add(_body);

        _expanded = expanded;
        _body.IsVisible = expanded;
        RenderHeader();
    }

    /// <summary>先出条目,结果稍后回填 —— 展开时能看见跑的到底是什么;收起时只累计数。</summary>
    public AgentToolEntry Begin(string label, bool isCommand)
    {
        _count++;
        if (!isCommand)
            _onlyCommands = false;

        var entry = new AgentToolEntry(this, label);
        _list.Children.Add(entry.Root);
        RenderHeader();
        return entry;
    }

    /// <summary>本轮收尾:收起成一行。想回看随时点开。</summary>
    public void Finish()
    {
        _expanded = false;
        _body.IsVisible = false;
        RenderHeader();
    }

    internal void OnEntryDone(TimeSpan? elapsed)
    {
        if (elapsed is { } span)
            _total += span;
        RenderHeader();
    }

    private void Toggle()
    {
        _expanded = !_expanded;
        _body.IsVisible = _expanded;
        RenderHeader();
    }

    private void RenderHeader()
    {
        // 全是命令就叫「命令」,掺了界面/文件操作就叫「操作」—— 话术跟着实际内容。
        var noun = _onlyCommands ? Loc.T("命令") : Loc.T("操作");
        _header.Text = _count + Loc.T(" 条") + noun
            + (_total > TimeSpan.Zero ? Loc.T(" · ") + Elapsed.Describe(_total) : "");
        _header.Expanded = _expanded;
    }
}

/// <summary>组内一条:命令行(命令显原文、别的工具显名字)+ 可选中的结果正文 + 截屏缩略图。</summary>
internal sealed class AgentToolEntry
{
    /// <summary>界面展示上限:结果入历史时已限长,这里再收一道,免得一次展开重排几万字符。</summary>
    private const int MaxShownChars = 4000;

    private readonly AgentToolGroup _group;
    private readonly string _label;
    private readonly TextBox _line;
    private bool _done;

    public StackPanel Root { get; }

    public AgentToolEntry(AgentToolGroup group, string label)
    {
        _group = group;
        _label = label;
        _line = ViewText.Plain(label, AgentUi.ToolFont, "TextFaintBrush", mono: true);
        _line.Margin = new Thickness(0, 0, 0, 2);

        Root = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        Root.Children.Add(_line);
    }

    /// <summary>挂上结果与耗时;带截屏存档的顺带把画面缩略图挂出来。</summary>
    public void Done(string? result, TimeSpan? elapsed)
    {
        if (_done)
            return;
        _done = true;
        if (elapsed is { } span)
            _line.Text = _label + Loc.T(" · ") + Elapsed.Describe(span);
        _group.OnEntryDone(elapsed);

        if (string.IsNullOrWhiteSpace(result))
            return;

        var (text, shot) = SplitShot(result);
        if (text.Trim().Length > 0)
        {
            Root.Children.Add(ViewText.Plain(
                text.Length <= MaxShownChars
                    ? text.TrimEnd()
                    : text[..MaxShownChars] + Loc.T($"\n…(共 {text.Length} 字符,界面只显示前 {MaxShownChars} 字符)…"),
                AgentUi.ToolFont, "TextDimBrush", mono: true));
        }

        if (shot is not null && BuildShot(shot) is { } preview)
            Root.Children.Add(preview);
    }

    /// <summary>结果尾部的「[截屏] 路径」抽出来:文字照旧进正文,图片单独挂缩略图。</summary>
    private static (string Text, string? Shot) SplitShot(string result)
    {
        const string marker = "\n[截屏] ";
        var at = result.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return (result, null);

        var path = result[(at + marker.Length)..].Trim();
        return path.Length > 0 && File.Exists(path)
            ? (result[..at], path)
            : (result, null);
    }

    /// <summary>截屏缩略图:缩到 640 宽解码,点一下交给系统看图程序开原图。</summary>
    private static Control? BuildShot(string path)
    {
        Bitmap bitmap;
        try
        {
            using var stream = File.OpenRead(path);
            bitmap = Bitmap.DecodeToWidth(stream, 640, BitmapInterpolationMode.HighQuality);
        }
        catch
        {
            // 图读不出来就只留文字结果,不因一张缩略图打断整轮
            return null;
        }

        var image = new Image
        {
            Source = bitmap,
            Stretch = Stretch.Uniform,
            MaxHeight = 220,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var frame = new Border
        {
            Child = image,
            BorderThickness = new Thickness(1),
            BorderBrush = ThemeLookup.Brush("LineStrongBrush"),
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        frame.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left)
                return;
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // 没有默认看图程序就算了,不弹框打断对话
            }
        };
        return frame;
    }
}

/// <summary>
/// 思考内容折叠块(Qoder 式轻量文本,不套边框卡片):
/// 流式时展开,灰字跟着长;结束后收起并报耗时(「思考了 8.3s」);
/// 历史重画没有计时数据,话术退化为「思考过程」。点标题随时展开复盘。
/// </summary>
internal sealed class AgentThinkingCard
{
    private readonly AgentFoldHeader _header;
    private readonly TextBox _body;
    private readonly Stopwatch _sw = Stopwatch.StartNew();
    private readonly StringBuilder _text = new();
    private bool _expanded = true;
    private string _label = Loc.T("思考中…");

    public StackPanel Root { get; }

    public AgentThinkingCard(string text)
    {
        _header = new AgentFoldHeader(expanded: true);
        _header.Margin = new Thickness(0, 0, 0, 1);
        _header.Toggled += Toggle;

        _body = ViewText.Plain(text, AgentUi.SecondaryFont, "TextDimBrush");
        _body.Margin = new Thickness(16, 2, 0, 0);
        _text.Append(text);

        Root = new StackPanel { Margin = new Thickness(0, 0, 6, 8) };
        Root.Children.Add(_header);
        Root.Children.Add(_body);

        if (text.Length > 0)
        {
            // 历史重画:拿不到当初的耗时,只报「思考过程」。
            _label = Loc.T("思考过程");
            Collapse();
        }
        else
        {
            RenderHeader();
        }
    }

    public void Append(string piece)
    {
        if (piece.Length == 0)
            return;
        _text.Append(piece);
        _body.Text = _text.ToString();
    }

    public void Collapse()
    {
        _expanded = false;
        _body.IsVisible = false;
        if (_label == Loc.T("思考中…"))
            _label = Loc.T($"思考了 {Elapsed.Describe(_sw.Elapsed)}");
        RenderHeader();
    }

    private void Toggle()
    {
        _expanded = !_expanded;
        _body.IsVisible = _expanded;
        RenderHeader();
    }

    private void RenderHeader()
    {
        _header.Text = _label;
        _header.Expanded = _expanded;
    }
}

/// <summary>
/// 底部待办条(Qoder 式):折叠时一行「待办 ... x/y 已完成」,点开看每项状态。
/// 有未完成项时更新后自动展开,全部完成自动收起;无待办整条隐藏。
/// </summary>
internal sealed class AgentTodoPanel
{
    private readonly AgentIcon _chevron;
    private readonly TextBlock _title;
    private readonly TextBlock _count;
    private readonly Border _header;
    private readonly StackPanel _list;
    private readonly Border _body;
    private bool _expanded;
    private readonly List<RowIconState> _rowIcons = new();
    private readonly HashSet<string> _loadingContents = new(StringComparer.Ordinal);
    private DispatcherTimer? _spinTimer;

    private sealed record RowIconState(string Content, AgentIcon Icon, string NormalIconKey, string NormalBrushKey);

    public StackPanel Root { get; }

    /// <summary>点击某个任务点请求跳转到对应对话片段。</summary>
    public Action<TodoItem>? JumpRequested { get; set; }

    public AgentTodoPanel()
    {
        _chevron = new AgentIcon("IconChevronRight", AgentUi.IconSmall).WithBrush("TextFaintBrush");
        _title = new TextBlock
        {
            Text = Loc.T("待办"),
            FontSize = AgentUi.MetaFont,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
        };
        _count = new TextBlock
        {
            FontSize = AgentUi.MetaFont,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.Children.Add(_chevron);
        Grid.SetColumn(_title, 1);
        headGrid.Children.Add(_title);
        Grid.SetColumn(_count, 2);
        headGrid.Children.Add(_count);

        _header = new Border
        {
            Child = headGrid,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(0, 1, 0, 1),
        };
        _header.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                Toggle();
        };
        _header.PointerEntered += (_, _) =>
        {
            _title.Foreground = ThemeLookup.Brush("TextDimBrush");
            _chevron.WithBrush("TextDimBrush");
        };
        _header.PointerExited += (_, _) =>
        {
            _title.Foreground = ThemeLookup.Brush("TextFaintBrush");
            _chevron.WithBrush("TextFaintBrush");
        };

        _list = new StackPanel();
        _body = new Border
        {
            Child = _list,
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 2, 0, 2),
            Margin = new Thickness(0, 3, 0, 0),
        };

        Root = new StackPanel { IsVisible = false, Margin = new Thickness(0, 0, 0, 6) };
        Root.Children.Add(_header);
        Root.Children.Add(_body);
        Apply();
    }

    /// <summary>整表刷新;autoExpand 为 true 时按完成度自动展开/收起(刷新主题时传 false 保留用户选择)。</summary>
    public void Update(IReadOnlyList<TodoItem> items, bool autoExpand = true)
    {
        _list.Children.Clear();
        _rowIcons.Clear();
        if (items.Count == 0)
        {
            ClearRowLoading();
            Root.IsVisible = false;
            _count.Text = "";
            return;
        }

        var done = 0;
        foreach (var item in items)
        {
            if (item.IsCompleted)
                done++;
            _list.Children.Add(BuildRow(item));
        }

        SyncRowIcons();
        _count.Text = Loc.T($"{done}/{items.Count} 已完成");
        if (autoExpand)
            _expanded = done < items.Count;
        Apply();
        Root.IsVisible = true;
    }

    /// <summary>行首切换为旋转圆弧或恢复状态图标;动画期间清单整表刷新也能保持转圈。</summary>
    public void SetRowLoading(TodoItem item, bool loading)
    {
        if (loading)
            _loadingContents.Add(item.Content);
        else
            _loadingContents.Remove(item.Content);
        SyncRowIcons();
    }

    public void ClearRowLoading()
    {
        _loadingContents.Clear();
        SyncRowIcons();
    }

    private void SyncRowIcons()
    {
        foreach (var state in _rowIcons)
        {
            if (_loadingContents.Contains(state.Content))
            {
                state.Icon.SetIcon("IconSpinner");
                state.Icon.WithBrush("AccentBrush");
                state.Icon.RenderTransformOrigin = RelativePoint.Center;
                state.Icon.RenderTransform ??= new RotateTransform();
            }
            else
            {
                state.Icon.SetIcon(state.NormalIconKey);
                state.Icon.WithBrush(state.NormalBrushKey);
                state.Icon.RenderTransform = null;
            }
        }
        SyncSpinTimer();
    }

    private void SyncSpinTimer()
    {
        if (_loadingContents.Count == 0)
        {
            _spinTimer?.Stop();
            return;
        }

        _spinTimer ??= CreateSpinTimer();
        _spinTimer.Start();
    }

    private DispatcherTimer CreateSpinTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(33) };
        timer.Tick += (_, _) =>
        {
            foreach (var state in _rowIcons)
            {
                if (!_loadingContents.Contains(state.Content))
                    continue;
                if (state.Icon.RenderTransform is not RotateTransform rotate)
                {
                    rotate = new RotateTransform();
                    state.Icon.RenderTransformOrigin = RelativePoint.Center;
                    state.Icon.RenderTransform = rotate;
                }
                rotate.Angle = (rotate.Angle + 30) % 360;
            }
        };
        return timer;
    }

    private Control BuildRow(TodoItem item)
    {
        var iconKey = item.IsCompleted ? "IconCheck" : item.IsInProgress ? "IconBolt" : "IconChevronRight";
        var brushKey = item.IsCompleted ? "OkBrush" : item.IsInProgress ? "AccentBrush" : "TextFaintBrush";
        var textBrush = ThemeLookup.Brush(item.IsCompleted ? "TextFaintBrush" : item.IsInProgress ? "TextBrush" : "TextDimBrush");
        var icon = new AgentIcon(iconKey, AgentUi.IconInline).WithBrush(brushKey);
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        _rowIcons.Add(new RowIconState(item.Content, icon, iconKey, brushKey));

        var text = new TextBlock
        {
            Text = item.Content,
            FontSize = AgentUi.SecondaryFont,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
            Foreground = textBrush,
            TextDecorations = item.IsCompleted ? TextDecorations.Strikethrough : null,
        };
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.Children.Add(icon);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var rowBorder = new Border
        {
            Child = grid,
            Background = Brushes.Transparent,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(4, 2, 4, 2),
            Margin = new Thickness(-4, 0, -4, 0),
            Cursor = new Cursor(StandardCursorType.Hand),
        };
        ToolTip.SetTip(rowBorder, Loc.T("点击定位到该任务的对话片段"));
        rowBorder.PointerEntered += (_, _) =>
        {
            rowBorder.Background = ThemeLookup.Brush("Surface2Brush");
            text.Foreground = ThemeLookup.Brush("TextBrush");
        };
        rowBorder.PointerExited += (_, _) =>
        {
            rowBorder.Background = Brushes.Transparent;
            text.Foreground = textBrush;
        };
        rowBorder.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                JumpRequested?.Invoke(item);
        };
        return rowBorder;
    }

    private void Toggle()
    {
        _expanded = !_expanded;
        Apply();
    }

    private void Apply()
    {
        _body.IsVisible = _expanded;
        _chevron.SetIcon(_expanded ? "IconChevronDown" : "IconChevronRight");
    }
}

/// <summary>
/// 顶部变更文件条(Qoder 式):折叠时一行「变更文件 ... x/y 已接受」,点开看每个文件的
/// 操作类型(A/M/D/R)、增删行数与审批结果;同文件多次操作合并为一条,无变更整条隐藏。
/// </summary>
internal sealed class AgentChangesPanel
{
    private readonly AgentIcon _chevron;
    private readonly TextBlock _title;
    private readonly TextBlock _count;
    private readonly Border _header;
    private readonly StackPanel _list;
    private readonly Border _body;
    private bool _expanded;

    public StackPanel Root { get; }

    public AgentChangesPanel()
    {
        _chevron = new AgentIcon("IconChevronRight", AgentUi.IconSmall).WithBrush("TextFaintBrush");
        _title = new TextBlock
        {
            Text = Loc.T("变更文件"),
            FontSize = AgentUi.MetaFont,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3, 0, 0, 0),
        };
        _count = new TextBlock
        {
            FontSize = AgentUi.MetaFont,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
        };

        var headGrid = new Grid();
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        headGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headGrid.Children.Add(_chevron);
        Grid.SetColumn(_title, 1);
        headGrid.Children.Add(_title);
        Grid.SetColumn(_count, 2);
        headGrid.Children.Add(_count);

        _header = new Border
        {
            Child = headGrid,
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Padding = new Thickness(0, 1, 0, 1),
        };
        _header.PointerReleased += (_, e) =>
        {
            if (e.InitialPressMouseButton == MouseButton.Left)
                Toggle();
        };
        _header.PointerEntered += (_, _) =>
        {
            _title.Foreground = ThemeLookup.Brush("TextDimBrush");
            _chevron.WithBrush("TextDimBrush");
        };
        _header.PointerExited += (_, _) =>
        {
            _title.Foreground = ThemeLookup.Brush("TextFaintBrush");
            _chevron.WithBrush("TextFaintBrush");
        };

        _list = new StackPanel();
        _body = new Border
        {
            Child = _list,
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            BorderThickness = new Thickness(2, 0, 0, 0),
            Padding = new Thickness(12, 2, 0, 2),
            Margin = new Thickness(0, 3, 0, 0),
        };

        Root = new StackPanel { IsVisible = false, Margin = new Thickness(0, 0, 0, 6) };
        Root.Children.Add(_header);
        Root.Children.Add(_body);
        Apply();
    }

    /// <summary>整表刷新;首次出现自动展开,用户收起后刷新不再强展开(autoExpand=false 用于主题/会话恢复)。</summary>
    public void Update(IReadOnlyList<FileChange> changes, bool autoExpand = true)
    {
        _list.Children.Clear();
        if (changes.Count == 0)
        {
            Root.IsVisible = false;
            _count.Text = "";
            return;
        }

        var accepted = 0;
        foreach (var change in changes)
        {
            if (change.IsAccepted)
                accepted++;
            _list.Children.Add(BuildRow(change));
        }

        _count.Text = Loc.T($"{accepted}/{changes.Count} 已接受");
        var wasVisible = Root.IsVisible;
        if (autoExpand && !wasVisible)
            _expanded = true;
        Apply();
        Root.IsVisible = true;
    }

    /// <summary>每行:文件图标与文件名(悬停看完整路径) · +增 -删 · A/M/D/R · 审批结果。</summary>
    private static Control BuildRow(FileChange change)
    {
        var icon = new AgentIcon("IconFile", AgentUi.IconInline)
            .WithBrush(change.IsAccepted ? "TextDimBrush" : change.IsDenied ? "DangerBrush" : "WarnBrush");
        icon.VerticalAlignment = VerticalAlignment.Center;
        ToolTip.SetTip(icon, change.Path);

        var name = new TextBlock
        {
            Text = FileChanges.FileNameOf(change.Path),
            FontSize = AgentUi.SecondaryFont,
            VerticalAlignment = VerticalAlignment.Center,
            Foreground = ThemeLookup.Brush(change.IsDenied ? "TextFaintBrush" : "TextBrush"),
            TextDecorations = change.IsDenied ? TextDecorations.Strikethrough : null,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(4, 0, 8, 0),
        };
        ToolTip.SetTip(name, change.Path);

        var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(icon);
        Grid.SetColumn(name, 1);
        row.Children.Add(name);

        var stats = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Spacing = 4,
        };
        if (change.Added > 0)
            stats.Children.Add(new TextBlock
            {
                Text = "+" + change.Added,
                FontSize = AgentUi.SmallFont,
                Foreground = ThemeLookup.Brush("OkBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        if (change.Removed > 0)
            stats.Children.Add(new TextBlock
            {
                Text = "-" + change.Removed,
                FontSize = AgentUi.SmallFont,
                Foreground = ThemeLookup.Brush("DangerBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            });
        stats.Children.Add(new TextBlock
        {
            Text = change.Kind,
            FontSize = AgentUi.SmallFont,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        });
        Grid.SetColumn(stats, 2);
        row.Children.Add(stats);

        var status = new TextBlock
        {
            Text = change.IsAccepted ? Loc.T("已接受") : change.IsDenied ? Loc.T("已拒绝") : Loc.T("失败"),
            FontSize = AgentUi.SmallFont,
            Foreground = ThemeLookup.Brush(change.IsAccepted ? "TextFaintBrush" : change.IsDenied ? "DangerBrush" : "WarnBrush"),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(status, 3);
        row.Children.Add(status);
        return row;
    }

    private void Toggle()
    {
        _expanded = !_expanded;
        Apply();
    }

    private void Apply()
    {
        _body.IsVisible = _expanded;
        _chevron.SetIcon(_expanded ? "IconChevronDown" : "IconChevronRight");
    }
}

/// <summary>
/// 一轮任务的操作时间线(Qoder 式):思考、工具调用、待办更新与压缩提示按发生顺序收进
/// 「已处理 N 个操作」,运行中展开、结束后收起;最终答复单独挂在折叠外下方。
/// </summary>
internal sealed class AgentTurnTimeline
{
    private readonly AgentFoldHeader _header;
    private readonly StackPanel _body;
    private readonly Border _bodyFrame;
    private int _ops;
    private bool _expanded;

    public StackPanel Root { get; }
    public StackPanel Body => _body;
    public int OperationCount => _ops;

    /// <summary>该时间线覆盖到的历史消息下标区间(含被同轮替换掉的旧待办卡下标),供任务点跳转展开定位。</summary>
    public int MinIndex { get; private set; } = int.MaxValue;
    public int MaxIndex { get; private set; } = int.MinValue;

    public AgentTurnTimeline(bool expanded)
    {
        _expanded = expanded;
        _header = new AgentFoldHeader(expanded);
        _header.Margin = new Thickness(0, 0, 0, 2);
        _header.Toggled += Toggle;

        _body = new StackPanel();
        _bodyFrame = new Border
        {
            Child = _body,
            BorderThickness = new Thickness(2, 0, 0, 0),
            BorderBrush = ThemeLookup.Brush("LineBrush"),
            Padding = new Thickness(12, 2, 0, 2),
            Margin = new Thickness(0, 0, 0, 4),
        };

        Root = new StackPanel { Margin = new Thickness(0, 0, 6, 4), IsVisible = false, Tag = this };
        Root.Children.Add(_header);
        Root.Children.Add(_bodyFrame);
        Apply();
        RenderHeader();
    }

    public void TrackIndex(int index)
    {
        if (index < MinIndex)
            MinIndex = index;
        if (index > MaxIndex)
            MaxIndex = index;
    }

    /// <summary>追加一项操作(思考卡/待办卡/提示等);纯容器(工具组外壳)传 ops=0。</summary>
    public void Add(Control child, int ops = 1)
    {
        if (child.Tag is int tagIndex)
            TrackIndex(tagIndex);
        _body.Children.Add(child);
        _ops += ops;
        Root.IsVisible = _ops > 0;
        RenderHeader();
    }

    /// <summary>工具组里每添一条调用记一个操作数。</summary>
    public void Count(int ops = 1)
    {
        _ops += ops;
        Root.IsVisible = _ops > 0;
        RenderHeader();
    }

    /// <summary>本轮结束:收起成一行;一件操作都没有就整块隐藏。</summary>
    public void Finish()
    {
        if (_ops <= 0)
        {
            Root.IsVisible = false;
            return;
        }
        _expanded = false;
        Apply();
        RenderHeader();
    }

    public void SetExpanded(bool expanded)
    {
        _expanded = expanded;
        Apply();
        RenderHeader();
    }

    internal static string HeaderFor(int ops) => Loc.T($"已处理 {ops} 个操作");

    private void Toggle()
    {
        _expanded = !_expanded;
        Apply();
        RenderHeader();
    }

    private void Apply()
    {
        _bodyFrame.IsVisible = _expanded;
        _header.Expanded = _expanded;
    }

    private void RenderHeader()
    {
        _header.Text = HeaderFor(_ops);
        _header.Expanded = _expanded;
    }
}

/// <summary>
/// 历史重画的轮次判定:哪条助手消息是最终答复,哪条用户消息是步数上限注入的伪系统提示。
/// 纯函数,单独钉测试。
/// </summary>
internal static class TimelineRules
{
    public static bool IsPseudoUser(ChatMessage message) =>
        message.Role == "user"
        && (message.Content?.StartsWith("[系统] ", StringComparison.Ordinal) == true
            || message.Content?.StartsWith("[System] ", StringComparison.Ordinal) == true);

    /// <summary>本轮最后一条带正文且不带工具调用的助手消息才是最终答复;后面同轮还有正文就不算。</summary>
    public static bool IsFinalAnswer(IReadOnlyList<ChatMessage> history, int index)
    {
        if (index < 0 || index >= history.Count)
            return false;
        var message = history[index];
        if (message.Role != "assistant" || message.ToolCalls is { Count: > 0 })
            return false;
        if (string.IsNullOrWhiteSpace(message.Content))
            return false;

        for (var i = index + 1; i < history.Count; i++)
        {
            var next = history[i];
            if (next.Role == "user" && !IsPseudoUser(next))
                break;
            if (next.Role == "assistant" && !string.IsNullOrWhiteSpace(next.Content))
                return false;
        }
        return true;
    }
}

/// <summary>
/// 流式增量的控件创建口径:累计内容里有非空白字符才建气泡/思考卡。
/// 模型纯调工具前常发 "\n\n" 之类的空白增量,建了屏上就是空白圆角框/空壳。
/// 纯函数,单独钉测试。
/// </summary>
internal static class LiveReplyGate
{
    public static bool ShouldCreate(string? accumulated) => !string.IsNullOrWhiteSpace(accumulated);
}

/// <summary>
/// 一轮流式回答的界面状态:思考进灰色折叠块,正文进左侧气泡,边收边追加。
/// 增量先入缓冲,50ms 批刷上屏 —— 长回答几千个碎片,逐片重排是 O(n²)。
/// </summary>
internal sealed class AgentLiveReply
{
    private readonly AgentPanel _panel;
    private readonly StringBuilder _text = new();
    private readonly StringBuilder _thinking = new();
    private readonly StringBuilder _pendingThink = new();
    private readonly StringBuilder _pendingText = new();
    private AgentThinkingCard? _thinkCard;
    private Border? _bubble;
    private TextBlock? _block;
    private DispatcherTimer? _flush;

    public AgentLiveReply(AgentPanel panel) => _panel = panel;

    public bool HasText => _text.Length > 0;
    public bool HasThinking => _thinking.Length > 0;
    public string Text => _text.ToString();
    public string? Thinking => _thinking.Length > 0 ? _thinking.ToString() : null;

    public void OnDelta(ChatDelta delta)
    {
        if (!string.IsNullOrEmpty(delta.Thinking))
        {
            _thinking.Append(delta.Thinking);
            if (_thinkCard is null)
            {
                // 纯空白增量不建卡:模型只调工具前常发 "\n\n",建了屏上就多一个空壳。
                if (LiveReplyGate.ShouldCreate(_thinking.ToString()))
                {
                    _thinkCard = new AgentThinkingCard("");
                    _panel.AddTimelineChild(_thinkCard.Root, 1);
                    _pendingThink.Append(_thinking.ToString());
                    EnsureFlush();
                }
            }
            else
            {
                _pendingThink.Append(delta.Thinking);
                EnsureFlush();
            }
        }

        if (!string.IsNullOrEmpty(delta.Text))
        {
            _text.Append(delta.Text);
            if (_bubble is null)
            {
                // 纯空白正文(工具调用前的换行)不建气泡,等真有字再建;
                // 否则流式阶段会在屏上留下空白圆角框(历史重画时本来就不画空白消息)。
                if (LiveReplyGate.ShouldCreate(_text.ToString()))
                {
                    _block = new TextBlock
                    {
                        TextWrapping = TextWrapping.Wrap,
                        FontSize = AgentUi.BodyFont,
                        LineHeight = AgentUi.BodyLineHeight,
                        Foreground = ThemeLookup.Brush("TextBrush"),
                        Text = _text.ToString(),
                    };
                    _bubble = _panel.AddBubbleCore(_block, mine: false);
                }
            }
            if (_bubble is not null)
            {
                _pendingText.Append(delta.Text);
                EnsureFlush();
            }
        }
    }

    private void EnsureFlush()
    {
        if (_flush is not null)
            return;
        _flush = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        _flush.Tick += (_, _) => Flush();
        _flush.Start();
    }

    private void Flush()
    {
        if (_pendingThink.Length == 0 && _pendingText.Length == 0)
            return;
        if (_pendingThink.Length > 0)
        {
            _thinkCard?.Append(_pendingThink.ToString());
            _pendingThink.Clear();
        }
        if (_pendingText.Length > 0)
        {
            if (_block is not null)
            {
                // 整段重赋要重排,但 50ms 一次远低于人眼可辨;换来的是不必碰 Inlines。
                _block.Text = _text.ToString();
            }
            _pendingText.Clear();
        }
        _panel.ScrollToEnd();
    }

    /// <summary>流结束:停批刷把剩余增量上屏,思考块收起。取消时也走这里,半截内容留在屏上。</summary>
    public void Complete()
    {
        _flush?.Stop();
        _flush = null;
        Flush();
        _thinkCard?.Collapse();

        // 取消或出错时正文就停在临时 TextBlock 上:换成可选中的文本框,半截回答也能复制。
        if (_bubble is not null && ReferenceEquals(_bubble.Child, _block) && _text.Length > 0)
            _bubble.Child = ViewText.Plain(_text.ToString(), AgentUi.BodyFont);
    }

    /// <summary>
    /// 整轮拿到后:正文换成轻量 Markdown 渲染(代码块/标题/列表)。
    /// 最终答复留在折叠外下方;带工具调用的中间回答收进操作时间线,也不挂动作行。
    /// allowFinal=false: 这条虽然不带工具调用但还会继续后续步骤(如待办收尾补催),
    /// 也按中间回答收进时间线,不占最终答复的位置。
    /// </summary>
    public void RenderFinal(ChatMessage reply, bool allowFinal = true)
    {
        if (string.IsNullOrWhiteSpace(reply.Content))
            return;

        var final = allowFinal && reply.ToolCalls is not { Count: > 0 };
        var content = AgentMarkdown.Render(reply.Content!);
        if (_bubble is not null)
        {
            _bubble.Child = content;
            if (!final)
                _panel.MoveBubbleIntoTimeline(_bubble);
        }
        else if (final)
        {
            _panel.AddMarkdownBubble(reply.Content!);
        }
        else
        {
            _bubble = _panel.AddTimelineBubble(content, 1);
        }

        if (final)
            _panel.AddMessageActions(reply, allowRegenerate: true);
        _panel.ScrollToEnd();
    }
}
