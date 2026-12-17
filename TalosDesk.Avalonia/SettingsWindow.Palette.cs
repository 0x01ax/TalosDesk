using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Terminal;

namespace TalosDesk;

/// <summary>
/// 设置·外观页的终端调色板。
/// 点色块弹出全色面板:上面是饱和度/明度色域,拖动选点;
/// 下面是色相条,拖动换色相;看到什么颜色点什么颜色,不再让用户手敲十六进制色值。
/// </summary>
public partial class SettingsWindow
{
    private const double PaletteWidth = 232;
    private const double FieldHeight = 150;
    private const double HueHeight = 14;
    private const double ThumbRadius = 6;

    /// <summary>拖动时的合帧间隔:拖动中只刷本窗预览,停手一会再通知主窗口重画。</summary>
    private const int ApplyDebounceMs = 110;

    private Popup? _palettePopup;
    private Button? _paletteAnchor;
    private Button? _paletteDismissedAnchor;
    private long _paletteDismissedAt;
    private bool _paletteForForeground;
    private uint _paletteRgb;

    // 面板自身维护 HSV:灰阶/黑白色时色相不丢,拖动不抖。
    private double _paletteHue;
    private double _paletteSat;
    private double _paletteVal;

    private Border? _fieldBase;
    private Border? _fieldThumb;
    private Border? _hueThumb;

    private DispatcherTimer? _applyTimer;

