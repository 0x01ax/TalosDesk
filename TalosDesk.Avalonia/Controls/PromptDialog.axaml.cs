using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace TalosDesk.Controls;

/// <summary>
/// 单值输入框(对齐 WPF 壳 Views/PromptDialog)。重命名分组、给转发规则起名都用它,
/// 免得每个场景各写一个只有一行 TextBox 的窗口。
/// </summary>
public partial class PromptDialog : Window
{
    public string Value => Input.Text?.Trim() ?? string.Empty;

    public PromptDialog()
    {
        InitializeComponent();

        // 空值没有「确定」的意义,直接禁用,省得调用方再判一遍。
        Input.TextChanged += (_, _) => OkButton.IsEnabled = Value.Length > 0;
        OkButton.IsEnabled = Value.Length > 0;

        Opened += (_, _) =>
        {
            Input.Focus();
            // 重命名时预填原名,全选后直接敲新名字就能覆盖。
            Input.SelectAll();
        };

        // 回车确定 / Esc 取消:窗口级隧道事件,焦点在输入框里也先到。
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>弹出并返回输入值;取消时返回 null。</summary>
    public static async Task<string?> AskAsync(Window owner, string title, string caption,
        string initial = "", string? confirmText = null, string hint = "")
    {
        var dialog = new PromptDialog { Title = title };
        dialog.CaptionText.Text = caption;
        dialog.Input.Text = initial;
        dialog.OkButton.Content = confirmText ?? Loc.T("确定");
        dialog.HintText.Text = hint;
        dialog.HintText.IsVisible = !string.IsNullOrWhiteSpace(hint);
        dialog.OkButton.IsEnabled = dialog.Value.Length > 0;

        return await dialog.ShowDialog<bool>(owner) ? dialog.Value : null;
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(false);
            return;
        }

        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (OkButton.IsEnabled)
                Close(true);
        }
    }

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
