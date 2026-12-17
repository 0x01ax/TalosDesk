using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace TalosDesk.Controls;

/// <summary>
/// 一层标题栏:标题 + 可选页签 + 最小化/最大化/关闭。
///
/// 宿主窗口要设 ExtendClientAreaToDecorationsHint 并配上同高的
/// ExtendClientAreaTitleBarHeightHint,否则系统那条标题栏还在,就还是两层。
/// </summary>
public partial class ChromeBar : UserControl
{
    /// <summary>标题栏上额外摆的东西(设置窗口的页签)。</summary>
    public static readonly StyledProperty<object?> ExtraProperty =
        AvaloniaProperty.Register<ChromeBar, object?>(nameof(Extra));

    public object? Extra
    {
        get => GetValue(ExtraProperty);
        set => SetValue(ExtraProperty, value);
    }

    /// <summary>要不要显示最大化/还原按钮。对话框一般不要 —— 它大小是固定的。</summary>
    public static readonly StyledProperty<bool> ShowMaximizeProperty =
        AvaloniaProperty.Register<ChromeBar, bool>(nameof(ShowMaximize), defaultValue: true);

    public bool ShowMaximize
    {
        get => GetValue(ShowMaximizeProperty);
        set => SetValue(ShowMaximizeProperty, value);
    }

    /// <summary>要不要显示最小化按钮。轻量提示框(关闭确认/消息框)不要。</summary>
    public static readonly StyledProperty<bool> ShowMinimizeProperty =
        AvaloniaProperty.Register<ChromeBar, bool>(nameof(ShowMinimize), defaultValue: true);

    public bool ShowMinimize
    {
        get => GetValue(ShowMinimizeProperty);
        set => SetValue(ShowMinimizeProperty, value);
    }

    /// <summary>要不要在标题栏显示标题文字。提醒框正文自带大标题,标题栏只留关闭键。</summary>
    public static readonly StyledProperty<bool> ShowTitleProperty =
        AvaloniaProperty.Register<ChromeBar, bool>(nameof(ShowTitle), defaultValue: true);

    public bool ShowTitle
    {
        get => GetValue(ShowTitleProperty);
        set => SetValue(ShowTitleProperty, value);
    }

    private Window? _host;

    public ChromeBar()
    {
        InitializeComponent();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == ExtraProperty && ExtraHost is not null)
            ExtraHost.Content = Extra;
        else if (change.Property == ShowMaximizeProperty && MaximizeButton is not null)
            MaximizeButton.IsVisible = ShowMaximize;
        else if (change.Property == ShowMinimizeProperty && MinimizeButton is not null)
            MinimizeButton.IsVisible = ShowMinimize;
        else if (change.Property == ShowTitleProperty && TitleText is not null)
            TitleText.IsVisible = ShowTitle;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        HookHost();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_host is not null)
        {
            _host.PropertyChanged -= OnHostPropertyChanged;
            _host = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    private void HookHost()
    {
        var host = TopLevel.GetTopLevel(this) as Window;
        if (host is null)
            return;

        if (ReferenceEquals(_host, host))
        {
            SyncTitle(host);
            UpdateMaximizeVisual();
            return;
        }

        if (_host is not null)
            _host.PropertyChanged -= OnHostPropertyChanged;

        _host = host;
        _host.PropertyChanged += OnHostPropertyChanged;

        TitleText.IsVisible = ShowTitle;
        SyncTitle(host);
        UpdateMaximizeVisual();
    }

    private void OnHostPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == Window.TitleProperty)
        {
            if (_host is not null)
                SyncTitle(_host);
        }
        else if (e.Property == Window.WindowStateProperty)
        {
            UpdateMaximizeVisual();
        }
    }

    /// <summary>标题栏上的文字跟着宿主窗口的 Title 走。</summary>
    private void SyncTitle(Window host)
    {
        if (string.IsNullOrWhiteSpace(host.Title))
            return;

        TitleText.Text = host.Title;
    }

    private void UpdateMaximizeVisual()
    {
        if (MaximizeGlyph is null || _host is null)
            return;

        var maximized = _host.WindowState == WindowState.Maximized;
        MaximizeGlyph.Data = (Geometry)this.FindResource(maximized ? "IconWinRestore" : "IconWinMax")!;
        ToolTip.SetTip(MaximizeButton, maximized ? Loc.T("还原") : Loc.T("最大化"));
    }

    private void OnBarPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_host is null)
            return;

        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;

        if (IsInsideButton(e.Source))
            return;

        if (e.ClickCount == 2 && ShowMaximize)
        {
            ToggleMaximize();
            return;
        }

        if (e.ClickCount == 2 && !ShowMaximize)
            return;

        if (_host.WindowState == WindowState.Normal)
            _host.BeginMoveDrag(e);
    }

    private void OnMinimize(object? sender, RoutedEventArgs e)
    {
        if (_host is not null)
            _host.WindowState = WindowState.Minimized;
    }

    private void OnToggleMaximize(object? sender, RoutedEventArgs e) => ToggleMaximize();

    private void ToggleMaximize()
    {
        if (_host is null)
            return;

        _host.WindowState = _host.WindowState == WindowState.Maximized
            ? WindowState.Normal
            : WindowState.Maximized;
    }

    private void OnClose(object? sender, RoutedEventArgs e) => _host?.Close();

    private static bool IsInsideButton(object? source)
    {
        var visual = source as Visual;
        while (visual is not null)
        {
            if (visual is Button)
                return true;

            visual = visual.GetVisualParent();
        }

        return false;
    }
}
