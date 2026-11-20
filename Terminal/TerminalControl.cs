using System.Globalization;
using System.Text;
using System.Windows;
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
    private readonly DispatcherTimer _renderTimer;
    private readonly DispatcherTimer _blinkTimer;
    private readonly Dictionary<uint, SolidColorBrush> _brushes = new(64);

    private Typeface _typeface;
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

    /// <summary>用户按键产生的输入(已转成终端序列,如 "\r"、"\x1b[A")。</summary>
    public event Action<string>? Input;

    /// <summary>可用网格变了,上层据此调 ConPTY 的 resize。</summary>
    public event Action<int, int>? GridResized;

    /// <summary>用户按了 Ctrl+F。查找条长什么样、画在哪由宿主决定,这里只报一声。</summary>
    public event Action? SearchRequested;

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
        _screen = new VtScreen(80, 24);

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
            new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty =
        DependencyProperty.Register(nameof(Foreground), typeof(Brush), typeof(TerminalControl),
            new FrameworkPropertyMetadata(Brushes.WhiteSmoke, FrameworkPropertyMetadataOptions.AffectsRender));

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

    private static Typeface BuildTypeface(FontFamily family) =>
        new(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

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
    public void SetAnsiPalette(uint[] palette)
    {
        if (palette.Length < 16)
            return;

        _ansiPalette = palette;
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
            var color = cell.Inverse
                ? (cell.Fg != 0 ? ResolveColor(cell.Fg) : defFg)
                : ResolveColor(cell.Bg);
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

        // 再画字:同色连续段拼成一个 FormattedText,宽字符单独画。
        var sb = new StringBuilder(96);
        var textStart = 0;
        var textColor = defFg;
        var pending = false;

        void Flush(int endX)
        {
            if (pending && sb.Length > 0)
            {
                var ft = new FormattedText(sb.ToString(), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, _typeface, _fontSize, BrushOf(textColor), dpi);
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

            if (cell.Ch == ' ')
            {
                Flush(x);
                continue;
            }

            var color = cell.Inverse
                ? (cell.Bg != 0 ? ResolveColor(cell.Bg) : defBg)
                : (cell.Fg != 0 ? ResolveColor(cell.Fg) : defFg);

            var wide = x + 1 < row.Length && row[x + 1].IsContinuation;
            if (wide)
            {
                // 中日韩字符在等宽字体里的实际宽度不一定正好两格,单独定位更稳。
                Flush(x);
                var glyph = new FormattedText(cell.Ch.ToString(), CultureInfo.CurrentUICulture,
                    FlowDirection.LeftToRight, _typeface, _fontSize, BrushOf(color), dpi);
                dc.DrawText(glyph, new Point(x * _cellWidth, top));
                continue;
            }

            if (pending && color != textColor)
                Flush(x);

            if (!pending)
            {
                pending = true;
                textColor = color;
                textStart = x;
            }

            sb.Append(cell.Ch);
        }

        Flush(cols);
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

    private void DrawCursor(DrawingContext dc)
    {
        // 往回翻的时候不显示光标,否则会以为光标停在了历史里。
        if (_scrollOffset != 0 || !IsKeyboardFocusWithin)
            return;

        var cx = _screen.CursorX * _cellWidth;
        var cy = _screen.CursorY * _cellHeight;
        var rect = new Rect(cx, cy, _cellWidth, Math.Max(2, _cellHeight - 1));

        if (_blinkOn)
            dc.DrawRectangle(CursorBrush, null, rect);
        else
            dc.DrawRectangle(null, new Pen(CursorBrush, 1), rect);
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

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        base.OnMouseLeftButtonDown(e);
        Focus();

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
        if (!_dragging)
            return;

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
        if (!_dragging)
            return;

        _dragging = false;
        ReleaseMouseCapture();
        _hasSelection = _anchorRow != _focusRow || _anchorCol != _focusCol;
        _dirty = true;
        e.Handled = true;
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        base.OnMouseWheel(e);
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
        if (ctrl && e.Key == Key.C)
        {
            if (_hasSelection)
                CopySelection();
            else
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

        string? seq = e.Key switch
        {
            Key.Enter => "\r",
            Key.Back => "\x7f",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            // 只有按住 Ctrl 才是控制字符。漏掉 ctrl 判断会把普通字母 d/z 当成 Ctrl+D/Ctrl+Z 吃掉,
            // 结果就是键入里打不出 d(连 display 都敲不完)。
            Key.D when ctrl => "\x04",
            Key.Z when ctrl => "\x1a",
            _ => null,
        };

        if (seq is null)
            return;

        Send(seq);
        e.Handled = true;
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
