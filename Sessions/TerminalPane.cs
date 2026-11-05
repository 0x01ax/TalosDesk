using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Terminal;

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

    public TerminalControl Terminal { get; }
    public string Title { get; }

    /// <summary>状态栏里跟在标题后面的那一小段:本机 / admin@10.0.0.1。</summary>
    public string Subtitle { get; }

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

        Terminal.Input += seq => _session?.Write(seq);
        Terminal.GridResized += OnGridResized;
        Terminal.GotKeyboardFocus += (_, _) => Activated?.Invoke(this);

        Children.Add(Terminal);
        Start(open);
    }

    /// <summary>本机 shell 窗格。</summary>
    public static TerminalPane Local(string kind, string title) =>
        new(title, "本机", (cols, rows) => CreateLocalSession(kind, cols, rows));

    /// <summary>SSH 设备窗格。分屏时这个工厂会被再调一次,等于重开一条连接。</summary>
    public static TerminalPane Ssh(DeviceRecord device, string title, string password) =>
        new(title, $"{device.Target}:{device.Port}",
            (cols, rows) => OpenSsh(device.Host, device.Port, device.User, password, device.KeyPath, device.VerifyHostKey, cols, rows));

    /// <summary>临时会话:不依赖设备清单,参数由「手动连接」对话框给。指纹校验照开。</summary>
    public static TerminalPane Ssh(string host, int port, string user, string password, string title,
        string? keyPath = null) =>
        new(title, $"{user}@{host}:{port}",
            (cols, rows) => OpenSsh(host, port, user, password, keyPath, true, cols, rows));

    /// <summary>Telnet 窗格。设备侧的登录提示是它自己弹的,我们只管字节流。</summary>
    public static TerminalPane Telnet(string host, int port, string title) =>
        new(title, $"{host}:{port}",
            (cols, rows) => new TelnetSession(host, port, cols, rows, AppLog.Write));

    /// <summary>串口窗格。一根 Console 线,设备那头是哑终端。</summary>
    public static TerminalPane Serial(string portName, int baudRate, string title) =>
        new(title, $"{portName} · {baudRate}",
            (cols, rows) => new SerialSession(portName, baudRate, cols, rows, AppLog.Write));

    /// <summary>键盘焦点交给本窗格。切换标签/分屏后都走这里。</summary>
    public void FocusTerminal() => Terminal.Focus();

    /// <summary>把文本写进会话(命令回显、粘贴都以这个入口)。</summary>
    public void Send(string text) => _session?.Write(text);

    /// <summary>屏幕最后几行的文本。</summary>
    public string ScreenText(int lines) => Terminal.GetText(lines);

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
        _session.Exited += code => Dispatcher.InvokeAsync(() => Exited?.Invoke(this, code));

        AppLog.Write($"会话启动 {Title} ({Subtitle}) pid={_session.ProcessId} {cols}x{rows}");
    }

    private static ITerminalSession CreateLocalSession(string kind, int cols, int rows)
    {
        var (exe, args) = kind == "cmd"
            ? (Path.Combine(Environment.SystemDirectory, "cmd.exe"), "")
            : (ResolvePowerShell(), "-NoLogo -NoProfile");

        return new ConPtySession($"\"{exe}\" {args}".TrimEnd(), HomeDirectory(), cols, rows);
    }

    private static ITerminalSession OpenSsh(string host, int port, string user, string password,
        string? keyPath, bool verifyHostKey, int cols, int rows)
    {
        var options = new SshConnectOptions
        {
            Host = host,
            Port = port,
            User = user,
            Password = password,
            // 同一个口令槽:私钥没口令时它是账户口令,有口令时它也是私钥口令。
            KeyPath = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath,
            KeyPassphrase = password,
            VerifyHostKey = verifyHostKey,
            KnownFingerprint = KnownHosts.Get(host, port),
            Cols = cols,
            Rows = rows,
        };

        var session = new SshSession(options, AppLog.Write);
        session.HostKeyLearned += fingerprint => KnownHosts.Set(host, port, fingerprint);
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