    private void OnTerminalColorWellClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button)
            return;

        // 点色块先被弹层轻关闭(走 PointerPressed,先于 Click):
        // 这一下就是「收起」,别再立刻弹回来。
        if (ReferenceEquals(_paletteDismissedAnchor, button)
            && Environment.TickCount64 - _paletteDismissedAt < 400)
        {
            _paletteDismissedAnchor = null;
            return;
        }

        // 再点同一个色块就收起;点另一个直接换锚点重开。
        if (_palettePopup?.IsOpen == true && ReferenceEquals(_paletteAnchor, button))
        {
            ClosePalettePopup();
            return;
        }

        OpenPalettePopup(button, (button.Tag as string) == "fg");
    }

    private void OpenPalettePopup(Button anchor, bool isForeground)
    {
        ClosePalettePopup();

        _paletteAnchor = anchor;
        _paletteForForeground = isForeground;
        var (fg, bg) = EffectiveSchemeColors();
        _paletteRgb = isForeground ? fg : bg;
        AdoptRgbToHsv();

        // 色域面板:底层是当前色相的纯色,叠一层左白右透(饱和度),再叠一层上透下黑(明度)。
        var field = new Canvas
        {
            Width = PaletteWidth,
            Height = FieldHeight,
            ClipToBounds = true,
            Cursor = new Cursor(StandardCursorType.Cross),
        };
        _fieldBase = new Border
        {
            Width = PaletteWidth,
            Height = FieldHeight,
            CornerRadius = new CornerRadius(8),
            Background = new SolidColorBrush(HsvToColor(_paletteHue, 1, 1)),
        };
        field.Children.Add(_fieldBase);
        field.Children.Add(new Border
        {
            Width = PaletteWidth,
            Height = FieldHeight,
            CornerRadius = new CornerRadius(8),
            Background = MakeLinear(
                new RelativePoint(0, 0, RelativeUnit.Relative),
                new RelativePoint(1, 0, RelativeUnit.Relative),
                (Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0),
                (Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 1)),
        });
        field.Children.Add(new Border
        {
            Width = PaletteWidth,
            Height = FieldHeight,
            CornerRadius = new CornerRadius(8),
            Background = MakeLinear(
                new RelativePoint(0, 0, RelativeUnit.Relative),
                new RelativePoint(0, 1, RelativeUnit.Relative),
                (Color.FromArgb(0x00, 0x00, 0x00, 0x00), 0),
                (Color.FromArgb(0xFF, 0x00, 0x00, 0x00), 1)),
        });
        _fieldThumb = MakeThumb();
        field.Children.Add(_fieldThumb);
        HookDrag(field, OnFieldPointer);

        // 色相条:彩虹横条,拖动换色相。
        var hueBar = new Border
        {
            Width = PaletteWidth,
            Height = HueHeight,
            CornerRadius = new CornerRadius(HueHeight / 2),
            Background = MakeLinear(
                new RelativePoint(0, 0, RelativeUnit.Relative),
                new RelativePoint(1, 0, RelativeUnit.Relative),
                (Color.FromRgb(0xFF, 0x00, 0x00), 0),
                (Color.FromRgb(0xFF, 0xFF, 0x00), 1.0 / 6),
                (Color.FromRgb(0x00, 0xFF, 0x00), 2.0 / 6),
                (Color.FromRgb(0x00, 0xFF, 0xFF), 3.0 / 6),
                (Color.FromRgb(0x00, 0x00, 0xFF), 4.0 / 6),
                (Color.FromRgb(0xFF, 0x00, 0xFF), 5.0 / 6),
                (Color.FromRgb(0xFF, 0x00, 0x00), 1)),
        };
        var hue = new Canvas
        {
            Width = PaletteWidth,
            Height = HueHeight,
            Cursor = new Cursor(StandardCursorType.Cross),
        };
        _hueThumb = MakeThumb();
        hue.Children.Add(hueBar);
        hue.Children.Add(_hueThumb);
        HookDrag(hue, OnHuePointer);

        var stack = new StackPanel { Width = PaletteWidth, Spacing = 8 };
        stack.Children.Add(field);
        stack.Children.Add(hue);

        var panel = new Border
        {
            Background = BrushOf("BgElevBrush"),
            BorderBrush = BrushOf("LineStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8),
            BoxShadow = new BoxShadows(new BoxShadow
            {
                OffsetX = 0,
                OffsetY = 8,
                Blur = 24,
                Color = Color.FromArgb(0x52, 0, 0, 0),
            }),
            Child = stack,
        };

        var popup = new Popup
        {
            Child = panel,
            PlacementTarget = anchor,
            Placement = PlacementMode.BottomEdgeAlignedLeft,
            VerticalOffset = 4,
            IsLightDismissEnabled = true,
        };
        popup.Closed += (_, _) =>
        {
            anchor.Classes.Remove("open");
            if (!ReferenceEquals(_palettePopup, popup))
                return;
            // 记住是被哪一块触发的轻关闭,便于下一次 Click 判定为收起。
            _paletteDismissedAnchor = anchor;
            _paletteDismissedAt = Environment.TickCount64;
            _palettePopup = null;
            _paletteAnchor = null;
            PopupHost.Children.Remove(popup);
        };

        anchor.Classes.Add("open");
        _palettePopup = popup;
        PopupHost.Children.Add(popup);
        SyncPaletteControls();
        popup.IsOpen = true;
    }

    private void ClosePalettePopup()
    {
        var popup = _palettePopup;
        if (popup is null)
            return;

        _palettePopup = null;
        _paletteAnchor?.Classes.Remove("open");
        _paletteAnchor = null;
        popup.IsOpen = false;
        PopupHost.Children.Remove(popup);
    }

    /// <summary>按住拖动:指针捕获后持续回调,松手把合帧里的颜色改动立即落地。</summary>
    private void HookDrag(Canvas canvas, Action<Point> onMove)
    {
        canvas.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(canvas).Properties.IsLeftButtonPressed)
                return;
            e.Pointer.Capture(canvas);
            onMove(e.GetPosition(canvas));
            e.Handled = true;
        };
        canvas.PointerMoved += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer.Captured, canvas))
                return;
            onMove(e.GetPosition(canvas));
        };
        canvas.PointerReleased += (_, e) =>
        {
            if (!ReferenceEquals(e.Pointer.Captured, canvas))
                return;
            onMove(e.GetPosition(canvas));
            e.Pointer.Capture(null);
            FlushPendingPaletteApply();
        };
    }

    private void OnFieldPointer(Point point)
    {
        _paletteSat = Math.Clamp(point.X / PaletteWidth, 0, 1);
        _paletteVal = 1 - Math.Clamp(point.Y / FieldHeight, 0, 1);
        PickPaletteColor(HsvToRgb(_paletteHue, _paletteSat, _paletteVal), commitNow: false);
    }

    private void OnHuePointer(Point point)
    {
        _paletteHue = Math.Clamp(point.X / PaletteWidth, 0, 1) * 360;
        PickPaletteColor(HsvToRgb(_paletteHue, _paletteSat, _paletteVal), commitNow: false);
    }

    /// <summary>选了一个颜色:立刻改成自定义方案并刷本窗;拖动过程合帧生效,松手立即落地。</summary>
    private void PickPaletteColor(uint rgb, bool commitNow)
    {
        _paletteRgb = rgb & 0xFFFFFF;

        var (currentFg, currentBg) = EffectiveSchemeColors();
        // 从预设/跟随主题切到自定义时,没改的那一端沿用当前方案的有效色。
        if (!TerminalColorScheme.IsCustom(_prefs.TerminalScheme))
        {
            _prefs.TerminalForeground = TerminalColorScheme.ToHex(currentFg);
            _prefs.TerminalBackground = TerminalColorScheme.ToHex(currentBg);
        }

        var hex = TerminalColorScheme.ToHex(_paletteRgb);
        if (_paletteForForeground)
            _prefs.TerminalForeground = hex;
        else
            _prefs.TerminalBackground = hex;
        _prefs.TerminalScheme = TerminalColorScheme.CustomId;

        UpdateColorWells();
        UpdateFontPreview();
        SyncPaletteControls(adoptRgb: false);

        if (commitNow)
        {
            _applyTimer?.Stop();
            ApplyPickedColor();
        }
        else
        {
            ScheduleApply();
        }
    }

    private void ApplyPickedColor()
    {
        BuildSchemeList();
        UpdateColorWells();
        UpdateFontPreview();
        AppearanceChanged?.Invoke();
    }

    private void ScheduleApply()
    {
        if (_applyTimer is null)
        {
            _applyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ApplyDebounceMs) };
            _applyTimer.Tick += (_, _) =>
            {
                _applyTimer?.Stop();
                ApplyPickedColor();
            };
        }

        _applyTimer.Stop();
        _applyTimer.Start();
    }

    /// <summary>关窗/保存前把还在合帧里的一次颜色改动立即落地。</summary>
    private void FlushPendingPaletteApply()
    {
        if (_applyTimer?.IsEnabled != true)
            return;

        _applyTimer.Stop();
        ApplyPickedColor();
    }

    /// <summary>把 HSV/当前色刷到面板视觉上;adoptRgb 为真时先从 _paletteRgb 反推 HSV。</summary>
    private void SyncPaletteControls(bool adoptRgb = true)
    {
        if (adoptRgb)
            AdoptRgbToHsv();

        if (_fieldBase is not null)
            _fieldBase.Background = new SolidColorBrush(HsvToColor(_paletteHue, 1, 1));

        if (_fieldThumb is not null)
        {
            Canvas.SetLeft(_fieldThumb, _paletteSat * PaletteWidth - ThumbRadius);
            Canvas.SetTop(_fieldThumb, (1 - _paletteVal) * FieldHeight - ThumbRadius);
        }

        if (_hueThumb is not null)
        {
            Canvas.SetLeft(_hueThumb, _paletteHue / 360 * PaletteWidth - ThumbRadius);
            Canvas.SetTop(_hueThumb, HueHeight / 2 - ThumbRadius);
        }
    }

    private void AdoptRgbToHsv()
    {
        (_paletteHue, _paletteSat, _paletteVal) = RgbToHsv(_paletteRgb);
    }

    private static Border MakeThumb() => new()
    {
        Width = ThumbRadius * 2,
        Height = ThumbRadius * 2,
        CornerRadius = new CornerRadius(ThumbRadius),
        BorderBrush = Brushes.White,
        BorderThickness = new Thickness(2),
        IsHitTestVisible = false,
        BoxShadow = new BoxShadows(new BoxShadow
        {
            Blur = 4,
            Color = Color.FromArgb(0x88, 0, 0, 0),
        }),
    };

    private static LinearGradientBrush MakeLinear(
        RelativePoint start,
        RelativePoint end,
        params (Color Color, double Offset)[] stops)
    {
        var brush = new LinearGradientBrush { StartPoint = start, EndPoint = end };
        foreach (var (color, offset) in stops)
            brush.GradientStops.Add(new GradientStop(color, offset));
        return brush;
    }

    private static uint HsvToRgb(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360;
        s = Math.Clamp(s, 0, 1);
        v = Math.Clamp(v, 0, 1);

        var c = v * s;
        var x = c * (1 - Math.Abs((h / 60) % 2 - 1));
        var m = v - c;
        double r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; }
        else if (h < 120) { r = x; g = c; }
        else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; }
        else if (h < 300) { r = x; b = c; }
        else { r = c; b = x; }

        return ((uint)Math.Round((r + m) * 255) << 16)
            | ((uint)Math.Round((g + m) * 255) << 8)
            | (uint)Math.Round((b + m) * 255);
    }

    private static (double H, double S, double V) RgbToHsv(uint rgb)
    {
        double r = ((rgb >> 16) & 0xFF) / 255.0;
        double g = ((rgb >> 8) & 0xFF) / 255.0;
        double b = (rgb & 0xFF) / 255.0;

        var max = Math.Max(r, Math.Max(g, b));
        var min = Math.Min(r, Math.Min(g, b));
        var d = max - min;

        double h = 0;
        if (d > 0)
        {
            if (max == r) h = 60 * (((g - b) / d) % 6);
            else if (max == g) h = 60 * ((b - r) / d + 2);
            else h = 60 * ((r - g) / d + 4);
            if (h < 0) h += 360;
        }

        var s = max <= 0 ? 0 : d / max;
        return (h, s, max);
    }

    private static Color HsvToColor(double h, double s, double v) => FromRgb(HsvToRgb(h, s, v));
}
