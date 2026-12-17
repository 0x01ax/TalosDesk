using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TalosDesk.Agent;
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
public sealed class TerminalPane : Grid, IAgentTerminal, IDisposable
{
    private ITerminalSession? _session;
    private bool _disposed;
    private int _connectionGeneration;

    /// <summary>建会话的工厂,存下来 —— 断开后原地重连要用同一份参数再建一次。</summary>
    private readonly Func<int, int, ITerminalSession> _open;

    /// <summary>远端会话断了、等着重连。本机 shell 退出是正常收工,不进这个状态。</summary>
    private bool _dead;

    /// <summary>断开后补在屏幕上的操作提示:回车/快捷键原地重连,历史不丢。</summary>
    private const string ReconnectHint = "\x1b[90m[回车 / Ctrl+Shift+R 原地重连 · 历史保留]\x1b[0m\r\n";

    private readonly Border _searchBar;
    private readonly TextBox _searchBox;
    private readonly TextBox _searchCount;

    public TerminalControl Terminal { get; }
    public string Title { get; }

    /// <summary>状态栏里跟在标题后面的那一小段:本机 / admin@10.0.0.1。</summary>
    public string Subtitle { get; }

    /// <summary>
    /// 是不是本机 shell。本机 shell 退出是用户自己敲了 exit,属正常收工,不用提示;
    /// SSH/Telnet/串口这些连着别人的会话,断开就是意外,得主动告诉用户。
    /// </summary>
    public bool IsLocal { get; init; }

    /// <summary>协议种类:local / ssh / telnet / serial。智能体的会话清单靠它区分。</summary>
    public string Kind { get; init; } = "local";

    public int ProcessId => _session?.ProcessId ?? 0;
    public bool IsAlive => !_disposed && _session is { IsAlive: true };

    /// <summary>最后一次收到输出的时刻。智能体靠它判断命令是不是已经吐完了。</summary>
    public DateTime LastOutputUtc { get; private set; } = DateTime.UtcNow;

    /// <summary>会话结束,参数为退出码。</summary>
    public event Action<TerminalPane, int>? Exited;

    /// <summary>断开的会话在原地重连成功了(屏幕历史保留,新输出接在后面)。</summary>
    public event Action<TerminalPane>? Revived;

    /// <summary>用户点进了这个窗格(分屏时要据此决定键盘往哪走)。</summary>
    public event Action<TerminalPane>? Activated;

    /// <summary>网格尺寸变了,状态栏据此刷新列行数。</summary>
    public event Action<TerminalPane>? GridChanged;

    /// <summary>SSH 每次认证通过都触发,重连不会再去重。非 SSH 会话永远不触发。</summary>
    public event Action<TerminalPane>? Connected;

    /// <summary>SSH 已认证连接断开时触发。</summary>
    public event Action<TerminalPane>? Disconnected;

    // ---- 前段输出观察 ----
    //
    // 设备识别只认「已经上了屏的字」:交换机的厂商横幅只出现在登录前后,
    // 串口控制台要等设备自己吐日志。所以这里把会话前几十 KB 原样留一份,
    // 分几段报出去,外面按规则表认牌子。不上屏、不改输出,纯粹旁听。

    private const int ObserveChunk = 8 * 1024;
    private const int ObserveLimit = 64 * 1024;

    private readonly StringBuilder _observed = new();
    private int _observeNext = ObserveChunk;

    /// <summary>
    /// 会话前段的原始输出(每攒够 8 KB 报一次,最多 64 KB)。
    ///
    /// 只给设备识别用:认得出就归组,认不出什么都不做。
    /// 订阅方在 UI 线程收到回调。
    /// </summary>
    public event Action<TerminalPane, string>? Observed;

    /// <summary>
    /// shell 报了当前目录(OSC 7),每次收到就转一次。
    ///
    /// 【为什么这里不做去重】
    /// 提示符每重画一次都可能重报同一个目录。去重是订阅方的事
    /// (面板只认「新目录」),在窗格这一层滤掉的话,
    /// 就分不清「重报」和「用户真的又 cd 回来了」。
    /// </summary>
    public event Action<TerminalPane, string>? WorkingDirectoryChanged;

    /// <summary>这个窗格是不是已经连上了(SSH 认证通过)。</summary>
    public bool IsConnected { get; private set; }

