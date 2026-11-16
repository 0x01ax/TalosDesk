using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Terminal;
using ShapePath = System.Windows.Shapes.Path;

namespace TalosDesk.Sessions;

/// <summary>
/// 一个终端窗格:一块屏幕 + 一个会话。
///
/// 会话来自外面传进来的工厂 —— 本机 shell 直接起 ConPTY,SSH 则是连远端,
/// 窗格自己只负责把字节喂给屏幕、把键盘送回会话。
///
/// 会话生命周期归窗格自己管:标签切换、分屏、关窗都只是把它从可视树上摘下来,
/// 谁建的谁负责 Dispose,不靠窗口去记一堆引用。
/// </summary>
public sealed class TerminalPane : Grid, IDisposable
{
    private ITerminalSession? _session;
    private bool _disposed;

    private readonly Border _searchBar;
    private readonly TextBox _searchBox;
    private readonly TextBlock _searchCount;

    public TerminalControl Terminal { get; }
    public string Title { get; }

    /// <summary>状态栏里跟在标题后面的那一小段:本机 / admin@10.0.0.1。</summary>
    public string Subtitle { get; }

    /// <summary>
    /// 是不是本机 shell。本机 shell 退出是用户自己敲了 exit,属正常收工,不用提示;
    /// SSH/Telnet/串口这些连着别人的会话,断开就是意外,得主动告诉用户。
    /// </summary>
    public bool IsLocal { get; init; }

    public int ProcessId => _session?.ProcessId ?? 0;
    public bool IsAlive => !_disposed && _session is { IsAlive: true };

    /// <summary>最后一次收到输出的时刻。智能体靠它判断命令是不是已经吐完了。</summary>
    public DateTime LastOutputUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>会话结束,参数为退出码。</summary>
    public event Action<TerminalPane, int>? Exited;

    /// <summary>用户点进了这个窗格(分屏时要据此决定键盘往哪走)。</summary>
    public event Action<TerminalPane>? Activated;

    /// <summary>网格尺寸变了,状态栏据此刷新列行数。</summary>
    public event Action<TerminalPane>? GridChanged;

    /// <summary>SSH 认证通过时触发一次。非 SSH 会话永远不触发。</summary>
    public event Action<TerminalPane>? Connected;

    /// <summary>这个窗格是不是已经连上了(SSH 认证通过)。</summary>
    public bool IsConnected { get; private set; }

    /// <summary>
    /// 这个会话的 SSH 连接参数。
    ///
    /// 【为什么存在窗格上】
    /// SFTP 文件面板要自己再开一条连接去拉远端目录,那条连接必须用
    /// **和终端完全一样的凭据**。参数在连上之前就已经定了(连接的那一刻),
    /// 所以存在窗格上,等「认证通过」的信号到了再用。
    ///
    /// 本机 shell、Telnet、串口这些没有 SSH 的会话,这里是 null。
    /// </summary>
    public SshOptions? SshOptions { get; private set; }

    /// <summary>
    /// 底下的会话对象。
    ///
    /// 【为什么暴露出去】
    /// SFTP 文件面板要等「认证通过」这个信号,才能去试远端的 SFTP 子系统。
    /// 那个信号只有 <see cref="SshSession"/> 有,所以这里把会话原样交出去。
    ///
    /// 非 SSH 的会话(本机 shell、Telnet、串口)这里拿到的是 null。
    /// </summary>
    public ITerminalSession? Session => _session;

    /// <param name="open">建会话。参数是初始网格尺寸,失败时自己抛,窗格会把错误打到屏幕上。</param>
    public TerminalPane(string title, string subtitle, Func<int, int, ITerminalSession> open)
    {
        Title = title;
        Subtitle = subtitle;

        Terminal = new TerminalControl { Margin = new Thickness(8, 6, 8, 4) };
        Terminal.SetResourceReference(TerminalControl.BackgroundProperty, "TermBgBrush");
        Terminal.SetResourceReference(TerminalControl.ForegroundProperty, "TextBrush");
        Terminal.SetResourceReference(TerminalControl.CursorBrushProperty, "TermCursorBrush");
        Terminal.SetResourceReference(TerminalControl.SelectionBrushProperty, "TermSelectionBrush");
        Terminal.SetResourceReference(TerminalControl.MonoFontProperty, "MonoFont");

        // 字体/字号来自界面偏好,应用一次就够 —— 之后改了走 ApplyAppearance 热更新。
        TerminalAppearance.Apply(Terminal);

        Terminal.Input += seq => _session?.Write(seq);
        Terminal.GridResized += OnGridResized;
        Terminal.GotKeyboardFocus += (_, _) => Activated?.Invoke(this);
        Terminal.SearchRequested += ShowSearch;

        Children.Add(Terminal);

        (_searchBar, _searchBox, _searchCount) = BuildSearchBar();
        Children.Add(_searchBar);

        Start(open);
    }

