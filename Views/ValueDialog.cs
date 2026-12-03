using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using TalosDesk.Chrome;

namespace TalosDesk.Views;

/// <summary>对话框里的一格输入:标题、初值、灰色提示(不输入时给例子)。</summary>
internal sealed record ValueField(string Label, string Value, string Hint = "");

/// <summary>
/// 本机网络设置页用的轻量表单框。
///
/// 【为什么不用 MessageBox】系统弹框是浅色、字体与控制区都不受主题控制,
/// 夹在一排暗色卡片里像另一个软件。这里自己画一层外壳,和 ForwardDialog 同款。
///
/// 【一个框三种用法】改静态 IP(三格)、改 DNS(两格)、确认删路由(零格)——
/// 都是「说清要做什么 → 填值 → 确定」,做成一个函数比三个窗口好维护。
/// 零格时不画输入区,确定按钮的文案可以直接写成「删除」「禁用」。
/// </summary>
internal static class ValueDialog
{
    public static bool TryAsk(
        Window? owner,
        string title,
        string caption,
        IReadOnlyList<ValueField> fields,
        out string[] values,
        string confirmText = "确定")
    {
        values = Array.Empty<string>();
        var boxes = new List<TextBox>();

        var window = new Window
        {
            Title = title,
            Width = 430,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = owner is null
                ? WindowStartupLocation.CenterScreen
                : WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Owner = owner,
        };
        window.SetResourceReference(Control.BackgroundProperty, "BgBrush");
        window.SetResourceReference(Control.FontFamilyProperty, "UiFont");
        ChromeHost.Apply(window);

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
            var text = new TextBlock
            {
                Text = caption,
                FontSize = 12,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, fields.Count > 0 ? 14 : 6),
            };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            body.Children.Add(text);
        }

        foreach (var field in fields)
        {
            var label = new TextBlock
            {
                Text = field.Label,
                FontSize = 11.5,
                Margin = new Thickness(0, 0, 0, 6),
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
            body.Children.Add(label);

            var box = new TextBox
            {
                Style = (Style)window.FindResource("FieldBox"),
                Text = field.Value,
                Height = 30,
                Margin = new Thickness(0, 0, 0, field.Hint.Length > 0 ? 3 : 12),
            };
            AutomationProperties.SetName(box, field.Label);
            body.Children.Add(box);
            boxes.Add(box);

            if (field.Hint.Length > 0)
            {
                var hint = new TextBlock
                {
                    Text = field.Hint,
                    FontSize = 10.5,
                    Margin = new Thickness(0, 0, 0, 12),
                    TextWrapping = TextWrapping.Wrap,
                };
                hint.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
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
            Style = (Style)window.FindResource("FlatButton"),
            Content = "取消",
            Margin = new Thickness(0, 0, 6, 0),
        };
        cancel.SetResourceReference(Control.ForegroundProperty, "TextDimBrush");
        cancel.Click += (_, _) => window.DialogResult = false;
        buttons.Children.Add(cancel);

        var confirm = new Button
        {
            Style = (Style)window.FindResource("FlatButton"),
            Content = confirmText,
            IsDefault = true,
        };
        confirm.SetResourceReference(Control.BackgroundProperty, "AccentFillBrush");
        confirm.SetResourceReference(Control.ForegroundProperty, "TextBrush");
        confirm.Click += (_, _) => window.DialogResult = true;
        AutomationProperties.SetName(confirm, confirmText);
        buttons.Children.Add(confirm);

        // 单行输入框不吞回车,默认按钮会在回车时触发 —— 这里只处理 Esc。
        window.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.DialogResult = false;
                e.Handled = true;
            }
        };

        window.Content = root;
        window.Loaded += (_, _) =>
        {
            if (boxes.Count > 0)
            {
                boxes[0].Focus();
                boxes[0].SelectAll();
            }
        };

        if (window.ShowDialog() != true)
            return false;

        values = boxes.Select(box => box.Text.Trim()).ToArray();
        return true;
    }

    /// <summary>只有一句说明、两个按钮的确认框。危险动作把 confirmText 写成动词(删除/禁用)。</summary>
    public static bool Confirm(Window? owner, string title, string message, string confirmText = "确定") =>
        TryAsk(owner, title, message, Array.Empty<ValueField>(), out _, confirmText);
}
