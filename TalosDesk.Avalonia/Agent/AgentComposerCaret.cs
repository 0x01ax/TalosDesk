using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using TalosDesk.Theming;

namespace TalosDesk.Agent;

/// <summary>
/// 输入框自绘光标:Avalonia 内置 TextPresenter 在行尾(_caretBounds.X ≥ 行宽)会把光标 X 左移 1px,
/// 而中文字形右侧 bearing 极小,结果光标直接压进最后一个汉字右边缘;且内置线宽固定 1px 不可配。
///
/// 【做法】不改 Semi 模板、不动 IME/选区/滚动:把内置 CaretBrush 设为透明(不是 null,null 会回退成背景反色),
/// 在 PART_TextPresenter 的父 Panel 里叠一个零测量占位、不响应命中的光标控件,
/// 位置直接取 CursorRectangle 的推进边界 X,略右留一点空隙,线宽 1.6 圆头、上下各收 3px。
/// 实心显示不另起闪烁计时器,控件随模板回收不留计时器引用。
/// </summary>
internal static class AgentComposerCaret
{
    private const double CaretWidth = 1.6;
    private static readonly ConditionalWeakTable<TextBox, CaretOverlay> Overlays = new();

    public static void Attach(TextBox box)
    {
        box.CaretBrush = Brushes.Transparent;
        var overlay = new CaretOverlay(box);
        Overlays.AddOrUpdate(box, overlay);
        box.TemplateApplied += (_, _) => overlay.EnsureAttached();
        box.LayoutUpdated += (_, _) => overlay.EnsureAttached();
        box.GotFocus += (_, _) => overlay.SyncVisibility();
        box.LostFocus += (_, _) => overlay.SyncVisibility();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.CaretIndexProperty || e.Property == TextBox.TextProperty
                || e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty
                || e.Property == TextBox.BoundsProperty)
            {
                overlay.EnsureAttached();
            }
        };
    }

    /// <summary>测试/诊断读取自绘光标的当前外框(与 TextPresenter 同一父 Panel 坐标系)。</summary>
    public static bool TryGetOverlayRect(TextBox box, out Rect rect)
    {
        if (Overlays.TryGetValue(box, out var overlay))
        {
            overlay.EnsureAttached();
            rect = overlay.ComputeRect();
            return true;
        }
        rect = default;
        return false;
    }

    private sealed class CaretOverlay : Control
    {
        private readonly TextBox _box;
        private TextPresenter? _presenter;

        public CaretOverlay(TextBox box)
        {
            _box = box;
            Name = "ComposerCaret";
            IsHitTestVisible = false;
            ClipToBounds = false;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            IsVisible = false;
        }

        // 零尺寸占位:不参与布局测量,不撑大 ScrollContentPresenter 的可滚动范围。
        protected override Size MeasureOverride(Size availableSize) => new(0, 0);

        public void EnsureAttached()
        {
            var descendants = _box.GetVisualDescendants().OfType<TextPresenter>().ToList();
            var presenter = descendants.FirstOrDefault(p => p.Name == "PART_TextPresenter") ?? descendants.FirstOrDefault();
            if (presenter is null)
                return;

            if (!ReferenceEquals(_presenter, presenter))
            {
                if (_presenter is not null)
                    _presenter.PropertyChanged -= OnPresenterPropertyChanged;
                _presenter = presenter;
                _presenter.PropertyChanged += OnPresenterPropertyChanged;
            }

            if (presenter.Parent is Panel panel && !ReferenceEquals(Parent, panel))
            {
                if (Parent is Panel oldPanel)
                    oldPanel.Children.Remove(this);
                if (!panel.Children.Contains(this))
                    panel.Children.Add(this);
            }

            SyncVisibility();
        }

        private void OnPresenterPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
        {
            SyncVisibility();
        }

        public void SyncVisibility()
        {
            IsVisible = _presenter is not null && _box.IsFocused && _box.SelectionStart == _box.SelectionEnd;
            InvalidateVisual();
        }

        public Rect ComputeRect()
        {
            if (_presenter is null)
                return default;
            var cursor = _presenter.CursorRectangle;
            var x = _presenter.Bounds.X + cursor.X + 0.8;
            var y = _presenter.Bounds.Y + cursor.Y + 3;
            return new Rect(x, y, CaretWidth, Math.Max(8, cursor.Height - 6));
        }

        public override void Render(DrawingContext context)
        {
            base.Render(context);
            if (_presenter is null)
                return;
            var rect = ComputeRect();
            var brush = ThemeLookup.Brush("AccentBrush");
            var pen = new Pen(brush, CaretWidth, lineCap: PenLineCap.Round);
            var cx = rect.X + rect.Width / 2;
            context.DrawLine(pen, new Point(cx, rect.Y + 0.8), new Point(cx, rect.Bottom - 0.8));
        }
    }
}
