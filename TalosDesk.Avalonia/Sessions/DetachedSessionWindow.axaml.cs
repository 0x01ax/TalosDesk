using Avalonia.Controls;
using Avalonia.Interactivity;

namespace TalosDesk.Sessions;

/// <summary>
/// 独立出来的会话窗口(对齐 WPF 壳 Sessions/DetachedSessionWindow.cs)。
///
/// 【关键:会话本身不会重建】
/// 剥离只是把 <see cref="SessionTab.Root"/> 这个 UI 元素从主窗口挪到这个窗口里。
/// 底层连接、终端缓冲区、远端会话全都还是原来那一份 —— 所以会话不会断,
/// 屏幕上的内容也不会闪一下重来。
///
/// 收回主窗口是另一件事:标题栏「收回主窗口」按钮、左树会话行、菜单栏都能收 ——
/// 关这个窗口(×)不等于收回,而是连会话一起结束(见 MainWindow.DetachTab 的 Closed 回调)。
/// </summary>
public partial class DetachedSessionWindow : Window
{
    /// <summary>用户点了标题栏的「收回主窗口」:不关会话,把画面搬回主窗口。</summary>
    public event Action? ReattachRequested;

    /// <summary>XAML 编译器要求公开无参构造;窗口实际用下面带会话的重载创建。</summary>
    public DetachedSessionWindow()
    {
        InitializeComponent();
    }

    public DetachedSessionWindow(SessionTab tab) : this()
    {
        Title = tab.Title;

        // 会话的内容挂进来。SessionTab.Root 只能有一个父节点,
        // 挪走之前主窗口那边会先把它摘掉(见 MainWindow.DetachTab)。
        SessionHost.Children.Add(tab.Root);

        Opened += (_, _) =>
        {
            tab.FocusActive();
            Focus();
        };
    }

    private void OnReattach(object? sender, RoutedEventArgs e) => ReattachRequested?.Invoke();

    /// <summary>把会话内容从这个窗口摘走(收回主窗口 / 关会话时用)。</summary>
    public void DetachContent()
    {
        // UIElementCollection 没有 RemoveAll,只能一个个摘。
        foreach (var child in SessionHost.Children.ToList())
            SessionHost.Children.Remove(child);
    }
}
