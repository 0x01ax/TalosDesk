using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Theming;

namespace TalosDesk.Agent;

/// <summary>
/// 底部待办「任务点」点击引导:行首转圈 + 跳到该任务首次动手的对话片段 + 呼吸高亮约 1.5 秒。
/// 用版本号防连点重入,旧动画收尾不会覆盖新一次的行状态或目标高亮。
/// </summary>
internal sealed partial class AgentPanel
{
    private sealed class HighlightSnapshot(Border? border, Control target)
    {
        public readonly IBrush? Background = border?.Background;
        public readonly IBrush? BorderBrush = border?.BorderBrush;
        public readonly double Opacity = target.Opacity;
    }

    private async Task JumpToTodoAsync(TodoItem item)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            await Dispatcher.UIThread.InvokeAsync(() => _ = JumpToTodoAsync(item));
            return;
        }

        var version = ++_todoJumpVersion;
        _todoPanel.ClearRowLoading();
        _todoPanel.SetRowLoading(item, true);

        HighlightSnapshot? snapshot = null;
        Control? highlighted = null;
        try
        {
            var index = TodoJumpLocator.FindTargetIndex(_history, item);
            if (index < 0)
            {
                AddNotice(Loc.T("未找到该任务对应的对话片段"));
                return;
            }

            if (index < _drawnStart)
                RedrawFrom(Math.Max(0, index - DrawChunk / 2));

            await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
            if (version != _todoJumpVersion)
                return;

            var (target, timeline) = FindJumpTarget(index);
            if (timeline is not null)
            {
                timeline.SetExpanded(true);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Loaded);
                if (version != _todoJumpVersion)
                    return;
            }

            if (target is null)
            {
                AddNotice(Loc.T("未找到该任务对应的对话片段"));
                return;
            }

            _followBottom = false;
            highlighted = target;
            target.BringIntoView();
            snapshot = new HighlightSnapshot(target as Border, target);

            await PulseHighlightAsync(target, snapshot);
        }
        catch (Exception ex)
        {
            AppLog.Write($"任务点跳转失败: {ex}");
        }
        finally
        {
            if (highlighted is not null && snapshot is not null)
                RestoreHighlight(highlighted, snapshot);
            if (version == _todoJumpVersion)
                _todoPanel.ClearRowLoading();
        }
    }

    private (Control? Target, AgentTurnTimeline? Timeline) FindJumpTarget(int index)
    {
        var top = _dialog.Children.OfType<Control>().FirstOrDefault(c => TagIndex(c) == index);
        if (top is not null)
            return (top, null);

        var timelines = _dialog.Children.OfType<Control>()
            .Select(c => c.Tag as AgentTurnTimeline)
            .Where(t => t is not null)
            .Cast<AgentTurnTimeline>()
            .ToList();

        var timeline = timelines
            .Where(t => t.MinIndex <= index && index <= t.MaxIndex)
            .OrderBy(t => t.MaxIndex - t.MinIndex)
            .FirstOrDefault();

        if (timeline is not null)
        {
            var inside = timeline.Body.Children
                .OfType<Control>()
                .SelectMany(Flatten)
                .ToList();
            var exact = inside.FirstOrDefault(c => TagIndex(c) == index);
            if (exact is not null)
                return (exact, timeline);

            var before = inside
                .Select(c => (Control: c, Index: TagIndex(c)))
                .Where(x => x.Index is int i && i <= index)
                .OrderByDescending(x => x.Index)
                .FirstOrDefault().Control;
            return (before ?? timeline.Root, timeline);
        }

        var fallbackTop = _dialog.Children.OfType<Control>()
            .Select(c => (Control: c, Index: TagIndex(c)))
            .Where(x => x.Index is int i && i <= index)
            .OrderByDescending(x => x.Index)
            .FirstOrDefault().Control;
        return (fallbackTop, null);
    }

    private static int? TagIndex(Control control) => control.Tag is int i ? i : null;

    private static IEnumerable<Control> Flatten(Control control)
    {
        yield return control;
        if (control is Panel panel)
        {
            foreach (var child in panel.Children)
                foreach (var nested in Flatten(child))
                    yield return nested;
        }
        else if (control is Decorator { Child: { } child })
        {
            foreach (var nested in Flatten(child))
                yield return nested;
        }
        else if (control is ContentControl { Content: Control content })
        {
            foreach (var nested in Flatten(content))
                yield return nested;
        }
    }

    private static async Task PulseHighlightAsync(Control target, HighlightSnapshot snapshot)
    {
        const int steps = 15;
        for (var step = 1; step <= steps; step++)
        {
            // 3 次正弦「亮起 → 淡出」循环,首尾落在原色,结束无跳变。
            var wave = Math.Abs(Math.Sin(Math.PI * 3 * step / (double)steps));
            if (target is Border border)
            {
                border.Background = BlendBrush(snapshot.Background, ThemeLookup.Brush("AccentFillBrush"), wave);
                border.BorderBrush = BlendBrush(snapshot.BorderBrush, ThemeLookup.Brush("AccentLineBrush"), wave);
            }
            else
            {
                target.Opacity = 1.0 - 0.45 * wave;
            }
            await Task.Delay(100);
        }
    }

    private static void RestoreHighlight(Control target, HighlightSnapshot snapshot)
    {
        if (target is Border border)
        {
            border.Background = snapshot.Background;
            border.BorderBrush = snapshot.BorderBrush;
        }
        target.Opacity = snapshot.Opacity;
    }

    private static IBrush? BlendBrush(IBrush? from, IBrush? to, double amount)
    {
        if (from is SolidColorBrush a && to is SolidColorBrush b)
        {
            static byte Lerp(byte x, byte y, double t) => (byte)Math.Round(x + (y - x) * t);
            return new SolidColorBrush(Color.FromArgb(
                Lerp(a.Color.A, b.Color.A, amount),
                Lerp(a.Color.R, b.Color.R, amount),
                Lerp(a.Color.G, b.Color.G, amount),
                Lerp(a.Color.B, b.Color.B, amount)));
        }
        return amount > 0.35 ? to : from;
    }
}
