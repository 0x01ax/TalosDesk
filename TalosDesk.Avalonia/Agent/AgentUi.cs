using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Theming;

namespace TalosDesk.Agent;

/// <summary>
/// 小塔助手面板的统一视觉刻度(对齐 docs/brand-theme.md):
/// 正文档 12.5 / 行高 21,次要 11.5,元信息 11,等宽 11.5;
/// 图标沿用 16×16 线框栅格,描边 1.3,所有图标按固定栅格整体缩放。
/// </summary>
internal static class AgentUi
{
    public const double BodyFont = 12.5;
    public const double BodyLineHeight = 21;
    public const double SecondaryFont = 11.5;
    public const double MetaFont = 11;
    public const double SmallFont = 10.5;
    public const double HeadingFont = 13;
    public const double MonoFont = 11.5;
    public const double ToolFont = 11;

    public const double Stroke = 1.3;

    /// <summary>所有图标几何都画在 16×16 栅格里。</summary>
    public const double GlyphGrid = 16;

    public const double IconHeader = 16;
    public const double IconAction = 14;
    public const double IconInline = 12;
    public const double IconSmall = 10;
    public const double IconEmpty = 24;
}

/// <summary>
/// 统一图标:16×16 固定栅格整体缩放到控件尺寸,描边按缩放反算屏幕线宽。
/// 旧做法 glyphFit 用 Stretch=Uniform 把每个几何按各自 bounds 撑满控件框,
/// 内禀 bounds 小(如 IconX)的图标会被放大到比别的图标显眼;这里锁死 16 栅格,
/// 图标之间的比例与设计稿一致,屏幕上线宽恒为统一的 1.3px。
/// </summary>
internal sealed class AgentIcon : Control
{
    /// <summary>图标颜色:WithBrush 定死,或 BindBrush 跟随宿主前景色。</summary>
    public static readonly StyledProperty<IBrush?> IconBrushProperty =
        AvaloniaProperty.Register<AgentIcon, IBrush?>(nameof(IconBrush));

    static AgentIcon()
    {
        AffectsRender<AgentIcon>(IconBrushProperty);
    }

    private Geometry? _geometry;
    private readonly bool _filled;
    private readonly double _size;
    private readonly double _stroke;

    public AgentIcon(string iconKey, double size = AgentUi.IconAction, bool fill = false, double stroke = AgentUi.Stroke)
    {
        _filled = fill;
        _size = size;
        _stroke = stroke;
        _geometry = ThemeLookup.IconGeometry(iconKey);
        IconBrush = ThemeLookup.Brush("TextDimBrush");

        Width = size;
        Height = size;
        HorizontalAlignment = HorizontalAlignment.Center;
        VerticalAlignment = VerticalAlignment.Center;
        IsHitTestVisible = false;
    }

    public IBrush? IconBrush
    {
        get => GetValue(IconBrushProperty);
        set => SetValue(IconBrushProperty, value);
    }

    protected override Size MeasureOverride(Size availableSize) => new(_size, _size);

    public override void Render(DrawingContext context)
    {
        if (_geometry is null || IconBrush is not { } brush)
            return;

        var scale = _size / AgentUi.GlyphGrid;
        using (context.PushTransform(Matrix.CreateScale(scale, scale)))
        {
            // 栅格里的线宽放大后再缩回,落在屏幕上的线宽恒为 _stroke 像素。
            var pen = new Pen(brush, _stroke / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
            context.DrawGeometry(_filled ? brush : null, pen, _geometry);
        }
    }

    /// <summary>换图形(折叠箭头等状态切换时用),不改尺寸与颜色。</summary>
    public void SetIcon(string iconKey)
    {
        _geometry = ThemeLookup.IconGeometry(iconKey);
        InvalidateVisual();
    }

    /// <summary>按主题画刷键定色;fill 图标(星标、停止块)填充同色。</summary>
    public AgentIcon WithBrush(string brushKey)
    {
        IconBrush = ThemeLookup.Brush(brushKey);
        return this;
    }

    /// <summary>描边与填充跟随源对象属性(按钮前景),状态色变化时图标自动跟着换。</summary>
    public AgentIcon BindBrush(AvaloniaObject source, string property = "Foreground")
    {
        this.Bind(IconBrushProperty, new Binding(property) { Source = source });
        return this;
    }
}
