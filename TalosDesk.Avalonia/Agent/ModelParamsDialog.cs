using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using TalosDesk.Controls;
using TalosDesk.Theming;
using TalosDesk.Views;

namespace TalosDesk.Agent;

/// <summary>
/// 单个模型的容量参数编辑框:上下文窗口 + 最大输出。
/// 弹层里点模型行的 ✎ 打开,保存后写回 Settings.ModelParams 并立刻落盘。
///
/// 两格都允许留空:留空=用内置参考值(上下文)/ 交给接口默认(输出)。
/// 填了就必须是正整数,否则不放行、焦点落回那一格。
/// 对齐 WPF 壳 Agent/ModelParamsDialog。
/// </summary>
internal sealed class ModelParamsDialog : Window
{
    /// <summary>用户确认后的上下文窗口;留空为 null。</summary>
    public int? ContextWindow { get; private set; }

    /// <summary>用户确认后的最大输出;留空为 null。</summary>
    public int? MaxOutputTokens { get; private set; }

    private readonly TextBox _contextBox;
    private readonly TextBox _maxOutputBox;

    public ModelParamsDialog(
        string providerName, string model,
        int? savedContext, int? savedMaxOutput, int? knownContext)
    {
        Title = Loc.T("模型参数");
        Width = 430;
        SizeToContent = SizeToContent.Height;
        CanResize = false;
        ShowInTaskbar = false;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = ThemeLookup.Brush("BgBrush");
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 40;
        WindowDecorations = WindowDecorations.BorderOnly;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.Children.Add(new ChromeBar { ShowMaximize = false });

        var body = new StackPanel { Margin = new Thickness(20, 16, 20, 16) };
        Grid.SetRow(body, 1);
        root.Children.Add(body);

        body.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(model) ? Loc.T("(未命名模型)") : model,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeLookup.Brush("TextBrush"),
        });

        var provider = ViewText.Plain(providerName, 11, "TextDimBrush");
        provider.Margin = new Thickness(0, 2, 0, 14);
        body.Children.Add(provider);

        _contextBox = AddField(body, Loc.T("上下文窗口(tokens)"),
            savedContext is > 0 ? savedContext.Value.ToString(CultureInfo.InvariantCulture) : "",
            knownContext is > 0
                ? Loc.T($"内置参考:{knownContext.Value:N0} tokens(留空即用它)")
                : Loc.T("内置无参考值,留空=不做上下文裁剪"));

        _maxOutputBox = AddField(body, Loc.T("最大输出(tokens)"),
            savedMaxOutput is > 0 ? savedMaxOutput.Value.ToString(CultureInfo.InvariantCulture) : "",
            Loc.T("留空=交给接口默认"));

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
        cancel.Click += (_, _) => Close(false);
        buttons.Children.Add(cancel);

        var confirm = new Button
        {
            Classes = { "primary" },
            Content = Loc.T("保存"),
        };
        AutomationProperties.SetName(confirm, Loc.T("保存"));
        confirm.Click += (_, _) => OnConfirm();
        buttons.Children.Add(confirm);

        // 两格都是单行输入:回车即保存,不合法的格子焦点落回去。
        AddHandler(InputElement.KeyDownEvent, (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                Close(false);
            }
            else if (e.Key == Key.Enter)
            {
                e.Handled = true;
                OnConfirm();
            }
        }, RoutingStrategies.Tunnel);

        Content = root;
        Opened += (_, _) =>
        {
            _contextBox.Focus();
            _contextBox.SelectAll();
        };
    }

    private static TextBox AddField(StackPanel body, string label, string value, string hint)
    {
        body.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 10.5,
            Margin = new Thickness(0, 0, 0, 6),
            Foreground = ThemeLookup.Brush("TextDimBrush"),
        });

        var box = new TextBox
        {
            Classes = { "field" },
            Text = value,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(8, 0),
            FontSize = 11,
            CornerRadius = new CornerRadius(8),
            Margin = new Thickness(0, 0, 0, 3),
        };
        AutomationProperties.SetName(box, label);
        body.Children.Add(box);

        var hintText = ViewText.Plain(hint, 10.5, "TextFaintBrush");
        hintText.Margin = new Thickness(0, 0, 0, 12);
        body.Children.Add(hintText);
        return box;
    }

    private void OnConfirm()
    {
        if (!TryParse(_contextBox, out var ctx))
        {
            _contextBox.Focus();
            return;
        }

        if (!TryParse(_maxOutputBox, out var maxOut))
        {
            _maxOutputBox.Focus();
            return;
        }

        ContextWindow = ctx;
        MaxOutputTokens = maxOut;
        Close(true);
    }

    /// <summary>空格=null(用默认);否则必须是正整数,不合法回 false。</summary>
    private static bool TryParse(TextBox box, out int? value)
    {
        var text = (box.Text ?? "").Trim();
        if (text.Length == 0)
        {
            value = null;
            return true;
        }

        if (int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n > 0)
        {
            value = n;
            return true;
        }

        value = null;
        return false;
    }
}