    /// <summary>每次 SSH 认证成功递增,标签和文件面板用它拒绝旧连接结果。</summary>
    public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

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
        _open = open;

        Terminal = new TerminalControl { Margin = new Thickness(8, 6, 8, 4) };
        Terminal.SetResourceReference(TerminalControl.BackgroundProperty, "TermBgBrush");
        Terminal.SetResourceReference(TerminalControl.ForegroundProperty, "TextBrush");
        Terminal.SetResourceReference(TerminalControl.CursorBrushProperty, "TermCursorBrush");
        Terminal.SetResourceReference(TerminalControl.SelectionBrushProperty, "TermSelectionBrush");
        Terminal.SetResourceReference(TerminalControl.MonoFontProperty, "MonoFont");

        // 字体/字号来自界面偏好,应用一次就够 —— 之后改了走 ApplyAppearance 热更新。
        TerminalAppearance.Apply(Terminal);

        // Ctrl+滚轮缩放:存进偏好,新会话/重启后继承这个字号。
        // 已开的其它窗格不强制同步 —— 逐窗格缩放是各家终端的通行行为。
        Terminal.FontSizeZoomed += size =>
        {
            AppPreferences.Instance.TerminalFontSize = size;
            AppPreferences.Instance.Save();
        };

        Terminal.Input += OnTerminalInput;
        Terminal.GridResized += OnGridResized;
        Terminal.GotKeyboardFocus += (_, _) => Activated?.Invoke(this);
        Terminal.SearchRequested += ShowSearch;

        // shell 报目录 → 转给文件面板(谁订阅谁处理,窗格自己不碰界面)。
        Terminal.WorkingDirectory += path => WorkingDirectoryChanged?.Invoke(this, path);

        Children.Add(Terminal);

        (_searchBar, _searchBox, _searchCount) = BuildSearchBar();
        Children.Add(_searchBar);

