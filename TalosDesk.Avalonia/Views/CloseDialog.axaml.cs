using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace TalosDesk.Views;

/// <summary>点 × 之后选了哪一条。</summary>
public enum CloseIntent
{
    /// <summary>不关了。</summary>
    Cancel,

    /// <summary>收进状态栏图标,进程和会话都留着。</summary>
    Tray,

    /// <summary>退出:关掉所有会话、隧道。</summary>
    Exit,
}

/// <summary>
/// 点 × 时问一句:退出,还是收进状态栏图标?
///
/// 【为什么把这句话问在关上】主窗口经常只是「留着后面还要用」,
/// 真正在用的是分离出去的会话窗口。一按 × 就把整棵会话树拆掉太狠;
/// 可反过来「× 一律只是收起」又让想退出的人找不到出口。问一次,两条路都在明面上。
/// </summary>
public sealed partial class CloseDialog : Window
{
    public CloseIntent Intent { get; private set; }

    // 构造函数公开是 XAML 加载器的要求;唯一的入口仍是 AskAsync()。
    public CloseDialog()
    {
        InitializeComponent();

        BodyText.Text =
            "退出会关掉全部会话、隧道和文件传输;" +
            "收起到状态栏图标则让它们继续在后台跑,桌面上只留分离出去的会话窗口。";

        // Esc 等于取消:关窗这件事本来就需要一次明确的表态。
        AddHandler(KeyDownEvent, OnDialogKeyDown, RoutingStrategies.Tunnel);

        // 焦点先落在「收起」上:回车=继续干活,想退出得专门去点。
        Opened += (_, _) => TrayButton.Focus();
    }

    /// <summary>弹出并返回选择;关掉对话框(或按 Esc)算取消。</summary>
    public static async Task<CloseIntent> AskAsync(Window owner)
    {
        var dialog = new CloseDialog();
        return await dialog.ShowDialog<bool>(owner) ? dialog.Intent : CloseIntent.Cancel;
    }

    private void OnDialogKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
            return;

        e.Handled = true;
        Close(false);
    }

    private void OnExit(object? sender, RoutedEventArgs e)
    {
        Intent = CloseIntent.Exit;
        Close(true);
    }

    private void OnTray(object? sender, RoutedEventArgs e)
    {
        Intent = CloseIntent.Tray;
        Close(true);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);
}
