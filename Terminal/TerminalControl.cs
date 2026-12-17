using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TalosDesk.Terminal;

/// <summary>
/// 终端渲染与交互。
///
/// 自己画而不是塞一个 TextBox:终端需要按固定网格定位光标、逐格覆盖,
/// TextBox 的换行与光标模型对不上,硬套会在 shell 重绘提示符时串行。
///
/// 颜色:格子自带前景/背景色(来自 SGR),0 表示跟随主题。
/// 主题色由外部通过依赖属性注入,XAML 里从资源取,这里不写死色值。
/// </summary>
public sealed class TerminalControl : FrameworkElement
{
    private readonly VtScreen _screen;
    private readonly ImeComposition _ime;
    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _blinkTimer;
    private readonly Dictionary<uint, SolidColorBrush> _brushes = new(64);

    private Typeface _typeface;
    private Typeface _typefaceBold;
    private Typeface _typefaceItalic;
    private Typeface _typefaceBoldItalic;
    private double _fontSize = 13;
    private double _cellWidth = 8;
    private double _cellHeight = 17;
    private bool _dirty = true;
    private bool _metricsReady;

    // 一屏拆成「元素自身铺底 + 每行一个 DrawingVisual + 覆盖层」。
    // 输出洪水时只有真变了的那几行重画(比对见 RowRenderCache);光标闪烁更是一次文字都不用碰,
    // 只重画覆盖层。以前是一帧把上千个格子全部重新排版一遍,流量大时光排版就把 UI 线程占了。
    private readonly VisualCollection _visuals;
    private readonly DrawingVisual _overlay = new();
    private readonly List<DrawingVisual> _rowVisuals = new();
    private readonly RowRenderCache _rows = new();

    /// <summary>视口相对屏幕底部的回滚行数:0 = 跟随输出。</summary>
    private int _scrollOffset;

    /// <summary>查找串;null 表示没在查。</summary>
    private string? _query;
    private List<SearchHit> _hits = new();
    private int _hitIndex = -1;

    /// <summary>查找期间屏幕又变了:等下一帧再重算,不在输出洪水里逐批扫全屏。</summary>
    private bool _searchStale;

    private bool _blinkOn = true;
    private bool _hasSelection;
    private bool _dragging;
    private int _anchorRow;
    private int _anchorCol;
    private int _focusRow;
    private int _focusCol;

    /// <summary>Ctrl+悬停压着的链接(绝对行 + 列区间),画下划线用;-1 表示没压着。</summary>
    private int _hoverLinkRow = -1;
    private int _hoverLinkStart;
    private int _hoverLinkEnd;

    /// <summary>用户按键产生的输入(已转成终端序列,如 "\r"、"\x1b[A")。</summary>
    public event Action<string>? Input;

    /// <summary>可用网格变了,上层据此调 ConPTY 的 resize。</summary>
    public event Action<int, int>? GridResized;

    /// <summary>用户按了 Ctrl+F。查找条长什么样、画在哪由宿主决定,这里只报一声。</summary>
    public event Action? SearchRequested;

    /// <summary>用户 Ctrl+滚轮改了字号。宿主据此存偏好,新会话/重启后仍是这个字号。</summary>
    public event Action<double>? FontSizeZoomed;

    public TerminalControl()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;
        Cursor = Cursors.IBeam;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        TextOptions.SetTextRenderingMode(this, TextRenderingMode.ClearType);

        _typeface = BuildTypeface(MonoFont);
        _typefaceBold = BuildTypeface(MonoFont, FontWeights.Bold);
        _typefaceItalic = BuildTypeface(MonoFont, style: FontStyles.Italic);
        _typefaceBoldItalic = BuildTypeface(MonoFont, FontWeights.Bold, FontStyles.Italic);
        _screen = new VtScreen(80, 24);

        // 自绘控件拿不到 WPF 的组字,IME 由我们自己接(见 ImeComposition)。
        // 挂载要等控件连上窗口句柄,Loaded 是最早的稳妥点。
        _ime = new ImeComposition(this);
        Loaded += (_, _) => _ime.Attach();

        // 对端查询(CPR/DA/颜色/DECRQSS)的应答直接上线:vim 启动会连发一串,
        // 不应答它的真彩/光标形状探测只能干等超时,表现出来就是「进 vim 卡一下」。
        _screen.Reply += seq => Input?.Invoke(seq);

        // 覆盖层永远在最上;行视觉插在它前面,见 EnsureRowVisuals。
        _visuals = new VisualCollection(this) { _overlay };

        // 高频重绘会让 CPU 打满:合并到 ~25fps,人眼已经看不出卡顿。
        _renderTimer = new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _renderTimer.Tick += (_, _) =>
        {
            // 重算跟着渲染节拍走:输出再密,一帧最多扫一遍整屏。
            if (_searchStale)
            {
                _searchStale = false;
                RecomputeHits(keepRow: CurrentHitRow);
            }
            if (!_dirty)
                return;
            _dirty = false;
            RenderFrame();
        };
        _renderTimer.Start();

