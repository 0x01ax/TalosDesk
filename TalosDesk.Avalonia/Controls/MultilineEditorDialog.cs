using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Controls;

/// <summary>
/// 多行文本编辑框(远端文件编辑用)。改过正文后按保存才返回;取消返回 null。
/// 只读预览(readOnly)时只显示正文和说明,不给保存按钮。
/// </summary>
internal sealed class MultilineEditorDialog : Window
{
    private readonly TextBox _editor;
    private readonly Button _okButton;
    private readonly string _original;

    private MultilineEditorDialog(string title, string initial, bool readOnly, string note)
    {
        _original = initial;
        Title = title;
        Width = 720;
        Height = 540;
        MinWidth = 460;
        MinHeight = 320;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(new ChromeBar { ShowMaximize = false });

        var body = new Grid { Margin = new Thickness(20, 12, 20, 16) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        if (!string.IsNullOrEmpty(note))
        {
            var hint = ViewText.Plain(note, 11, "TextFaintBrush");
            hint.Margin = new Thickness(0, 0, 0, 8);
            body.Children.Add(hint);
        }

        _editor = new TextBox
        {
            Classes = { "field" },
            AcceptsReturn = true,
            AcceptsTab = true,
            Height = double.NaN,
            VerticalAlignment = VerticalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Top,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = ThemeLookup.Font("MonoFont"),
            FontSize = 12,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 8),
            Text = initial,
            IsReadOnly = readOnly,
        };
        AutomationProperties.SetName(_editor, title);
        Grid.SetRow(_editor, 1);
        body.Children.Add(_editor);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        Grid.SetRow(buttons, 2);
        body.Children.Add(buttons);

        var cancel = new Button
        {
            Classes = { "flat" },
            Content = readOnly ? Loc.T("关闭") : Loc.T("取消"),
            Margin = new Thickness(0, 0, 6, 0),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        cancel.Click += (_, _) => Close(false);
        buttons.Children.Add(cancel);

        _okButton = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("保存"),
            IsVisible = !readOnly,
        };
        AutomationProperties.SetName(_okButton, Loc.T("保存"));
        _okButton.Click += (_, _) => Close(true);
        buttons.Children.Add(_okButton);

        _editor.TextChanged += (_, _) => UpdateOk();

        Content = root;
        UpdateOk();

        Opened += (_, _) =>
        {
            _editor.Focus();
            _editor.CaretIndex = 0;
        };

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(false);
                return;
            }

            if (!readOnly && e.Key == Key.S && (e.KeyModifiers & KeyModifiers.Control) != 0)
            {
                e.Handled = true;
                if (_okButton.IsEnabled)
                    Close(true);
            }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>编辑框里的正文。</summary>
    public string Value => _editor.Text ?? "";

    private void UpdateOk() =>
        _okButton.IsEnabled = !string.Equals(Value, _original, StringComparison.Ordinal);

    /// <summary>弹出编辑器;保存时返回正文,取消或只读时返回 null。</summary>
    public static async Task<string?> EditAsync(Window owner, string title, string initial,
        bool readOnly = false, string note = "")
    {
        var dialog = new MultilineEditorDialog(title, initial, readOnly, note);
        var confirmed = await dialog.ShowDialog<bool>(owner);
        return confirmed && !readOnly ? dialog.Value : null;
    }
}