    /// <summary>本机 shell 窗格。</summary>
    public static TerminalPane Local(string kind, string title) =>
        new(title, "本机", (cols, rows) => CreateLocalSession(kind, cols, rows)) { IsLocal = true };

    /// <summary>SSH 设备窗格。分屏时这个工厂会被再调一次,等于重开一条连接。</summary>
    /// <summary>SSH 窗格:用统一的那份连接参数。</summary>
    /// <param name="options">连接参数。终端和 SFTP 面板共用它。</param>
    public static TerminalPane Ssh(SshOptions options, string title) =>
        new(title, $"{options.User}@{options.Host}:{options.Port}",
            (cols, rows) => OpenSsh(options, cols, rows))
        {
            SshOptions = options,
        };

    /// <summary>清单里的主机:参数由清单加口令凑出来。</summary>
    public static TerminalPane Ssh(DeviceRecord device, string title, string password) =>
        Ssh(SshOptions.FromDevice(device, password), title);

    /// <summary>Telnet 窗格。设备侧的登录提示是它自己弹的,我们只管字节流。</summary>
    /// <param name="proxy">设备挂的代理档,和 SSH 用同一条连路。</param>
    public static TerminalPane Telnet(string host, int port, string title, ProxyRecord? proxy = null) =>
        new(title, $"{host}:{port}",
            (cols, rows) => new TelnetSession(host, port, cols, rows, AppLog.Write, proxy));

    /// <summary>串口窗格。一根 Console 线,设备那头是哑终端。</summary>
    public static TerminalPane Serial(string portName, int baudRate, string title) =>
        new(title, $"{portName} · {baudRate}",
            (cols, rows) => new SerialSession(portName, baudRate, cols, rows, AppLog.Write));

    /// <summary>键盘焦点交给本窗格。切换标签/分屏后都走这里。</summary>
    public void FocusTerminal() => Terminal.Focus();

    /// <summary>当前选中的文本(没有选中就是空串)。</summary>
    public string GetSelectedText() => Terminal.GetSelectedText();

    /// <summary>
    /// 重新套用界面偏好(字体、字号、ANSI 调色板)。
    ///
    /// 设置页改了之后要立刻生效,不用重开会话 —— 换字号会重算网格,
    /// 但会话内容不动,正在跑的命令也不会被打断。
    /// </summary>
    public void ApplyAppearance() => TerminalAppearance.Apply(Terminal);

    /// <summary>把文本写进会话(命令回显、粘贴都以这个入口)。</summary>
    public void Send(string text) => _session?.Write(text);

    /// <summary>屏幕最后几行的文本。</summary>
    public string ScreenText(int lines) => Terminal.GetText(lines);

    // ---- 查找 ----

    /// <summary>
    /// 查找条:浮在右上角,不占网格。
    ///
    /// 不能让它把 Terminal 的边距顶下来 —— 那块一改网格尺寸就变,会话跟着 resize,
    /// 光标和正在跑的命令会被重排一次。所以是浮层,盖住右上角几个字也无妨。
    /// </summary>
    private (Border Bar, TextBox Box, TextBlock Count) BuildSearchBar()
    {
        var magnifier = new ShapePath
        {
            Data = (Geometry)FindResource("IconSearch"),
            Stroke = (Brush)FindResource("TextFaintBrush"),
            StrokeThickness = 1.3,
            Width = 14,
            Height = 14,
            Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 8, 0),
        };

        var box = new TextBox
        {
            Width = 190,
            Style = (Style)FindResource("FieldBox"),
            Padding = new Thickness(6, 3, 6, 3),
        };
        box.TextChanged += (_, _) => ApplySearch(box.Text);
        box.PreviewKeyDown += OnSearchKeyDown;

