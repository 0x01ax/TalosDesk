using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Controls;
using TalosDesk.Notes;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>笔记框里的一格:单行或多行,可标必填。</summary>
internal sealed record NotebookField(
    string Label,
    string Value,
    bool Multiline,
    bool Mono,
    bool Required = false,
    string Hint = "");

internal sealed record SnippetDraft(string Name, string Command, string Note);

internal sealed record NoteDraft(string Title, string Content);

/// <summary>
/// 代码片段 / 独立笔记的新建与编辑框。
/// 多行框回车换行,Ctrl+Enter 保存,Esc 取消。
/// </summary>
internal static class NotebookDialog
{
    public static async Task<SnippetDraft?> TryAskSnippetAsync(Window owner, SnippetRecord? existing)
    {
        var values = await TryAskAsync(
            owner,
            existing is null ? Loc.T("新建代码片段") : Loc.T("编辑代码片段"),
            new[]
            {
                new NotebookField(Loc.T("名称"), existing?.Name ?? "", false, false, Required: true),
                new NotebookField(Loc.T("命令 / 脚本"), existing?.Command ?? "", true, true, Required: true,
                    Hint: Loc.T("多行会按顺序逐行发送,换行自动转成终端回车")),
                new NotebookField(Loc.T("说明(可选)"), existing?.Note ?? "", false, false),
            });

        return values is null ? null : new SnippetDraft(values[0], values[1], values[2]);
    }

    public static async Task<NoteDraft?> TryAskNoteAsync(Window owner, NoteRecord? existing)
    {
        var values = await TryAskAsync(
            owner,
            existing is null ? Loc.T("新建笔记") : Loc.T("编辑笔记"),
            new[]
            {
                new NotebookField(Loc.T("标题"), existing?.Title ?? "", false, false, Required: true),
                new NotebookField(Loc.T("正文"), existing?.Content ?? "", true, false, Required: true),
            });

        return values is null ? null : new NoteDraft(values[0], values[1]);
    }

    private static async Task<string[]?> TryAskAsync(Window owner, string title, IReadOnlyList<NotebookField> fields)
    {
        var window = new Window
        {
            Title = title,
            Width = 540,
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
                AcceptsReturn = field.Multiline,
                TextWrapping = field.Multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalContentAlignment = field.Multiline ? VerticalAlignment.Top : VerticalAlignment.Center,
                FontSize = 11,
                Padding = field.Multiline ? new Thickness(8, 6) : new Thickness(8, 0),
                Margin = new Thickness(0, 0, 0, field.Hint.Length > 0 ? 3 : 12),
            };
            if (field.Multiline)
                box.MinHeight = 130;
            else
            {
                box.Height = 30;
                box.MinHeight = 30;
            }
            if (field.Mono)
                box.FontFamily = ThemeLookup.Font("MonoFont");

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

        var error = ViewText.Plain("", 10.5, "DangerBrush");
        error.Margin = new Thickness(0, 0, 0, 8);
        error.IsVisible = false;
        body.Children.Add(error);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 6, 0, 0),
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

        var confirmLabel = Loc.T("保存");
        var confirm = new Button
        {
            Classes = { "primary" },
            Content = confirmLabel,
        };
        AutomationProperties.SetName(confirm, confirmLabel);
        confirm.Click += (_, _) => Submit();
        buttons.Children.Add(confirm);

        void Submit()
        {
            for (var i = 0; i < fields.Count; i++)
            {
                if (!fields[i].Required || !string.IsNullOrWhiteSpace(boxes[i].Text))
                    continue;

                error.Text = Loc.T("必填项不能为空");
                error.IsVisible = true;
                boxes[i].Focus();
                return;
            }

            window.Close(true);
        }

        window.AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                window.Close(false);
                return;
            }

            if (e.Key != Key.Enter)
                return;

            // 多行框里的普通回车留给换行本身。
            var ctrl = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
            if (ctrl || e.Source is not TextBox { AcceptsReturn: true })
            {
                e.Handled = true;
                Submit();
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
}