        // 建失败也进断开态(远端的话)—— 回车能重试,不用关标签重开。
        if (!Start(open) && !IsLocal)
        {
            _dead = true;
            Terminal.Feed(Encoding.UTF8.GetBytes(ReconnectHint));
        }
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
            Kind = "ssh",
            SshOptions = options,
        };

    /// <summary>清单里的主机:参数由清单加密码凑出来。</summary>
    public static TerminalPane Ssh(DeviceRecord device, string title, string password, string? keyPassphrase = null) =>
        Ssh(SshOptions.FromDevice(device, password, keyPassphrase), title);

    /// <summary>Telnet 窗格。设备侧的登录提示是它自己弹的,我们只管字节流。</summary>
    /// <param name="proxy">设备挂的代理设置,和 SSH 用同一条连路。</param>
    public static TerminalPane Telnet(string host, int port, string title, ProxyRecord? proxy = null) =>
        new(title, $"{host}:{port}",
            (cols, rows) => new TelnetSession(host, port, cols, rows, AppLog.Write, proxy))
        { Kind = "telnet" };

    /// <summary>串口窗格。一根 Console 线,设备那头是哑终端。</summary>
    public static TerminalPane Serial(string portName, int baudRate, string title) =>
        new(title, $"{portName} · {baudRate}",
            (cols, rows) => new SerialSession(portName, baudRate, cols, rows, AppLog.Write))
        { Kind = "serial" };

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

    /// <summary>是不是「远端断了、可以原地重连」的状态。</summary>
    public bool CanReconnect => !_disposed && !IsLocal && _dead;

    /// <summary>
    /// 键盘入口。断开状态下键盘不再喂给死会话:
    /// 回车 = 原地重连(历史保留,新输出接在旧记录下面),其余键忽略。
    /// </summary>
    internal void OnTerminalInput(string seq)
    {
        if (_dead && !IsLocal)
        {
            if (seq is "\r" or "\n")
                Reconnect();
            return;
        }

        _session?.Write(seq);
    }

    /// <summary>
    /// 原地重连:同一块屏幕、同一份连接参数再建一次会话。
    /// 屏幕不清 —— 断开前的输出、操作记录都留在回滚里,新会话的输出接在后面。
    /// 失败就回到断开态,回车可以再试。
    /// </summary>
    public bool Reconnect()
    {
        if (!CanReconnect)
            return false;

        _dead = false;
        IsConnected = false;
        Terminal.Feed(Encoding.UTF8.GetBytes("\x1b[90m[正在重新连接…]\x1b[0m\r\n"));

        // 旧会话先拆干净:串口还占着口、SSH 还有读线程,不拆新的建不起来。
        var old = _session;
        _session = null;
        old?.Dispose();

        if (Start(_open))
        {
            Revived?.Invoke(this);
            return true;
        }

        _dead = true;
        Terminal.Feed(Encoding.UTF8.GetBytes(ReconnectHint));
        return false;
    }

    /// <summary>屏幕最后几行的文本。</summary>
    public string ScreenText(int lines) => Terminal.GetText(lines);

    /// <summary>
    /// 智能体工具层的输出钩子:直接转发终端控件的同名事件。
    /// 工具只需面 IAgentTerminal,不必知道这里是哪个终端控件。
    /// </summary>
    public event Action<string>? TextWritten
    {
        add => Terminal.TextWritten += value;
        remove => Terminal.TextWritten -= value;
    }

    // ---- 会话日志录制 ----

    private SessionRecorder? _recorder;

    /// <summary>是不是正在把会话录到文件。</summary>
    public bool IsRecording => _recorder is { IsRecording: true };

    /// <summary>正在录的文件路径;没在录是 null。状态栏拿它明示录到哪。</summary>
    public string? RecordingPath => _recorder?.FilePath;

    /// <summary>
    /// 会话日志录制开关:开录返回文件路径,停录返回 null。
    /// 录的是可打印文本(VT 序列不进日志)。targetPath 是用户挑的文件,
    /// 不给就落默认目录 session-logs、默认名「标题-时间.log」。
    /// 重连不中断录制:同一窗格同一份文件,新输出接在旧记录后面。
    /// </summary>
    public string? ToggleRecording(string? targetPath = null)
    {
        if (IsRecording)
        {
            Terminal.TextWritten -= OnLoggedText;
            _recorder!.Stop();
            AppLog.Write($"会话日志停录 {Title}");
            return null;
        }

        _recorder ??= new SessionRecorder();
        var path = targetPath is null
            ? _recorder.Start(Title)
            : _recorder.StartFile(targetPath, Title);
        Terminal.TextWritten += OnLoggedText;
        AppLog.Write($"会话日志开录 {Title} → {path}");
        return path;
    }

    private void OnLoggedText(string text) => _recorder?.Write(text);

    // ---- 查找 ----

    /// <summary>
    /// 查找条:浮在右上角,不占网格。
    ///
    /// 不能让它把 Terminal 的边距顶下来 —— 那块一改网格尺寸就变,会话跟着 resize,
    /// 光标和正在跑的命令会被重排一次。所以是浮层,盖住右上角几个字也无妨。
    /// </summary>
    private (Border Bar, TextBox Box, TextBox Count) BuildSearchBar()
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

        var count = SelectableText.Plain("", 11.5, "TextDimBrush", wrap: false);
        count.VerticalAlignment = VerticalAlignment.Center;
        count.MinWidth = 36;
        count.Margin = new Thickness(10, 0, 4, 0);
        count.TextAlignment = TextAlignment.Center;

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
        row.Children.Add(GlyphButton("M4.6,9.4 L8,6 L11.4,9.4", "上一个 · Shift+Enter", () => StepSearch(-1)));
        row.Children.Add(GlyphButton("M4.6,6.6 L8,10 L11.4,6.6", "下一个 · Enter", () => StepSearch(1)));
        row.Children.Add(GlyphButton("M4.5,4.5 L11.5,11.5 M11.5,4.5 L4.5,11.5", "关闭 · Esc", HideSearch));

        var bar = new Border
        {
            Background = (Brush)FindResource("BgElevBrush"),
            BorderBrush = (Brush)FindResource("LineStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(2),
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

    private bool Start(Func<int, int, ITerminalSession> open)
    {
        var (cols, rows) = Terminal.GridSize;
        ITerminalSession sess;
        try
        {
            sess = open(cols, rows);
        }
        catch (Exception ex)
        {
            AppLog.Write($"打开会话 {Title} 失败: {ex}");
            Terminal.Feed(Encoding.UTF8.GetBytes($"打开会话失败: {ex.Message}\r\n"));
            return false;
        }

        _session = sess;

        sess.Output += bytes => Dispatcher.InvokeAsync(() =>
        {
            // 重连后旧会话的余字节不再上屏,免得污染新画面。
            if (!ReferenceEquals(_session, sess))
                return;
            LastOutputUtc = DateTime.UtcNow;
            Observe(bytes);
            Terminal.Feed(bytes);
        });
        sess.Exited += code => Dispatcher.InvokeAsync(() =>
        {
            // 自己 Dispose(用户关标签)也会把会话拆掉、触发 Exited ——
            // 那是正常收工不是断开, disposed 之后不再往外报,免得弹假警报。
            // 重连时主动拆旧会话也会触发 Exited:不是当前会话的退出一律不认。
            if (_disposed || !ReferenceEquals(_session, sess))
                return;

            if (!IsLocal)
            {
                _dead = true;
                if (IsConnected)
                {
                    IsConnected = false;
                    Disconnected?.Invoke(this);
                }
                Terminal.Feed(Encoding.UTF8.GetBytes(ReconnectHint));
            }

            Exited?.Invoke(this, code);
        });

        // 【把 SSH 的「认证通过」转发出去】
        //
        // 文件面板要等认证过了才去探 SFTP。这个信号来自会话对象,
        // 这里转一层,外面就不必知道 SshSession 的存在了。
        if (sess is SshSession ssh)
        {
            ssh.Connected += () =>
            {
                var generation = ssh.ConnectionGeneration;
                Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || !ReferenceEquals(_session, sess) ||
                        !ssh.IsAuthenticated || generation != ssh.ConnectionGeneration)
                        return;
                    IsConnected = true;
                    Interlocked.Increment(ref _connectionGeneration);
                    Connected?.Invoke(this);
                });
            };
            ssh.Disconnected += () =>
            {
                var generation = ssh.ConnectionGeneration;
                Dispatcher.InvokeAsync(() =>
                {
                    if (_disposed || !ReferenceEquals(_session, sess) ||
                        generation > ConnectionGeneration)
                        return;
                    if (!IsConnected)
                        return;
                    IsConnected = false;
                    Disconnected?.Invoke(this);
                });
            };
        }

        AppLog.Write($"会话启动 {Title} ({Subtitle}) pid={sess.ProcessId} {cols}x{rows}");
        return true;
    }

    /// <summary>
    /// 攒前段输出并分段报给订阅方。
    ///
    /// 【为什么一直攒,不管有没有人订阅】
    /// 订阅是在窗格建好之后才挂上的,而串口/交换机的横幅可能来得极快。
    /// 先攒着,等订阅方来了下一段就能报出完整前文,不会漏掉开头的牌子。
    /// 攒到 64 KB 就封顶:这是识别用的旁听,不是会话日志。
    /// </summary>
    private void Observe(byte[] bytes)
    {
        if (IsLocal || _observed.Length >= ObserveLimit)
            return;

        _observed.Append(Encoding.UTF8.GetString(bytes));
        if (_observed.Length < _observeNext || Observed is null)
            return;

        _observeNext = _observed.Length + ObserveChunk;
        Observed.Invoke(this, _observed.ToString());
    }

    private static ITerminalSession CreateLocalSession(string kind, int cols, int rows)
    {
        var (exe, args) = kind == "cmd"
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), "")
            : (ResolvePowerShell(), LocalShellArgs());

        return new ConPtySession($"\"{exe}\" {args}".TrimEnd(), HomeDirectory(), cols, rows);
    }

    /// <summary>
    /// PowerShell 启动参数:注入启动脚本,装上 telnet 这类系统默认没有的命令
    /// (Windows 的 telnet.exe 要管理员开可选功能,用户机器上多半没有)。
    /// -NoExit 让脚本跑完留在交互 shell;脚本写不进时退回裸启动,核心体验不受影响。
    /// </summary>
    private static string LocalShellArgs()
    {
        var profile = Net.ShellBridge.ProfilePath;
        return File.Exists(profile)
            ? $"-NoLogo -NoProfile -NoExit -ExecutionPolicy Bypass -File \"{profile}\""
            : "-NoLogo -NoProfile";
    }

    private static ITerminalSession OpenSsh(SshOptions options, int cols, int rows)
    {
        return new SshSession(options.ToConnectOptions(cols, rows), AppLog.Write);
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
        if (IsConnected)
        {
            IsConnected = false;
            Disconnected?.Invoke(this);
        }
        Terminal.TextWritten -= OnLoggedText;
        _recorder?.Stop();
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
