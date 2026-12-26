using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TalosDesk.Controls;

/// <summary>轻量确认对话框:标题栏 + 可滚动正文 + 取消/确定。返回 true 表示用户点了确定。</summary>
public partial class ConfirmDialog : Window
{
    public ConfirmDialog()
    {
        InitializeComponent();
    }

    public static async Task<bool> AskAsync(Window owner, string title, string text, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var dialog = new ConfirmDialog { Title = title };
        dialog.BodyText.Text = text;
        using var registration = token.Register(() => Avalonia.Threading.Dispatcher.UIThread.Post(() => dialog.Close(false)));
        return await dialog.ShowDialog<bool>(owner);
    }

    private void OnOk(object? sender, RoutedEventArgs e) => Close(true);

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
