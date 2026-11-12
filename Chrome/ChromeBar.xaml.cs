using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TalosDesk.Chrome;

/// <summary>
/// 一层标题栏:标题 + 可选页签 + 最小化/最大化/关闭。
///
/// 宿主窗口要设 <c>WindowStyle="None"</c> 并配上 <c>WindowChrome</c>,
/// 否则系统那条标题栏还在,就还是两层。
/// </summary>
public partial class ChromeBar : UserControl
{
    /// <summary>标题栏上额外摆的东西(设置窗口的页签)。</summary>
    public static readonly DependencyProperty ExtraProperty = DependencyProperty.Register(
        nameof(Extra), typeof(object), typeof(ChromeBar),
        new PropertyMetadata(null));

    public object? Extra
    {
        get => GetValue(ExtraProperty);
        set => SetValue(ExtraProperty, value);
    }

    /// <summary>要不要显示最大化/还原按钮。对话框一般不要 —— 它大小是固定的,给了也用不上。</summary>
    public static readonly DependencyProperty ShowMaximizeProperty = DependencyProperty.Register(
        nameof(ShowMaximize), typeof(bool), typeof(ChromeBar),
        new PropertyMetadata(true));

    public bool ShowMaximize
    {
        get => (bool)GetValue(ShowMaximizeProperty);
        set => SetValue(ShowMaximizeProperty, value);
    }

    public ChromeBar()
    {
        InitializeComponent();

        // 标题和最大化图标都跟着宿主窗口走。
        Loaded += (_, _) => HookHost();
    }

    private Window? _host;

    private void HookHost()
    {
        var host = FindHost();
        if (host is null)
            return;

        if (ReferenceEquals(_host, host))
        {
            SyncTitle(host);
            return;
        }

        if (_host is not null)
            _host.StateChanged -= OnHostStateChanged;

        _host = host;
        _host.StateChanged += OnHostStateChanged;

        SyncTitle(host);
        UpdateMaximizeVisual();
    }

    /// <summary>
    /// 标题栏上的文字跟着宿主窗口的 <c>Title</c> 走。
    ///
    /// 窗口标题只有一处定义(窗口自己的 Title 属性),代码里改标题时这栏自动跟着变,
    /// 不会出现「窗口叫 A、标题栏写着 B」这种两处都要改的麻烦。
    /// </summary>
    private void SyncTitle(Window host)
    {
        if (string.IsNullOrWhiteSpace(host.Title))
            return;

        TitleText.Text = host.Title;
    }

    /// <summary>往上找带窗口外壳的那个窗口(自己,或者 Owner)。</summary>
    private Window? FindHost() => Window.GetWindow(this);

    private void OnHostStateChanged(object? sender, EventArgs e) => UpdateMaximizeVisual();

    private void UpdateMaximizeVisual()
    {
        if (MaximizeGlyph is null || _host is null)
            return;

        var maximized = _host.WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = (Geometry)FindResource(
            maximized ? "IconWinRestore" : "IconWinMax");
        MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
    }

    private void OnMinimize(object sender, RoutedEventArgs e)
    {
        if (_host is not null)
            _host.WindowState = WindowState.Minimized;
    }

    private void OnToggleMaximize(object sender, RoutedEventArgs e)
    {
        if (_host is null)
            return;

        _host.WindowState = _host.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnClose(object sender, RoutedEventArgs e) => _host?.Close();
}