        // 光标闪烁与重绘分开计时:闪烁不该触发整屏重画。
        _blinkTimer = new DispatcherTimer(DispatcherPriority.Input)
        {
            Interval = TimeSpan.FromMilliseconds(530),
        };
        _blinkTimer.Tick += (_, _) =>
        {
            if (!IsKeyboardFocusWithin || _scrollOffset != 0)
            {
                _blinkOn = true;
                return;
            }
            _blinkOn = !_blinkOn;
            _dirty = true;
        };
        _blinkTimer.Start();
    }

    public (int Cols, int Rows) GridSize => (_screen.Cols, _screen.Rows);

    /// <summary>可打印文本钩子(会话日志录制用),VtScreen 原样转发。</summary>
    public event Action<string>? TextWritten
    {
        add => _screen.TextWritten += value;
        remove => _screen.TextWritten -= value;
    }

    /// <summary>
    /// shell 报了当前目录(OSC 7),VtScreen 原样转发。没人订阅就没有任何开销。
    /// 触发在 UI 线程上(输出是经 Dispatcher 上屏的)。
    /// </summary>
    public event Action<string>? WorkingDirectory
    {
        add => _screen.WorkingDirectory += value;
        remove => _screen.WorkingDirectory -= value;
    }

    protected override int VisualChildrenCount => _visuals.Count;

    protected override Visual GetVisualChild(int index) => _visuals[index];

    public void Feed(byte[] data)
    {
        var before = _screen.HistoryCount;
        _screen.Feed(data);

        // 用户正往回翻时,新输出不应该把视口推走:历史增长多少就补多少偏移。
        var added = _screen.HistoryCount - before;
        if (added > 0 && _scrollOffset > 0)
            _scrollOffset = Math.Min(_scrollOffset + added, _screen.HistoryCount);

        _searchStale = _query is not null;
        _dirty = true;
    }

    public void Reset()
    {
        _screen.Reset();
        _scrollOffset = 0;
        _hasSelection = false;
        _dragging = false;
        _searchStale = _query is not null;
        _dirty = true;
    }

    /// <summary>取屏幕最后几行的纯文本。给智能体看输出,行尾空白已裁掉。</summary>
    public string GetText(int lines)
    {
        var count = Math.Clamp(lines, 1, _screen.Rows);
        var sb = new StringBuilder();
        for (var i = _screen.Rows - count; i < _screen.Rows; i++)
            sb.AppendLine(_screen.RowText(_screen.HistoryCount + i));
        return sb.ToString().TrimEnd();
    }

    // ---- 依赖属性:颜色与字体从主题注入 ----

    public static readonly DependencyProperty BackgroundProperty =
        DependencyProperty.Register(nameof(Background), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender, OnPaletteChanged));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(Brushes.WhiteSmoke, FrameworkPropertyMetadataOptions.AffectsRender, OnPaletteChanged));

    public static readonly DependencyProperty CursorBrushProperty =
        DependencyProperty.Register(nameof(CursorBrush), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(Brushes.DodgerBlue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty SelectionBrushProperty =
        DependencyProperty.Register(nameof(SelectionBrush), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(0x40, 0x5B, 0x8C, 0xFF)),
                FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>查找命中的底色;当前那一处另用 ActiveSearchHitBrush,翻的时候才看得出走到哪了。</summary>
    public static readonly DependencyProperty SearchHitBrushProperty =
        DependencyProperty.Register(nameof(SearchHitBrush), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(0x46, 0xE8, 0xB3, 0x39)),
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ActiveSearchHitBrushProperty =
        DependencyProperty.Register(nameof(ActiveSearchHitBrush), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromArgb(0xB8, 0xE8, 0xA8, 0x1F)),
                FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MonoFontProperty =
        DependencyProperty.Register(nameof(MonoFont), typeof(FontFamily), typeof(TerminalControl),
            new FrameworkPropertyMetadata(new FontFamily("Cascadia Mono, Consolas, Courier New"),
                FrameworkPropertyMetadataOptions.AffectsRender, OnFontChanged));

    public Brush Background
    {
        get => (Brush)GetValue(BackgroundProperty);
        set => SetValue(BackgroundProperty, value);
    }

    public Brush Foreground
    {
        get => (Brush)GetValue(ForegroundProperty);
        set => SetValue(ForegroundProperty, value);
    }

    public Brush CursorBrush
    {
        get => (Brush)GetValue(CursorBrushProperty);
        set => SetValue(CursorBrushProperty, value);
    }

    public Brush SelectionBrush
    {
        get => (Brush)GetValue(SelectionBrushProperty);
        set => SetValue(SelectionBrushProperty, value);
    }

    public Brush SearchHitBrush
    {
        get => (Brush)GetValue(SearchHitBrushProperty);
        set => SetValue(SearchHitBrushProperty, value);
    }

    public Brush ActiveSearchHitBrush
    {
        get => (Brush)GetValue(ActiveSearchHitBrushProperty);
        set => SetValue(ActiveSearchHitBrushProperty, value);
    }

    public FontFamily MonoFont
    {
        get => (FontFamily)GetValue(MonoFontProperty);
        set => SetValue(MonoFontProperty, value);
    }

    public double TerminalFontSize
    {
        get => _fontSize;
        set
        {
        if (value <= 0 || Math.Abs(value - _fontSize) < 0.01)
                return;
            _fontSize = value;
            _metricsReady = false;
            UpdateGrid();
            InvalidateAllRows();
        }
    }

    private static void OnFontChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TerminalControl term)
            return;
        term._typeface = BuildTypeface(term.MonoFont);
        term._typefaceBold = BuildTypeface(term.MonoFont, FontWeights.Bold);
        term._typefaceItalic = BuildTypeface(term.MonoFont, style: FontStyles.Italic);
        term._typefaceBoldItalic = BuildTypeface(term.MonoFont, FontWeights.Bold, FontStyles.Italic);
        term._metricsReady = false;
        term.UpdateGrid();
        term.InvalidateAllRows();
    }

    /// <summary>字号、字体、主题色变了:已经画出去的行全部作废,下一帧整屏重画。</summary>
    private void InvalidateAllRows()
    {
        _rows.InvalidateAll();
        _dirty = true;
    }

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        // 主题色是从 XAML 注入的依赖属性。以前靠 AffectsRender 触发 OnRender 整屏重画,
        // 现在重画由渲染节拍驱动:这里不作废缓存,换主题就要等到下一次有输出才生效。
        if (e.Property == BackgroundProperty || e.Property == ForegroundProperty
            || e.Property == CursorBrushProperty || e.Property == SelectionBrushProperty
            || e.Property == SearchHitBrushProperty || e.Property == ActiveSearchHitBrushProperty)
        {
            InvalidateAllRows();
        }
    }

    private static Typeface BuildTypeface(FontFamily family,
        FontWeight? weight = null, FontStyle? style = null) =>
        new(family, style ?? FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal);

    /// <summary>
    /// 16 色的 ANSI 调色板(下标 → RGB)。
    ///
    /// 主题换了,这套色也要跟着换 —— 否则 ANSI 的白色画在浅色背景上就看不见了。
    /// 存的是**下标**,渲染时才去调色板取值,所以换主题不需要重跑 ANSI 解析。
    /// </summary>
    private uint[] _ansiPalette = BuildDefaultAnsiPalette();

    /// <summary>深色主题下的默认 16 色。</summary>
    public static uint[] BuildDefaultAnsiPalette() => new uint[]
    {
        0x1C1F26, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xD7DAE0,
        0x5C6370, 0xFF7B86, 0xB5E890, 0xFFD68A, 0x7CC4FF, 0xDDA0F0, 0x6FD6E0, 0xFFFFFF,
    };

    /// <summary>浅色主题下的 16 色。</summary>
    public static uint[] BuildLightAnsiPalette() => new uint[]
    {
        0x2E3338, 0xC0392B, 0x4E8C3A, 0x9A6D0A, 0x2C5FB8, 0x8E44AD, 0x177A78, 0x4A5158,
        0x6B7280, 0xD64541, 0x5FA34B, 0xB07C12, 0x3A72D0, 0x9B59B6, 0x1F8C88, 0x1E2226,
    };

    /// <summary>高对比主题下的 16 色。</summary>
    public static uint[] BuildContrastAnsiPalette() => new uint[]
    {
        0x000000, 0xFF5F5F, 0x00FF9C, 0xFFD700, 0x00D7FF, 0xFF9CFF, 0x00FFD7, 0xFFFFFF,
        0x808080, 0xFF8080, 0x80FFBC, 0xFFE680, 0x80E6FF, 0xFFC6FF, 0x80FFE6, 0xFFFFFF,
    };

    /// <summary>换成另一套 ANSI 调色板,并让整屏重画。</summary>
    public void SetAnsiPalette(ReadOnlySpan<uint> palette)
    {
        if (palette.Length < 16)
            return;

        _ansiPalette = palette[..16].ToArray();
        InvalidateAllRows();
    }

    /// <summary>
    /// 把格子里的颜色值翻成实际 RGB。
    ///
    /// 带 ANSI 标记的是调色板下标,要去当前调色板取;其余是真彩,直接用。
    /// </summary>
    private Color ResolveColor(uint value)
    {
        if (value == 0)
            return Colors.Transparent;

        if (VtScreen.IsAnsiColor(value))
        {
            var index = VtScreen.AnsiIndex(value);
            return ColorOf(index < _ansiPalette.Length ? _ansiPalette[index] : 0);
        }

        return ColorOf(value);
    }

    /// <summary>
    /// 主题变了:重画一遍。
    ///
    /// 颜色是用 <c>DynamicResource</c> 注入的,资源换了之后依赖属性会自动更新,
    /// 但**已经画进行缓存的像素不会自动重画** —— 所以这里显式作废一次。
    /// </summary>
    public void RefreshTheme() => InvalidateAllRows();

    private Color ThemeForeground =>
        (Foreground as SolidColorBrush)?.Color ?? Colors.Gainsboro;

    private Color ThemeBackground =>
        (Background as SolidColorBrush)?.Color ?? Colors.Black;

    private static Color ColorOf(uint rgb) =>
        Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);

    /// <summary>同色画刷缓存:一屏上千个格子,不能每格都 new 一个画刷。</summary>
    private SolidColorBrush BrushOf(Color color)
    {
        var key = (uint)((color.R << 16) | (color.G << 8) | color.B);
        if (_brushes.TryGetValue(key, out var brush) && brush.Color == color)
            return brush;

        brush = new SolidColorBrush(color);
        brush.Freeze();
        _brushes[key] = brush;
        return brush;
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
    {
        base.OnRenderSizeChanged(sizeInfo);

        // 底色是按 RenderSize 铺的:尺寸一变就得让元素自己重画一遍,否则多出来的那块会空着。
        InvalidateVisual();
        UpdateGrid();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);

        // 格子的像素尺寸重新量,已经画出去的每一行都作废。
        _metricsReady = false;
        InvalidateAllRows();
    }

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        _blinkOn = true;
        _dirty = true;
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _dirty = true;
    }

    private void EnsureMetrics(double dpi)
    {
        if (_metricsReady)
            return;
        var probe = new FormattedText("M", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            _typeface, _fontSize, Brushes.White, dpi);
        _cellWidth = Math.Max(4, probe.WidthIncludingTrailingWhitespace);
        _cellHeight = Math.Max(10, probe.Height * 1.04);
        _metricsReady = true;
    }

    private void UpdateGrid()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;

        EnsureMetrics(VisualTreeHelper.GetDpi(this).PixelsPerDip);

        var cols = Math.Max(20, (int)Math.Floor(ActualWidth / _cellWidth));
        var rows = Math.Max(5, (int)Math.Floor(ActualHeight / _cellHeight));
        if (cols == _screen.Cols && rows == _screen.Rows)
            return;

        _screen.Resize(cols, rows);

        // 行列都变了,行视觉与比对表跟着重排,下一帧整屏重画。
        InvalidateAllRows();

        GridResized?.Invoke(cols, rows);
    }

    // ---- 绘制 ----

    /// <summary>
    /// 底色画在元素自己身上而不是单独一个视觉:FrameworkElement 只有画了东西的地方才吃鼠标事件,
    /// 全靠子视觉的话,网格右边和下面那块空白会变成点击穿透。
    /// </summary>
    protected override void OnRender(DrawingContext dc) =>
        dc.DrawRectangle(Background, null, new Rect(RenderSize));

    /// <summary>
    /// 画一帧。行内容交给 <see cref="RowRenderCache"/> 比,没变的行不碰;
    /// 选区、查找高亮、回滚条、光标每帧重画 —— 加起来就几个矩形。
    /// </summary>
    private void RenderFrame()
    {
        if (ActualWidth <= 0 || ActualHeight <= 0)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        EnsureMetrics(dpi);

        if (_scrollOffset > _screen.HistoryCount)
            _scrollOffset = _screen.HistoryCount;

        EnsureRowVisuals();

        var top = _screen.HistoryCount - _scrollOffset;
        var cols = _screen.Cols;
        var rows = _screen.Rows;
        var defFg = ThemeForeground;
        var defBg = ThemeBackground;

        for (var y = 0; y < rows; y++)
        {
            var absolute = top + y;
            var row = _screen.RowAt(absolute);
            if (!_rows.NeedsRender(y, absolute, row))
                continue;

            using (var dc = _rowVisuals[y].RenderOpen())
            {
                // 行视觉自己铺不透明底色:文字用 ClearType 画,底下必须是实色,
                // 不能指望下面那层背景透过独立视觉合成过来。
                dc.DrawRectangle(Background, null,
                    new Rect(0, y * _cellHeight, Math.Max(ActualWidth, cols * _cellWidth), _cellHeight));
                DrawCells(dc, row, y, dpi, defFg, defBg);
            }

            _rows.Store(y, absolute, row);
        }

        using (var dc = _overlay.RenderOpen())
        {
            DrawSelection(dc, top, cols, rows);
            DrawSearchHits(dc, top, rows);
            DrawHoverLink(dc, top, rows);

            // 回滚指示条:贴在右边缘,半透明,不去挤网格列数。
            if (_screen.HistoryCount > 0)
                DrawScrollIndicator(dc, top);

            DrawCursor(dc);
        }
    }

    /// <summary>行数变了就补齐/拆掉行视觉:行视觉必须与网格行一一对应。</summary>
    private void EnsureRowVisuals()
    {
        var rows = _screen.Rows;

        while (_rowVisuals.Count > rows)
        {
            _visuals.Remove(_rowVisuals[^1]);
            _rowVisuals.RemoveAt(_rowVisuals.Count - 1);
        }

        while (_rowVisuals.Count < rows)
        {
            var visual = new DrawingVisual();
            RenderOptions.SetClearTypeHint(visual, ClearTypeHint.Enabled);
            // 插在覆盖层之前,保证选区与光标永远压在文字上面。
            _visuals.Insert(_visuals.Count - 1, visual);
            _rowVisuals.Add(visual);
        }

        _rows.Resize(rows);
    }

    private void DrawCells(DrawingContext dc, ReadOnlySpan<Cell> row, int screenRow,
        double dpi, Color defFg, Color defBg)
    {
        var cols = _screen.Cols;
        var top = screenRow * _cellHeight;

        // 背景先铺:同色相邻格合成一条矩形。
        var runStart = -1;
        var runColor = default(Color);
        for (var x = 0; x < cols; x++)
        {
            var cell = x < row.Length ? row[x] : Cell.Blank;
            var has = cell.Inverse || cell.Bg != 0;
            var color = ColorsOf(cell, defFg, defBg).Bg;
            if (has && color == defBg)
                has = false;

            if (has && runStart >= 0 && color == runColor)
                continue;

            if (runStart >= 0)
            {
                dc.DrawRectangle(BrushOf(runColor), null,
                    new Rect(runStart * _cellWidth, top, (x - runStart) * _cellWidth, _cellHeight));
                runStart = -1;
            }

            if (has)
            {
                runStart = x;
                runColor = color;
            }
        }

        if (runStart >= 0)
        {
            dc.DrawRectangle(BrushOf(runColor), null,
                new Rect(runStart * _cellWidth, top, (cols - runStart) * _cellWidth, _cellHeight));
        }

        // 再画字:同色、同字形(粗/斜)的连续段拼成一个 FormattedText,宽字符单独画。
        var sb = new StringBuilder(96);
        var textStart = 0;
        var textColor = defFg;
        var textFace = _typeface;
        var pending = false;
        var hasDecoration = false;

        void Flush(int endX)
        {
            if (pending && sb.Length > 0)
            {
                var ft = new FormattedText(sb.ToString(), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, textFace, _fontSize, BrushOf(textColor), dpi);
                dc.DrawText(ft, new Point(textStart * _cellWidth, top));
            }
            sb.Clear();
            pending = false;
        }

        for (var x = 0; x < cols; x++)
        {
            var cell = x < row.Length ? row[x] : Cell.Blank;
            if (cell.IsContinuation)
                continue;

            // 下划线/删除线不参与字形分段,整行扫完统一补画。
            if ((cell.Flags & (CellFlags.Underline | CellFlags.Strike)) != 0)
                hasDecoration = true;

            if (cell.Ch == ' ')
            {
                Flush(x);
                continue;
            }

            var color = ColorsOf(cell, defFg, defBg).Fg;
            var face = TypefaceFor(cell.Flags);

            var wide = x + 1 < row.Length && row[x + 1].IsContinuation;
            if (wide)
            {
                // 中日韩字符在等宽字体里的实际宽度不一定正好两格,单独定位更稳。
                Flush(x);
                var glyph = new FormattedText(cell.Ch.ToString(), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, face, _fontSize, BrushOf(color), dpi);

                // 兜底字体给的汉字可能比两格宽:照原样画会压到右边那一格上,
                // 整行看起来就是「字挤在一起」。超宽就按比例压回两格里。
                var slot = 2 * _cellWidth;
                if (glyph.Width > slot && slot > 0)
                {
                    var scale = slot / glyph.Width;
                    dc.PushTransform(new ScaleTransform(scale, scale, x * _cellWidth, top));
                    dc.DrawText(glyph, new Point(x * _cellWidth, top));
                    dc.Pop();
                }
                else
                {
                    dc.DrawText(glyph, new Point(x * _cellWidth, top));
                }

                continue;
            }

            if (pending && (color != textColor || !ReferenceEquals(face, textFace)))
                Flush(x);

            if (!pending)
            {
                pending = true;
                textColor = color;
                textFace = face;
                textStart = x;
            }

            sb.Append(cell.Ch);
        }

        Flush(cols);

        if (hasDecoration)
            DrawDecorations(dc, row, top, cols, defFg, defBg);
    }

    /// <summary>按粗/斜选字形。粗体同时还有「8 色提亮」的颜色含义,在 <see cref="ColorsOf"/> 里叠加。</summary>
    private Typeface TypefaceFor(CellFlags flags)
    {
        var bold = (flags & CellFlags.Bold) != 0;
        var italic = (flags & CellFlags.Italic) != 0;
        if (bold)
            return italic ? _typefaceBoldItalic : _typefaceBold;
        return italic ? _typefaceItalic : _typeface;
    }

    /// <summary>
    /// 算出一格最终的前景/背景。
    ///
    /// 顺序有讲究:先解调色板色(粗体把 0-7 提亮成 8-15),再叠暗色/隐藏,
    /// 最后才做反显 —— 反显是「交换结果」,不是改颜色本身。
    /// </summary>
    private (Color Fg, Color Bg) ColorsOf(in Cell cell, Color defFg, Color defBg)
    {
        var fg = cell.Fg == 0 ? defFg : ResolveColor(cell.Fg);
        var bg = cell.Bg == 0 ? defBg : ResolveColor(cell.Bg);

        // 传统终端约定:粗体把 8 基础色提亮一档。只对调色板下标生效,
        // 256 色与真彩已经是精确色,不该再动。
        if (cell.Fg != 0 && VtScreen.IsAnsiColor(cell.Fg)
            && (cell.Flags & CellFlags.Bold) != 0)
        {
            var index = VtScreen.AnsiIndex(cell.Fg);
            if (index < 8)
                fg = ColorOf(_ansiPalette[index + 8]);
        }

        if ((cell.Flags & CellFlags.Dim) != 0)
            fg = Blend(fg, bg, 0.45);
        if ((cell.Flags & CellFlags.Conceal) != 0)
            fg = bg;

        return cell.Inverse ? (bg, fg) : (fg, bg);
    }

    /// <summary>把前景往背景上退一点,做到 dim(2)的效果。</summary>
    private static Color Blend(Color from, Color to, double amount) => Color.FromRgb(
        (byte)(from.R + (to.R - from.R) * amount),
        (byte)(from.G + (to.G - from.G) * amount),
        (byte)(from.B + (to.B - from.B) * amount));

    /// <summary>
    /// 补画下划线与删除线。
    ///
    /// 不参与字形分段:字距已经被网格钉死,这里只把「连续同属性」合并成线段,
    /// 免得一行几十个格子各画一条线。
    /// </summary>
    private void DrawDecorations(DrawingContext dc, ReadOnlySpan<Cell> row, double top,
        int cols, Color defFg, Color defBg)
    {
        var start = -1;
        var runFlags = CellFlags.None;
        var runColor = defFg;

        for (var x = 0; x < cols; x++)
        {
            var cell = x < row.Length ? row[x] : Cell.Blank;
            var flags = cell.Flags & (CellFlags.Underline | CellFlags.Strike);
            var color = flags == CellFlags.None ? default : ColorsOf(cell, defFg, defBg).Fg;

            if (start >= 0 && (flags != runFlags || color != runColor))
            {
                DrawDecorationRun(dc, start, x, top, runFlags, runColor);
                start = -1;
            }

            if (flags != CellFlags.None && start < 0)
            {
                start = x;
                runFlags = flags;
                runColor = color;
            }
        }

        if (start >= 0)
            DrawDecorationRun(dc, start, cols, top, runFlags, runColor);
    }

    private void DrawDecorationRun(DrawingContext dc, int from, int to, double top,
        CellFlags flags, Color color)
    {
        var pen = new Pen(BrushOf(color), 1);
        var x0 = from * _cellWidth;
        var x1 = to * _cellWidth;

        if ((flags & CellFlags.Underline) != 0)
        {
            var y = Math.Round(top + _cellHeight - 2) + 0.5;
            dc.DrawLine(pen, new Point(x0, y), new Point(x1, y));
        }

        if ((flags & CellFlags.Strike) != 0)
        {
            var y = Math.Round(top + _cellHeight * 0.55) + 0.5;
            dc.DrawLine(pen, new Point(x0, y), new Point(x1, y));
        }
    }

    private void DrawSelection(DrawingContext dc, int top, int cols, int rows)
    {
        if (!_hasSelection)
            return;

        NormalizeSelection(out var startRow, out var startCol, out var endRow, out var endCol);

        for (var y = 0; y < rows; y++)
        {
            var absolute = top + y;
            if (absolute < startRow || absolute > endRow)
                continue;

            var from = absolute == startRow ? startCol : 0;
            var to = absolute == endRow ? Math.Min(endCol, cols - 1) : cols - 1;
            if (to < from)
                continue;

            dc.DrawRectangle(SelectionBrush, null, new Rect(
                from * _cellWidth, y * _cellHeight,
                (to - from + 1) * _cellWidth, _cellHeight));
        }
    }

    private void DrawScrollIndicator(DrawingContext dc, int top)
    {
        var total = _screen.TotalRows;
        if (total <= _screen.Rows || ActualHeight <= 0)
            return;

        var (thumbHeight, y) = ScrollThumbGeometry(ActualHeight, _screen.Rows, total, top);

        var color = ThemeForeground;
        var brush = new SolidColorBrush(Color.FromArgb(0x30, color.R, color.G, color.B));
        brush.Freeze();
        dc.DrawRoundedRectangle(brush, null,
            new Rect(ActualWidth - 3.5, y, 3, thumbHeight), 1.5, 1.5);
    }

    /// <summary>
    /// 滚动滑块的几何:滑块高度与位置。
    ///
    /// 【★ 轨道比最小滑块还短时不能硬套 24px】
    /// 窗格被压得很矮(分屏/拖窗口)时轨道不足 24px,
    /// 滑块比轨道还长 → 可滑动距离是负数 → Math.Clamp 上限小于下限直接抛异常,
    /// 渲染定时器里一抛就是全局崩溃。所以滑块先收进轨道内,距离保底 0。
    /// </summary>
    internal static (double ThumbHeight, double Y) ScrollThumbGeometry(double trackHeight, int rows, int total, int top)
    {
        var thumbHeight = Math.Min(Math.Max(24.0, trackHeight * rows / total), trackHeight);
        var travel = Math.Max(0, trackHeight - thumbHeight);
        var ratio = total <= rows ? 0.0 : (double)top / (total - rows);
        return (thumbHeight, Math.Clamp(ratio * travel, 0, travel));
    }

    /// <summary>Ctrl+悬停的链接画一条下划线:光有手型光标还不够,得看得出压着的是哪一段。</summary>
    private void DrawHoverLink(DrawingContext dc, int top, int rows)
    {
        if (_hoverLinkRow < 0)
            return;

        // Ctrl 松手就收掉下划线(重绘由闪烁/输出节拍带起来,延迟不超过一帧)。
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0)
        {
            _hoverLinkRow = -1;
            return;
        }

        var y = _hoverLinkRow - top;
        if (y < 0 || y >= rows)
            return;

        var baseline = (y + 1) * _cellHeight - 1.5;
        dc.DrawLine(new Pen(Foreground, 1),
            new Point(_hoverLinkStart * _cellWidth, baseline),
            new Point((_hoverLinkEnd + 1) * _cellWidth, baseline));
    }

    private void DrawCursor(DrawingContext dc)
    {
        // 往回翻的时候不显示光标,否则会以为光标停在了历史里。
        // ?25l 藏光标(vim/less 全屏时)也不画 —— 真光标叠在 TUI 界面上很碍眼。
        if (_scrollOffset != 0 || !IsKeyboardFocusWithin || !_screen.CursorVisible)
            return;

        var cx = _screen.CursorX * _cellWidth;
        var cy = _screen.CursorY * _cellHeight;

        // DECSCUSR:1/2 块、3/4 下划线、5/6 竖条;奇数闪偶数常亮。
        // vim 切插入模式会把光标改成竖条,全画成块就看不出模式了。
        var rect = _screen.CursorShape switch
        {
            3 or 4 => new Rect(cx, cy + _cellHeight - 3, _cellWidth, 2),
            5 or 6 => new Rect(cx, cy, 2, Math.Max(2, _cellHeight - 1)),
            _ => new Rect(cx, cy, _cellWidth, Math.Max(2, _cellHeight - 1)),
        };

        if (_blinkOn || _screen.CursorShape is 2 or 4 or 6)
            dc.DrawRectangle(CursorBrush, null, rect);
        else
            dc.DrawRectangle(null, new Pen(CursorBrush, 1), rect);
    }

    /// <summary>主题色同步进 VtScreen:OSC 10/11 颜色查询要答当前真在用的前/背景色。</summary>
    private static void OnPaletteChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TerminalControl control || e.NewValue is not SolidColorBrush brush)
            return;

        var c = brush.Color;
        var rgb = ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
        if (e.Property == BackgroundProperty)
            control._screen.DefaultBackground = rgb;
        else if (e.Property == ForegroundProperty)
            control._screen.DefaultForeground = rgb;
    }

    /// <summary>选中区域的纯文本,没选中时是空串。</summary>
    public string GetSelectedText() => SelectedText();

    // ---- 查找 ----

    private int CurrentHitRow => _hitIndex >= 0 && _hitIndex < _hits.Count ? _hits[_hitIndex].Row : -1;

    /// <summary>
    /// 换一个查找串,重扫一遍并跳到第一处。返回 (命中序号, 总数),序号从 0 起;没命中时是 (-1, 0)。
    /// </summary>
    public (int Index, int Total) Search(string? query)
    {
        _query = string.IsNullOrEmpty(query) ? null : query;
        _searchStale = false;
        RecomputeHits(keepRow: -1);

        if (_hits.Count == 0)
            return (-1, 0);

        _hitIndex = 0;
        ScrollToHit(_hits[0]);
        _dirty = true;
        return (0, _hits.Count);
    }

    /// <summary>在命中之间翻:delta 为 +1 下一个、-1 上一个,过头绕回另一端。</summary>
    public (int Index, int Total) StepSearch(int delta)
    {
        if (_searchStale)
        {
            _searchStale = false;
            RecomputeHits(keepRow: CurrentHitRow);
        }

        if (_hits.Count == 0)
            return (-1, 0);

        _hitIndex = ((_hitIndex + delta) % _hits.Count + _hits.Count) % _hits.Count;
        ScrollToHit(_hits[_hitIndex]);
        _dirty = true;
        return (_hitIndex, _hits.Count);
    }

    /// <summary>收起查找:高亮跟着一起去掉,查找串也算作废。</summary>
    public void ClearSearch()
    {
        _query = null;
        _searchStale = false;
        _hits = new List<SearchHit>();
        _hitIndex = -1;
        _dirty = true;
    }

    private void RecomputeHits(int keepRow)
    {
        if (_query is null)
        {
            _hits = new List<SearchHit>();
            _hitIndex = -1;
            _dirty = true;
            return;
        }

        _hits = TerminalSearch.Find(_screen, _query);
        _hitIndex = _hits.Count == 0 ? -1 : 0;

        // 屏幕还在往下刷的时候,尽量停在原来那一行附近,别让高亮自己满屏跑。
        if (keepRow >= 0)
        {
            for (var i = 0; i < _hits.Count; i++)
            {
                if (_hits[i].Row < keepRow)
                    continue;
                _hitIndex = i;
                break;
            }
        }

        _dirty = true;
    }

    /// <summary>把命中行摆到视口靠上三分之一,上下文都留得下。</summary>
    private void ScrollToHit(SearchHit hit)
    {
        var desiredTop = Math.Clamp(hit.Row - _screen.Rows / 3, 0, _screen.HistoryCount);
        _scrollOffset = Math.Clamp(_screen.HistoryCount - desiredTop, 0, _screen.HistoryCount);
    }

    private void DrawSearchHits(DrawingContext dc, int top, int rows)
    {
        if (_hits.Count == 0)
            return;

        var cols = _screen.Cols;
        for (var i = 0; i < _hits.Count; i++)
        {
            var hit = _hits[i];
            var y = hit.Row - top;
            // 命中按行升序排列,越过视口底部后面就都不用看了。
            if (y >= rows)
                break;
            if (y < 0)
                continue;

            var from = Math.Clamp(hit.StartCol, 0, cols - 1);
            var to = Math.Clamp(hit.EndCol, from, cols - 1);
            dc.DrawRectangle(i == _hitIndex ? ActiveSearchHitBrush : SearchHitBrush, null,
                new Rect(from * _cellWidth, y * _cellHeight, (to - from + 1) * _cellWidth, _cellHeight));
        }
    }

    // ---- 选区 ----

    private void NormalizeSelection(out int startRow, out int startCol, out int endRow, out int endCol)
    {
        var forward = _anchorRow < _focusRow
                      || (_anchorRow == _focusRow && _anchorCol <= _focusCol);
        if (forward)
        {
            startRow = _anchorRow;
            startCol = _anchorCol;
            endRow = _focusRow;
            endCol = _focusCol;
        }
        else
        {
            startRow = _focusRow;
            startCol = _focusCol;
            endRow = _anchorRow;
            endCol = _anchorCol;
        }
    }

    private (int Row, int Col) PointToCell(Point p)
    {
        var cols = _screen.Cols;
        var rows = _screen.Rows;
        var col = Math.Clamp((int)(p.X / _cellWidth), 0, cols - 1);
        var row = Math.Clamp((int)(p.Y / _cellHeight), 0, rows - 1);
        return (_screen.HistoryCount - _scrollOffset + row, col);
    }

    // ---- 鼠标上报(xterm 协议)----
    //
    // 对端开了 ?1000/?1002/?1003 之后鼠标归对端应用(vim 点哪摆哪、less 点击、
    // mc 拖拽);Shift 按住时让位给本地选区,这是各家终端的通行约定。
    private int _mouseButtons; // 位 0 左 1 右 2 中
    private int _lastMouseCol = -1;
    private int _lastMouseRow = -1;

    private bool MouseReporting => _screen.MouseClicks || _screen.MouseDrag || _screen.MouseAnyMove;

    private bool MouseHeldByApp => MouseReporting && (Keyboard.Modifiers & ModifierKeys.Shift) == 0;

    /// <summary>屏内 1 起坐标,鼠标协议要的就是这个(不是含历史的绝对行)。</summary>
    private (int Col, int Row) PointToCell1(Point p)
    {
        var col = Math.Clamp((int)(p.X / _cellWidth), 0, _screen.Cols - 1) + 1;
        var row = Math.Clamp((int)(p.Y / _cellHeight), 0, _screen.Rows - 1) + 1;
        return (col, row);
    }

    private void SendMouse(int button, bool pressed, bool motion, Point p)
    {
        var (col, row) = PointToCell1(p);

        // 移动报告按格子去重:像素级 MouseMove 洪水不该原样翻译成序列洪水。
        if (motion && col == _lastMouseCol && row == _lastMouseRow)
            return;
        _lastMouseCol = col;
        _lastMouseRow = row;
        Send(TerminalMouseSeq.Encode(button, pressed, motion, col, row, _screen.MouseSgr));
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();

        // Ctrl+点击开链接:只在本地接管鼠标时生效,不抢选区也不发给对端。
        if (!MouseHeldByApp && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var url = UrlAtPoint(e.GetPosition(this));
            if (url is not null)
            {
                OpenUrl(url);
                e.Handled = true;
                return;
            }
        }

        if (MouseHeldByApp)
        {
            _mouseButtons |= 1;
            SendMouse(TerminalMouseSeq.Left, true, false, e.GetPosition(this));
            CaptureMouse();
            e.Handled = true;
            return;
        }

        var (row, col) = PointToCell(e.GetPosition(this));
        _anchorRow = row;
        _anchorCol = col;
        _focusRow = row;
        _focusCol = col;
        _hasSelection = false;
        _dragging = true;
        CaptureMouse();
        _dirty = true;
        e.Handled = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);

        if (MouseHeldByApp && _mouseButtons != 0 && _screen.MouseDrag)
        {
            var button = (_mouseButtons & 1) != 0 ? TerminalMouseSeq.Left
                : (_mouseButtons & 2) != 0 ? TerminalMouseSeq.Right
                : TerminalMouseSeq.Middle;
            SendMouse(button, true, true, e.GetPosition(this));
            return;
        }

        if (MouseHeldByApp && _mouseButtons == 0 && _screen.MouseAnyMove)
        {
            SendMouse(3, true, true, e.GetPosition(this));
            return;
        }

        if (!_dragging)
        {
            UpdateHoverLink(e.GetPosition(this));
            return;
        }

        var (row, col) = PointToCell(e.GetPosition(this));
        if (row == _focusRow && col == _focusCol)
            return;

        _focusRow = row;
        _focusCol = col;
        _hasSelection = true;
        _dirty = true;
    }

    protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonUp(e);

        if ((_mouseButtons & 1) != 0)
        {
            _mouseButtons &= ~1;
            SendMouse(TerminalMouseSeq.Left, false, false, e.GetPosition(this));
            ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (!_dragging)
            return;

        _dragging = false;
        ReleaseMouseCapture();
        _hasSelection = _anchorRow != _focusRow || _anchorCol != _focusCol;
        _dirty = true;
        e.Handled = true;
    }

    protected override void OnMouseRightButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonDown(e);
        if (!MouseHeldByApp)
            return;

        _mouseButtons |= 2;
        SendMouse(TerminalMouseSeq.Right, true, false, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseRightButtonUp(MouseButtonEventArgs e)
    {
        base.OnMouseRightButtonUp(e);
        if ((_mouseButtons & 2) != 0)
        {
            _mouseButtons &= ~2;
            SendMouse(TerminalMouseSeq.Right, false, false, e.GetPosition(this));
            e.Handled = true;
            return;
        }

        // 远端没接管鼠标时右键归本地:弹上下文菜单(复制/粘贴/全选/查找/清屏)。
        // 远端开了鼠标上报时右键归对端应用;Shift 按住让位本地,与左键选区同约定。
        if (!MouseHeldByApp)
        {
            ShowContextMenu();
            e.Handled = true;
        }
    }

    // ---- 右键菜单 ----

    private void ShowContextMenu()
    {
        var menu = BuildContextMenu();
        menu.PlacementTarget = this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>菜单内容单独建不开弹,测试能钉条目与禁用态。</summary>
    internal ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        if (TryFindResource("MenuDark") is Style menuStyle)
            menu.Style = menuStyle;

        var copy = MenuEntry("复制", CopySelection);
        copy.IsEnabled = _hasSelection;
        menu.Items.Add(copy);

        var paste = MenuEntry("粘贴", PasteFromClipboard);
        paste.IsEnabled = ClipboardHasText();
        menu.Items.Add(paste);

        menu.Items.Add(MenuEntry("全选", SelectAll));
        menu.Items.Add(new Separator());
        menu.Items.Add(MenuEntry("查找", () => SearchRequested?.Invoke()));
        menu.Items.Add(MenuEntry("清屏", () => Feed(new byte[] { 0x0C })));
        return menu;
    }

    private MenuItem MenuEntry(string header, Action action)
    {
        var item = new MenuItem { Header = header };
        if (TryFindResource("MenuItemDark") is Style itemStyle)
            item.Style = itemStyle;
        item.Click += (_, _) => action();
        return item;
    }

    private static bool ClipboardHasText()
    {
        try
        {
            return Clipboard.ContainsText();
        }
        catch
        {
            // 剪贴板被别的进程占用:菜单照弹,粘贴项置灰而已。
            return false;
        }
    }

    /// <summary>全选:历史第一行到当前屏末行,回滚里的内容也能一次拷走。</summary>
    public void SelectAll()
    {
        _anchorRow = 0;
        _anchorCol = 0;
        _focusRow = _screen.HistoryCount + _screen.Rows - 1;
        _focusCol = Math.Max(0, _screen.Cols - 1);
        _hasSelection = true;
        _dirty = true;
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.ChangedButton != MouseButton.Middle || !MouseHeldByApp)
            return;

        _mouseButtons |= 4;
        SendMouse(TerminalMouseSeq.Middle, true, false, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.ChangedButton != MouseButton.Middle || (_mouseButtons & 4) == 0)
            return;

        _mouseButtons &= ~4;
        SendMouse(TerminalMouseSeq.Middle, false, false, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);

        // Ctrl+滚轮缩放字号:本地动作,即使对端接管了鼠标也不转发
        // (各家终端同此约定;Shift 才是让位给本地选区的那个键)。
        if ((Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var steps = Math.Max(1, Math.Abs(e.Delta) / 120) * (e.Delta > 0 ? 1 : -1);
            // 范围与设置页滑杆一致,缩出来的字号设置页永远能表示。
            var next = Math.Clamp(_fontSize + steps, 9, 28);
            if (Math.Abs(next - _fontSize) >= 0.01)
            {
                TerminalFontSize = next;
                FontSizeZoomed?.Invoke(next);
            }
            e.Handled = true;
            return;
        }

        if (MouseHeldByApp)
        {
            var (col, row) = PointToCell1(e.GetPosition(this));
            var notches = Math.Max(1, Math.Abs(e.Delta) / 120);
            for (var i = 0; i < notches; i++)
                Send(TerminalMouseSeq.Wheel(e.Delta > 0, col, row, _screen.MouseSgr));
            e.Handled = true;
            return;
        }

        // 备用屏没开上报(vim 没 set mouse=a)时滚轮翻译成方向键:
        // 备用屏没有历史可滚,不翻译滚轮就是死的。
        if (_screen.AltScreen)
        {
            var seq = TerminalKeySeq.Encode(e.Delta > 0 ? Key.Up : Key.Down,
                false, false, false, _screen.ApplicationCursorKeys);
            if (seq is not null)
                for (var i = 0; i < 3; i++)
                    Send(seq);
            e.Handled = true;
            return;
        }

        ScrollBy(e.Delta > 0 ? 3 : -3);
        e.Handled = true;
    }

    private void ScrollBy(int lines)
    {
        var next = Math.Clamp(_scrollOffset + lines, 0, _screen.HistoryCount);
        if (next == _scrollOffset)
            return;
        _scrollOffset = next;
        _dirty = true;
    }

    // ---- Ctrl+悬停链接 ----

    /// <summary>鼠标所在格压着的链接;没压着返回 null。</summary>
    private string? UrlAtPoint(Point p)
    {
        var (row, col) = PointToCell(p);
        return TerminalLinks.TryGetUrlAt(_screen.RowText(row), col, out var url, out _, out _) ? url : null;
    }

    /// <summary>Ctrl+悬停时换 hand 光标并记下下划线区间;离开/松 Ctrl 就恢复。</summary>
    private void UpdateHoverLink(Point p)
    {
        var row = -1;
        var start = 0;
        var end = 0;
        if (!MouseHeldByApp && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            var (r, c) = PointToCell(p);
            if (TerminalLinks.TryGetUrlAt(_screen.RowText(r), c, out _, out start, out end))
                row = r;
        }

        Cursor = row >= 0 ? Cursors.Hand : Cursors.IBeam;
        if (row == _hoverLinkRow && (row < 0 || (start == _hoverLinkStart && end == _hoverLinkEnd)))
            return;
        _hoverLinkRow = row;
        _hoverLinkStart = start;
        _hoverLinkEnd = end;
        _dirty = true;
    }

    /// <summary>只可能收到 http/https(TerminalLinks 钉死),交给系统默认浏览器。</summary>
    private static void OpenUrl(string url)
    {
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            // 没注册默认浏览器/被策略拦下:不该把终端会话搭进去。
            AppLog.Write($"打开链接失败: {ex.Message}");
        }
    }

    /// <summary>选中区域的纯文本,行尾空白裁掉,行间用 CRLF。</summary>
    private string SelectedText()
    {
        if (!_hasSelection)
            return string.Empty;

        NormalizeSelection(out var startRow, out var startCol, out var endRow, out var endCol);

        var cols = _screen.Cols;
        var sb = new StringBuilder();
        for (var r = startRow; r <= endRow; r++)
        {
            var row = _screen.RowAt(r);
            if (!row.IsEmpty)
            {
                var from = r == startRow ? Math.Min(startCol, cols - 1) : 0;
                var to = r == endRow ? Math.Min(endCol, cols - 1) : cols - 1;
                var line = new StringBuilder();
                for (var c = from; c <= to && c < row.Length; c++)
                {
                    if (!row[c].IsContinuation)
                        line.Append(row[c].Ch);
                }
                while (line.Length > 0 && line[^1] == ' ')
                    line.Length--;
                sb.Append(line);
            }

            if (r != endRow)
                sb.Append("\r\n");
        }

        return sb.ToString();
    }

    private void CopySelection()
    {
        var text = SelectedText();
        if (text.Length == 0)
            return;

        try
        {
            Clipboard.SetText(text);
        }
        catch
        {
            // 剪贴板被别的进程占用时不该中断输入。
        }
    }

    // ---- 键盘 ----

    protected override void OnTextInput(TextCompositionEventArgs e)
    {
        base.OnTextInput(e);
        var text = e.Text;
        if (string.IsNullOrEmpty(text))
            return;
        if (char.IsControl(text[0]))
            return;
        Send(text);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        // 输入法正在组字时键归候选框(Shift 翻页、空格/数字选字、Esc 取消),
        // 终端一个字节都不该发 —— 真键藏在 ImeProcessedKey 里,发出去只会污染命令行。
        // 选完的字由 ImeComposition 走 OnImeCommit 一次性送进来。
        if (e.Key == Key.ImeProcessed)
            return;

        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        // Ctrl+F:在回滚里找东西。查找条归宿主画,这里只发个信号。
        if (ctrl && e.Key == Key.F)
        {
            SearchRequested?.Invoke();
            e.Handled = true;
            return;
        }

        // Ctrl+C:有选中就复制,没选中才是中断 —— 与常见终端一致。
        // Ctrl+Shift+C 只复制,没选中也不发 ^C(避免误中断正在跑的命令)。
        if (ctrl && e.Key == Key.C)
        {
            if (_hasSelection)
                CopySelection();
            else if (!shift)
                Send("\x03");
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.V)
        {
            PasteFromClipboard();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.Home)
        {
            ScrollBy(_screen.HistoryCount);
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.End)
        {
            ScrollBy(-_scrollOffset);
            e.Handled = true;
            return;
        }

        if (shift && e.Key == Key.PageUp)
        {
            ScrollBy(_screen.Rows - 1);
            e.Handled = true;
            return;
        }

        if (shift && e.Key == Key.PageDown)
        {
            ScrollBy(-(_screen.Rows - 1));
            e.Handled = true;
            return;
        }

        // 自定义键位可能绑的就是 Ctrl+D / Ctrl+Z 这类 —— 得在下面把它们变成控制字符之前处理。
        if (HandleCustomShortcut(e))
            return;

        // 序列表单放 TerminalKeySeq(vim 那套 Ctrl/F/Alt/修饰光标键都在里面),
        // 光标键是否走应用模式(SS3)看 DECCKM 当前状态。
        // Alt 组合到达时 e.Key 是 Key.System、真键在 SystemKey —— 不解开 Alt+字母一个都发不出去。
        // 但 Alt+F4 是关窗,不能被终端吃掉。
        if (e.Key == Key.System && e.SystemKey == Key.F4)
            return;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        var alt = (Keyboard.Modifiers & ModifierKeys.Alt) != 0;
        var seq = TerminalKeySeq.Encode(key, ctrl, shift, alt, _screen.ApplicationCursorKeys);

        if (seq is null)
            return;

        Send(seq);
        e.Handled = true;
    }

    /// <summary>
    /// 输入法选完字:整串中文一次写下。
    ///
    /// 与粘贴同一条路 —— 远端收到的就是 UTF-8 字节,不需要额外转码。
    /// </summary>
    internal void OnImeCommit(string text) => Send(text);

    /// <summary>
    /// 终端光标在窗口客户区里的设备像素坐标,给输入法定位组字窗/候选窗用。
    ///
    /// imm32 要的是物理像素,而 WPF 的坐标是 DIP,所以最后按当前 DPI 折算 ——
    /// 高分屏下不折算,候选框会明显偏到光标左上方去。
    /// </summary>
    internal (int X, int Y) CaretPointInWindow()
    {
        var point = new Point(_screen.CursorX * _cellWidth, _screen.CursorY * _cellHeight);
        if (PresentationSource.FromVisual(this)?.RootVisual is { } root)
            point = TransformToAncestor(root).Transform(point);

        var dpi = VisualTreeHelper.GetDpi(this);
        return ((int)(point.X * dpi.DpiScaleX), (int)(point.Y * dpi.DpiScaleY));
    }

    /// <summary>输入即回到底部:用户打字时不该还停在历史里。</summary>
    private void Send(string seq)
    {
        if (_scrollOffset != 0)
        {
            _scrollOffset = 0;
            _dirty = true;
        }
        _blinkOn = true;
        Input?.Invoke(seq);
    }

    private void PasteFromClipboard()
    {
        string text;
        try
        {
            text = Clipboard.GetText();
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(text))
            return;

        // 终端里的换行是 CR;成段的 \r\n 原样送进去会被 shell 当成两行空命令。
        text = text.Replace("\r\n", "\r").Replace('\n', '\r');

        // 括号粘贴(?2004h):包起来远端才知道这是一整段粘贴 ——
        // vim 插入模式靠它关自动缩进,不包的话多行文本会被缩进成楼梯。
        if (_screen.BracketedPaste)
            text = "\x1b[200~" + text + "\x1b[201~";

        Send(text);
    }

    // ---- 自定义快捷键 ----

    /// <summary>可自定义的终端动作。</summary>
    public enum TerminalShortcut
    {
        /// <summary>复制。有选区就复制,没选区就什么都不做(让 Ctrl+C 继续去发中断)。</summary>
        Copy,

        /// <summary>粘贴。</summary>
        Paste,

        /// <summary>在回滚里查找。</summary>
        Search,

        /// <summary>清屏。</summary>
        Clear,
    }

    /// <summary>
    /// 用户在设置里改过的终端快捷键。键 → 动作。
    ///
    /// 只有**用户改过**的才在这儿;没改的走上面那些硬编码分支。
    /// </summary>
    private Dictionary<KeyGesture, TerminalShortcut>? _customShortcuts;

    /// <summary>
    /// 设置自定义键位。传 null 表示恢复默认。
    ///
    /// 只收**用户改过**的 —— 默认的那些在 <see cref="OnKeyDown"/> 里硬编码着,
    /// 改动它们反而会让「Ctrl+C 到底是复制还是中断」这种约定变得不可预测。
    /// </summary>
    public void SetCustomShortcuts(Dictionary<KeyGesture, TerminalShortcut>? shortcuts)
    {
        _customShortcuts = shortcuts;
    }

    /// <summary>
    /// 试一次自定义快捷键。命中就处理掉并返回 true。
    ///
    /// 放在硬编码分支**之后**是有意的:用户改的键位不应该抢走终端的默认约定
    /// (比如 Ctrl+C 没选区时必须还是中断)。只有当用户把键位改成了
    /// 默认之外的组合时,这里才会命中。
    /// </summary>
    private bool HandleCustomShortcut(KeyEventArgs e)
    {
        if (_customShortcuts is null || _customShortcuts.Count == 0)
            return false;

        foreach (var (gesture, action) in _customShortcuts)
        {
            if (e.Key != gesture.Key || Keyboard.Modifiers != gesture.Modifiers)
                continue;

            switch (action)
            {
                case TerminalShortcut.Copy:
                    // 没选区时 Ctrl+C 仍然是中断,不能被「复制」抢走。
                    if (!_hasSelection)
                        return false;
                    CopySelection();
                    e.Handled = true;
                    return true;

                case TerminalShortcut.Paste:
                    PasteFromClipboard();
                    e.Handled = true;
                    return true;

                case TerminalShortcut.Search:
                    SearchRequested?.Invoke();
                    e.Handled = true;
                    return true;

                case TerminalShortcut.Clear:
                    Feed(new byte[] { 0x0C });
                    e.Handled = true;
                    return true;
            }
        }

        return false;
    }
}
