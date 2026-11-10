using System.Windows;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// 单值输入框。SFTP 的重命名 / 新建目录、转发规则的命名都用它,
/// 免得每个场景各写一个只有一行 TextBox 的窗口。
/// </summary>
public partial class PromptDialog : Window
{
    public string Value => Input.Text.Trim();

    private PromptDialog(string title, string caption, string initial, string confirmText, string hint)
    {
        InitializeComponent();

        Title = title;
        CaptionText.Text = caption;
        Input.Text = initial;
        OkButton.Content = confirmText;

        HintText.Text = hint;
        HintText.Visibility = string.IsNullOrWhiteSpace(hint) ? Visibility.Collapsed : Visibility.Visible;

        // 空值没有「确定」的意义,直接禁用,省得调用方再判一遍。
        Input.TextChanged += (_, _) => OkButton.IsEnabled = Value.Length > 0;
        OkButton.IsEnabled = Value.Length > 0;

        Loaded += (_, _) =>
        {
            Input.Focus();
            // 重命名时预填原名,全选后直接敲新名字就能覆盖。
            Input.SelectAll();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        DarkTitleBar.Apply(this);
    }

    private void OnConfirm(object sender, RoutedEventArgs e) => DialogResult = true;

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;

    /// <summary>弹出并返回输入值;取消时返回 null。</summary>
    public static string? Ask(Window? owner, string title, string caption,
        string initial = "", string confirmText = "确定", string hint = "")
    {
        var dialog = new PromptDialog(title, caption, initial, confirmText, hint) { Owner = owner };
        return dialog.ShowDialog() == true ? dialog.Value : null;
    }
}
