using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Controls;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>对话框里的一格输入:标题、初值、灰色提示(不输入时给例子)。</summary>
internal sealed record ValueField(string Label, string Value, string Hint = "");

/// <summary>
/// 本机网络设置页用的轻量表单框,对齐 WPF 壳 Views/ValueDialog。
/// 一个框三种用法:改静态 IP(三格)、改 DNS(两格)、确认删路由(零格)。
/// </summary>
internal static class ValueDialog
{
    public static async Task<string[]?> TryAskAsync(
        Window? owner,
        string title,
        string caption,
        IReadOnlyList<ValueField> fields,
        string? confirmText = null)
    {
        if (owner is null)
            return null;

        var confirmLabel = confirmText ?? Loc.T("确定");

        var window = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = ThemeLookup.Brush("BgBrush"),
            ExtendClientAreaToDecorationsHint = true,
            ExtendClientAreaTitleBarHeightHint = 40,
            WindowDecorations = WindowDecorations.BorderOnly,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var bar = new ChromeBar { ShowMaximize = false };
        root.Children.Add(bar);

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        if (caption.Length > 0)
        {
            var text = ViewText.Plain(caption, 12, "TextDimBrush");
            text.Margin = new Thickness(0, 0, 0, fields.Count > 0 ? 14 : 6);
            body.Children.Add(text);
        }

        var boxes = new List<TextBox>();
        foreach (var field in fields)
        {
            var label = new TextBlock
            {
                Text = field.Label,
                FontSize = 10.5,
                Margin = new Thickness(0, 0, 0, 6),
                Foreground = ThemeLookup.Brush("TextDimBrush"),
            };
            body.Children.Add(label);

            var box = new TextBox
            {
                Classes = { "field" },
                Text = field.Value,
                Height = 30,
                MinHeight = 30,
                Padding = new Thickness(8, 0),
                FontSize = 11,
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 0, 0, field.Hint.Length > 0 ? 3 : 12),
            };
            AutomationProperties.SetName(box, field.Label);
            body.Children.Add(box);
            boxes.Add(box);

            if (field.Hint.Length > 0)
            {
                var hint = ViewText.Plain(field.Hint, 10.5, "TextFaintBrush");
                hint.Margin = new Thickness(0, 0, 0, 12);
                body.Children.Add(hint);
            }
        }

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, fields.Count > 0 ? 6 : 0, 0, 0),
        };
        body.Children.Add(buttons);

        var cancel = new Button
        {
            Classes = { "dialog" },
            Content = Loc.T("取消"),
            Margin = new Thickness(0, 0, 6, 0),
        };
        cancel.Click += (_, _) => window.Close(false);
        buttons.Children.Add(cancel);

        var confirm = new Button
        {
            Classes = { "primary" },
            Content = confirmLabel,
        };
        AutomationProperties.SetName(confirm, confirmLabel);
        confirm.Click += (_, _) => window.Close(true);
        buttons.Children.Add(confirm);

        // 单行输入框不吞回车,这里统一处理 Esc / 回车。
        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                window.Close(false);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                window.Close(true);
            }
        }, RoutingStrategies.Tunnel);

        window.Content = root;
        window.Opened += (_, _) =>
        {
            if (boxes.Count > 0)
            {
                boxes[0].Focus();
                boxes[0].SelectAll();
            }
        };

        if (!await window.ShowDialog<bool>(owner))
            return null;

        return boxes.Select(box => (box.Text ?? "").Trim()).ToArray();
    }

    /// <summary>只有一句说明、两个按钮的确认框。危险动作把 confirmText 写成动词(删除/禁用)。</summary>
    public static async Task<bool> ConfirmAsync(Window? owner, string title, string message,
        string? confirmText = null) =>
        await TryAskAsync(owner, title, message, Array.Empty<ValueField>(), confirmText) is not null;
}
