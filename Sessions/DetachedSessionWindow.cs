using System.Windows;
using System.Windows.Controls;
using TalosDesk.Chrome;
using TalosDesk.Sessions;

namespace TalosDesk.Sessions;

/// <summary>
/// 独立出来的会话窗口。
///
/// 用途:把正在跑的会话从主窗口「剥离」出来,单独占一个窗口 ——
/// 就像浏览器把标签撕下来、或者 PuTTY 单独开一个连接窗口那样,
/// 用户可以把它拖到另一块屏幕上,干别的事时它还在后台跑着。
///
/// 【★ 关键:会话本身不会重建】
/// 剥离只是把 <see cref="SessionTab.Root"/> 这个 UI 元素从主窗口挪到这个窗口里。
/// 底层连接、终端缓冲区、远端会话全都还是原来那一份 —— 所以会话不会断,
/// 屏幕上的内容也不会闪一下重来。
///
/// 收回主窗口是另一件事:标题栏「收回主窗口」按钮、左树会话行、菜单栏都能收 ——
/// 关这个窗口(×)不等于收回,而是连会话一起结束(见 MainWindow.DetachTab 的 Closed 回调)。
/// </summary>
public sealed class DetachedSessionWindow : Window
{
    private readonly Grid _host = new();

    /// <summary>用户点了标题栏的「收回主窗口」:不关会话,把画面搬回主窗口。</summary>
    public event Action? ReattachRequested;

    public DetachedSessionWindow(SessionTab tab)
    {
        Title = tab.Title;
        Width = 980;
        Height = 640;
        MinWidth = 420;
        MinHeight = 280;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        Background = (System.Windows.Media.Brush)FindResource("BgBrush");
        FontFamily = (System.Windows.Media.FontFamily)FindResource("UiFont");

        // 单层外壳:自绘标题栏,不要系统那条。
        ChromeHost.Apply(this, resizable: true);

        // 独立窗口也得挂主题,不然它停在应用级的那套旧颜色上。
        ThemeController.Attach(this);

        // 【注意】标题栏只能挂在一个父节点上。
        // 之前这里先往 _host 里塞了一份 bar,后面又往 root 里塞一份 —— 同一个元素挂两次,
        // 第二次就抛「指定的元素已经是另一个元素的逻辑子级」。
        // 标题栏归 root 第 0 行,_host 只装下面的会话画面。
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        var bar = new ChromeBar();
        Grid.SetRow(bar, 0);
        Grid.SetRow(_host, 1);
        root.Children.Add(bar);
        root.Children.Add(_host);

        // 【收回主窗口:标题栏上的明确入口】
        //
        // 关窗口(×)= 连会话一起关;想不关会话、把画面搬回主窗口,点这个按钮。
        // 旧版它点不动是因为 Extra 落在 WindowChrome 拖动区里(没标命中豁免),
        // 现在 ExtraHost 标了 IsHitTestVisibleInChrome,按钮真正可点。
        var back = new Button
        {
            Style = (Style)FindResource("ChromeButton"),
            Content = new TextBlock { Text = "收回主窗口" },
            Margin = new Thickness(0, 0, 12, 0),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "不关闭会话,把画面搬回主窗口标签栏",
        };
        ((TextBlock)back.Content).SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        back.Click += (_, _) => ReattachRequested?.Invoke();
        bar.Extra = back;

        Content = root;

        // 会话的内容挂进来。SessionTab.Root 只能有一个父节点,
        // 挪走之前主窗口那边会先把它摘掉(见 MainWindow.DetachTab)。
        _host.Children.Add(tab.Root);

        Loaded += (_, _) =>
        {
            tab.FocusActive();
            Focus();
        };
    }

    /// <summary>把会话内容从这个窗口摘走(收回主窗口时用)。</summary>
    public void DetachContent()
    {
        // UIElementCollection 没有 RemoveAll,只能一个个摘。
        foreach (var child in _host.Children.Cast<UIElement>().ToList())
            _host.Children.Remove(child);
    }
}
