using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TalosDesk.Controls;

/// <summary>轻量对话框:标题栏 + 可滚动正文 + 一个「确定」按钮。</summary>
public partial class MessageDialog : Window
{
    public MessageDialog()
    {
        InitializeComponent();
    }

    /// <summary>以模态方式弹出一个纯文字对话框。</summary>
    public static async Task ShowAsync(Window owner, string title, string text)
    {
        var dialog = new MessageDialog { Title = title };
        dialog.BodyText.Text = text;
        await dialog.ShowDialog(owner);
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close();
}
