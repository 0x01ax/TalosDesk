using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;

namespace TalosDesk;

public partial class MainWindow
{
    private readonly Dictionary<Border, DispatcherTimer> _toastTimers = new();

    /// <summary>
    /// 在右上角弹一条提示。提示条自己会消失(默认 8 秒),也可以点掉。
    /// </summary>
    /// <param name="title">一行标题,例如「连接已断开」。</param>
    /// <param name="body">可空的补充说明。</param>
    /// <param name="kind">性质,决定竖条颜色。</param>
    /// <param name="action">可空的按钮文字;给了就在提示条上加一个按钮。</param>
    /// <param name="actionHandler">点了按钮之后做什么。</param>
    private void Notify(string title, string? body = null, ToastKind kind = ToastKind.Info,
        string? action = null, Action? actionHandler = null)
    {
        // 窗口已经关了还弹提示会抛异常,直接不管。
        if (!IsLoaded)
            return;

        // 同一件事不叠第二条:标题+正文和还在屏上的某条相同就只给它续命。
        var key = title + "\n" + body + "\n" + action;
        foreach (var child in ToastStack.Children)
        {
            if (child is not Border existing || (string?)existing.Tag != key)
                continue;

            if (_toastTimers.TryGetValue(existing, out var running))
            {
                running.Stop();
                running.Start();
            }

            return;
        }

        var bar = new Border
        {
            Classes = { "toastBar" },
            Background = BrushOf(kind switch
            {
                ToastKind.Error => "DangerBrush",
                ToastKind.Warn => "WarnBrush",
                ToastKind.Success => "OkBrush",
                _ => "AccentBrush",
            }),
        };

        var toast = new Border { Classes = { "toast" } };
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = title, Classes = { "toastTitle" } });
        if (!string.IsNullOrWhiteSpace(body))
            text.Children.Add(new TextBlock { Text = body, Classes = { "toastBody" } });

        if (!string.IsNullOrEmpty(action) && actionHandler is not null)
        {
            var button = new Button
            {
                Classes = { "outline" },
                Content = action,
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 10, 0, 0),
                Padding = new Thickness(11, 4, 11, 4),
            };
            button.Click += (_, _) =>
            {
                actionHandler();
                RemoveToast(toast);
            };
            text.Children.Add(button);
        }

        var row = new Grid();
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Grid.SetColumn(bar, 0);
        Grid.SetColumn(text, 1);
        row.Children.Add(bar);
        row.Children.Add(text);
        toast.Child = row;

        // 点提示条本身也能关掉 —— 用户看到了就够了。
        toast.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(toast).Properties.IsLeftButtonPressed)
                return;

            if (IsInsideButton(e.Source))
                return;

            RemoveToast(toast);
        };
        ToolTip.SetTip(toast, Loc.T("点击关闭"));
        toast.Tag = key;

        ToastStack.Children.Add(toast);

        // 太多条会糊住半屏,留最近 4 条,老的先撤。
        while (ToastStack.Children.Count > 4)
            RemoveToast((Border)ToastStack.Children[0]);

        // 自己消失。断开这种要紧的事留久一点,12 秒。
        var lifetime = kind == ToastKind.Error ? TimeSpan.FromSeconds(12) : TimeSpan.FromSeconds(8);
        var timer = new DispatcherTimer { Interval = lifetime };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            RemoveToast(toast);
        };
        _toastTimers[toast] = timer;
        timer.Start();
    }

    private void RemoveToast(Border toast)
    {
        if (ToastStack is null)
            return;

        if (_toastTimers.Remove(toast, out var timer))
            timer.Stop();

        ToastStack.Children.Remove(toast);
    }

    private enum ToastKind
    {
        Info,
        Success,
        Warn,
        Error,
    }
}