        var count = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            MinWidth = 36,
            Margin = new Thickness(10, 0, 4, 0),
            TextAlignment = TextAlignment.Center,
            FontSize = 11.5,
            Foreground = (Brush)FindResource("TextDimBrush"),
        };

        Button GlyphButton(string data, string tip, Action onClick)
        {
            var button = new Button
            {
                Style = (Style)FindResource("ChromeButton"),
                ToolTip = tip,
                Content = new ShapePath
                {
                    Data = Geometry.Parse(data),
                    Stroke = (Brush)FindResource("TextDimBrush"),
                    StrokeThickness = 1.3,
                    StrokeStartLineCap = PenLineCap.Round,
                    StrokeEndLineCap = PenLineCap.Round,
                    Width = 16,
                    Height = 16,
                },
            };
            button.Click += (_, _) => onClick();
            return button;
        }

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(magnifier);
        row.Children.Add(box);
        row.Children.Add(count);
        row.Children.Add(GlyphButton("M4.6,9.4 L8,6 L11.4,9.4", "上一个 (Shift+Enter)", () => StepSearch(-1)));
        row.Children.Add(GlyphButton("M4.6,6.6 L8,10 L11.4,6.6", "下一个 (Enter)", () => StepSearch(1)));
        row.Children.Add(GlyphButton("M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5", "关闭 (Esc)", HideSearch));

        var bar = new Border
        {
            Background = (Brush)FindResource("BgElevBrush"),
            BorderBrush = (Brush)FindResource("LineStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(9, 5, 4, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 10, 16, 0),
            Visibility = Visibility.Collapsed,
            Child = row,
        };

        return (bar, box, count);
    }

    /// <summary>打开查找条。</summary>
    public void ShowSearch()
    {
        // 选中的单行文本直接带进来:选一个 IP 或错号按 Ctrl+F 是最常见的用法。
        var selected = Terminal.GetSelectedText().Trim();
        if (selected.Length > 0 && !selected.Contains('\n'))
            _searchBox.Text = selected;

        _searchBar.Visibility = Visibility.Visible;
        _searchBox.Focus();
        _searchBox.SelectAll();
        ApplySearch(_searchBox.Text);
    }

    private void HideSearch()
    {
        _searchBar.Visibility = Visibility.Collapsed;
        Terminal.ClearSearch();
        Terminal.Focus();
    }

    private void ApplySearch(string query) => _searchCount.Text = FormatCount(Terminal.Search(query));

    private void StepSearch(int delta) => _searchCount.Text = FormatCount(Terminal.StepSearch(delta));

    private static string FormatCount((int Index, int Total) status) =>
        status.Total == 0 ? "-" : $"{status.Index + 1}/{status.Total}";

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Escape:
                HideSearch();
                e.Handled = true;
                break;
            case Key.Enter:
                StepSearch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
                e.Handled = true;
                break;
        }
    }

    private void Start(Func<int, int, ITerminalSession> open)
    {
        var (cols, rows) = Terminal.GridSize;
        try
        {
            _session = open(cols, rows);
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开会话 {Title} 失败: {ex}");
            Terminal.Feed(Encoding.UTF8.GetBytes($"打开会话失败: {ex.Message}\r\n"));
            return;
        }

        _session.Output += bytes => Dispatcher.InvokeAsync(() =>
        {
            LastOutputUtc = DateTime.UtcNow;
            Terminal.Feed(bytes);
        });
        _session.Exited += code => Dispatcher.InvokeAsync(() =>
        {
            // 自己 Dispose(用户关标签)也会把会话拆掉、触发 Exited ——
            // 那是正常收工不是断开, disposed 之后不再往外报,免得弹假警报。
            if (!_disposed)
                Exited?.Invoke(this, code);
        });

        // 【把 SSH 的「认证通过」转发出去】
        //
        // 文件面板要等认证过了才去探 SFTP。这个信号来自会话对象,
        // 这里转一层,外面就不必知道 SshSession 的存在了。
        if (_session is SshSession ssh)
        {
            ssh.Connected += () => Dispatcher.InvokeAsync(() =>
            {
                IsConnected = true;
                Connected?.Invoke(this);
            });
        }

        AppLog.Write($"会话启动 {Title} ({Subtitle}) pid={_session.ProcessId} {cols}x{rows}");
    }

    private static ITerminalSession CreateLocalSession(string kind, int cols, int rows)
    {
        var (exe, args) = kind == "cmd"
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), "")
            : (ResolvePowerShell(), "-NoLogo -NoProfile");

        return new ConPtySession($"\"{exe}\" {args}".TrimEnd(), HomeDirectory(), cols, rows);
    }

    private static ITerminalSession OpenSsh(SshOptions options, int cols, int rows)
    {
        var session = new SshSession(options.ToConnectOptions(cols, rows), AppLog.Write);
        session.HostKeyLearned += fingerprint => KnownHosts.Set(options.Host, options.Port, fingerprint);
        return session;
    }

    private void OnGridResized(int cols, int rows)
    {
        _session?.Resize(cols, rows);
        GridChanged?.Invoke(this);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session?.Dispose();
        _session = null;
    }

    private static string ResolvePowerShell()
    {
        // PowerShell 7 若在,优先用它:ConPTY 下它对 ANSI 与宽字符的处理更稳。
        var pwsh = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            "PowerShell", "7", "pwsh.exe");
        if (File.Exists(pwsh))
            return pwsh;

        return Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    }

    private static string HomeDirectory()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return string.IsNullOrEmpty(home) ? Environment.CurrentDirectory : home;
    }
}
