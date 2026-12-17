using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using TalosDesk.Controls;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 粘贴文本入库的模态框:一个名称 + 一段多行文本。
/// 不用先存成文件 —— 故障记录、命令输出这类临时资料直接贴。
/// 对齐 WPF 壳 Agent/Knowledge/PasteTextDialog。
/// </summary>
internal sealed class PasteTextDialog : Window
{
    private readonly TextBox _nameBox;
    private readonly TextBox _bodyBox;
    private readonly Button _okButton;

    private PasteTextDialog()
    {
        Title = Loc.T("粘贴文本入库");
        Width = 560;
        Height = 440;
        MinWidth = 420;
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

        var body = new Grid { Margin = new Thickness(20, 14, 20, 16) };
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        body.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        body.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        var intro = ViewText.Plain(
            Loc.T("把一段故障记录、命令输出或笔记贴进来,命名后入库,助手检索知识库时就能命中。"),
            11.5, "TextDimBrush");
        intro.Margin = new Thickness(0, 0, 0, 10);
        body.Children.Add(intro);

        _nameBox = new TextBox
        {
            Classes = { "field" },
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 8),
            PlaceholderText = Loc.T("资料名称"),
        };
        AutomationProperties.SetName(_nameBox, Loc.T("资料名称"));
        Grid.SetRow(_nameBox, 1);
        body.Children.Add(_nameBox);

        _bodyBox = new TextBox
        {
            Classes = { "field" },
            AcceptsReturn = true,
            AcceptsTab = true,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 6),
            FontSize = 11,
        };
        AutomationProperties.SetName(_bodyBox, Loc.T("正文"));
        Grid.SetRow(_bodyBox, 2);
        body.Children.Add(_bodyBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 12, 0, 0),
        };
        Grid.SetRow(buttons, 3);
        body.Children.Add(buttons);

        var cancel = new Button
        {
            Classes = { "flat" },
            Content = Loc.T("取消"),
            Margin = new Thickness(0, 0, 6, 0),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        };
        cancel.Click += (_, _) => Close(false);
        buttons.Children.Add(cancel);

        _okButton = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("入库"),
        };
        AutomationProperties.SetName(_okButton, Loc.T("入库"));
        _okButton.Click += (_, _) => Close(true);
        buttons.Children.Add(_okButton);

        // 名称和正文都得有内容才放行「入库」。
        _nameBox.TextChanged += (_, _) => UpdateOk();
        _bodyBox.TextChanged += (_, _) => UpdateOk();

        Content = root;
        UpdateOk();

        Opened += (_, _) => _nameBox.Focus();

        AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(false);
            }
        }, RoutingStrategies.Tunnel);
    }

    /// <summary>资料名称(已去首尾空白)。</summary>
    public string DocName => (_nameBox.Text ?? "").Trim();

    /// <summary>正文。</summary>
    public string Body => _bodyBox.Text ?? "";

    private void UpdateOk() =>
        _okButton.IsEnabled = DocName.Length > 0 && !string.IsNullOrWhiteSpace(Body);

    /// <summary>弹出并返回(名称, 正文);取消时返回 null。</summary>
    public static async Task<(string Name, string Text)?> AskAsync(Window owner)
    {
        var dialog = new PasteTextDialog();
        var confirmed = await dialog.ShowDialog<bool>(owner);
        return confirmed ? (dialog.DocName, dialog.Body) : null;
    }
}
