using Avalonia;
using Avalonia.Controls;
using TalosDesk.Hosts;
using TalosDesk.Remote;
using TalosDesk.Theming;

namespace TalosDesk.Sessions;

/// <summary>
/// 一个标签页。上面是画面,下面是可选的文件面板。
///
/// 标签是「工作区」而不是「会话」:一格画面 + 一串状态(标题、活着没、断开没)。
/// 分屏由工作区级别管理(多组并排),标签内部不再自己分屏。
/// 画面有两种:终端窗格(SSH/Telnet/串口/本机 shell)和远程图形窗格(VNC/RDP),
/// 一个标签只装其中一个;TalosLink 这类整页工具直接装自定义内容。
/// </summary>
public sealed class SessionTab
{
    private readonly Grid _root = new();
    private readonly Grid _paneHost = new();
    private readonly List<TerminalPane> _panes = new();
    private readonly TerminalPane? _terminal;
    private readonly RemotePane? _remote;
    private Control? _content;

    /// <summary>文件面板。SSH 连上之后自动出现(见 SessionFilePane)。</summary>
    private Control? _filePane;

    /// <summary>文件面板该有多高(收起时清成 0,展开时原样还回去)。</summary>
    private GridLength _filePaneHeight = new(220);

    /// <summary>这个会话的 SSH 连接参数;非 SSH 会话为 null。</summary>
    public SshOptions? Ssh { get; init; }

    /// <summary>SSH 认证通过。</summary>
    public event Action<SessionTab>? SshConnected;

    /// <summary>SSH 已认证连接断开;文件面板必须在此时释放。</summary>
    public event Action<SessionTab>? SshDisconnected;

    /// <summary>shell 报了当前目录(OSC 7),参数是远端绝对路径。</summary>
    public event Action<SessionTab, string>? WorkingDirectoryChanged;

    /// <summary>shell 最近一次报的目录(OSC 7),没报过就是空串。</summary>
    public string LastWorkingDirectory { get; private set; } = "";

    /// <summary>每次 SSH 认证成功递增,重连后会重新自动挂载文件面板。</summary>
    public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

    private int _connectionGeneration;
    private int _lastConnectedPaneGeneration = -1;
    private int _lastDisconnectedPaneGeneration = -1;

    private void RaiseSshConnected(TerminalPane pane)
    {
        var generation = pane.ConnectionGeneration;
        if (generation <= _lastConnectedPaneGeneration)
            return;

        _lastConnectedPaneGeneration = generation;
        _lastDisconnectedPaneGeneration = -1;
        Interlocked.Increment(ref _connectionGeneration);
        SshConnected?.Invoke(this);
    }

    private void RaiseSshDisconnected(TerminalPane pane)
    {
        var generation = pane.ConnectionGeneration;
        if (generation <= _lastDisconnectedPaneGeneration)
            return;

        _lastDisconnectedPaneGeneration = generation;
        // 断开了,旧的目录不再作数:重连会是一条新 shell,老老实实重新报。
        LastWorkingDirectory = "";
        DetachFilePane();
        SshDisconnected?.Invoke(this);
    }

    public string Title { get; set; }

    /// <summary>这个标签的根容器。整块画面挂在这上面。</summary>
    public Grid Root => _root;

    /// <summary>这个标签里的窗格。</summary>
    public IReadOnlyList<TerminalPane> Panes => _panes;

    /// <summary>当前终端窗格。</summary>
    public TerminalPane? ActivePane => _terminal;

    /// <summary>远程图形窗格(VNC/RDP)。终端标签为 null。</summary>
    public RemotePane? Remote => _remote;

    /// <summary>自定义整页内容(TalosLink)。其余标签为 null。</summary>
    public Control? Content => _content;

    /// <summary>这个会话是不是「被分屏隔开了」(界面标记)。</summary>
    public bool IsSplit { get; internal set; }

    public bool IsAlive => _panes.Exists(p => p.IsAlive) || _remote is { IsAlive: true } || _content is not null;

    /// <summary>会话是不是「断开过」。断开的标签要在标签条上显出来(红点)。</summary>
    public bool IsDisconnected { get; private set; }

    /// <summary>会话断开的原因(给提示条用)。没断开过就是 null。</summary>
    public string? DisconnectReason { get; private set; }

    public event Action<SessionTab, TerminalPane>? PaneActivated;
    public event Action<SessionTab, TerminalPane, int>? PaneExited;
    public event Action<SessionTab, TerminalPane>? PaneGridChanged;

    /// <summary>终端窗格原地重连成功(历史保留)。上层据此撤「已断开」标记、刷标签条。</summary>
    public event Action<SessionTab, TerminalPane>? PaneRevived;

    /// <summary>远程会话断开,参数是退出码。</summary>
    public event Action<SessionTab, RemotePane, int>? RemoteClosed;

    /// <summary>远程会话原地重连成功。</summary>
    public event Action<SessionTab, RemotePane>? RemoteRestored;

    /// <summary>远程画面尺寸变了(状态栏据此刷新)。</summary>
    public event Action<SessionTab, RemotePane>? RemoteGridChanged;

    /// <summary>用户点进了远程画面。</summary>
    public event Action<SessionTab, RemotePane>? RemoteActivated;

    /// <param name="createPane">建窗格。</param>
    public SessionTab(string title, Func<TerminalPane> createPane)
    {
        Title = title;
        _terminal = createPane();
        _panes.Add(_terminal);

        if (_terminal.SshOptions is { } options)
        {
            Ssh = options;

            _terminal.Connected += RaiseSshConnected;
            _terminal.Disconnected += RaiseSshDisconnected;

            // 连接可能比订阅还快(比如连的是本机):订阅之后补查一次状态。
            if (_terminal.IsConnected)
                RaiseSshConnected(_terminal);
        }

        // shell 报目录 → 标签转出去(只认第一个窗格,文件面板只有一份)。
        _terminal.WorkingDirectoryChanged += (_, path) =>
        {
            LastWorkingDirectory = path;
            WorkingDirectoryChanged?.Invoke(this, path);
        };

        InitRoot();
        _paneHost.Children.Add(_terminal);

        _terminal.Exited += (p, code) =>
        {
            // 远端断开要标出来(标签条红点、状态栏「已断开」);
            // 本机 shell 退出是正常收工,不标。重连成功后由 Revived 撤掉。
            if (!p.IsLocal)
            {
                if (Ssh is not null)
                    RaiseSshDisconnected(p);
                IsDisconnected = true;
                DisconnectReason = Loc.T("连接已断开,可回车或 Ctrl+Shift+R 原地重连");
            }

            PaneExited?.Invoke(this, p, code);
        };
        _terminal.GridChanged += p => PaneGridChanged?.Invoke(this, p);
        _terminal.Activated += p => PaneActivated?.Invoke(this, p);
        _terminal.Revived += p =>
        {
            IsDisconnected = false;
            DisconnectReason = null;
            PaneRevived?.Invoke(this, p);
        };
    }

    /// <param name="remote">远程图形窗格(VNC/RDP)。窗格自己管连接生死,标签只管把它摆上屏。</param>
    public SessionTab(string title, RemotePane remote)
    {
        Title = title;
        _remote = remote;

        InitRoot();
        _paneHost.Children.Add(remote);

        remote.Closed += (pane, code) =>
        {
            IsDisconnected = true;
            DisconnectReason = RemotePane.DescribeDisconnect(code, pane.CloseErrorInfo);
            RemoteClosed?.Invoke(this, pane, code);
        };
        remote.Restored += pane =>
        {
            IsDisconnected = false;
            DisconnectReason = null;
            RemoteRestored?.Invoke(this, pane);
        };
        remote.GridChanged += pane => RemoteGridChanged?.Invoke(this, pane);
        remote.Activated += pane => RemoteActivated?.Invoke(this, pane);
    }

    /// <param name="content">整页内容(TalosLink 等)。生命周期随标签,关闭标签时释放。</param>
    public SessionTab(string title, Control content)
    {
        Title = title;
        _content = content;

        InitRoot();
        _paneHost.Children.Add(content);
    }

    private void InitRoot()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_paneHost, 0);
        _root.Children.Add(_paneHost);
    }

    /// <summary>只测布局用的空标签(不带窗格)。</summary>
    internal SessionTab(string title)
    {
        Title = title;
        InitRoot();
    }

    /// <summary>把文件面板挂到标签底部。</summary>
    public void AttachFilePane(Control pane, GridLength height)
    {
        if (_filePane is not null)
            return;

        _filePane = pane;
        _filePaneHeight = height;

        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        _root.RowDefinitions.Add(new RowDefinition { Height = height });

        var splitter = new GridSplitter
        {
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = GridResizeDirection.Rows,
            Background = ThemeLookup.Brush("LineBrush"),
        };

        Grid.SetRow(splitter, 1);
        Grid.SetRow(pane, 2);
        _root.Children.Add(splitter);
        _root.Children.Add(pane);
    }

    /// <summary>收起文件面板(画面占满)。</summary>
    public void CollapseFilePane()
    {
        if (_filePane is null)
            return;

        _filePane.IsVisible = false;

        // 两行都要收:第 1 行是分隔条,第 2 行是面板本体。
        if (_root.RowDefinitions.Count >= 3)
        {
            _root.RowDefinitions[1].Height = new GridLength(0);
            _root.RowDefinitions[2].Height = new GridLength(0);
        }
    }

    /// <summary>展开文件面板。</summary>
    public void ExpandFilePane()
    {
        if (_filePane is null)
            return;

        _filePane.IsVisible = true;

        // 分隔条 5px,面板本体恢复成挂上去时的高度。
        if (_root.RowDefinitions.Count >= 3)
        {
            _root.RowDefinitions[1].Height = new GridLength(5);
            _root.RowDefinitions[2].Height = _filePaneHeight;
        }
    }

    /// <summary>文件面板现在是不是收着的。</summary>
    public bool IsFilePaneCollapsed => _filePane is not { IsVisible: true };

    /// <summary>文件面板现在是不是展开着。</summary>
    public bool IsFilePaneExpanded => _filePane is { IsVisible: true };

    /// <summary>挂着的文件面板。没挂就是 null。</summary>
    public Control? FilePane => _filePane;

    /// <summary>把文件面板撤掉。</summary>
    public void DetachFilePane()
    {
        if (_filePane is null)
            return;

        var pane = _filePane;
        _filePane = null;
        (pane as IDisposable)?.Dispose();
        _root.Children.Remove(pane);

        // 撤掉分隔条。
        for (var i = _root.Children.Count - 1; i >= 0; i--)
        {
            if (_root.Children[i] is GridSplitter)
            {
                _root.Children.RemoveAt(i);
                break;
            }
        }

        while (_root.RowDefinitions.Count > 1)
            _root.RowDefinitions.RemoveAt(_root.RowDefinitions.Count - 1);

        _filePane = null;
    }

    public void FocusActive()
    {
        _terminal?.FocusTerminal();
        _remote?.FocusTerminal();
        _content?.Focus();
    }

    /// <summary>远程会话原地重连(画面还挂在原标签里)。</summary>
    public void ReconnectRemote() => _remote?.Reconnect();

    public void Close()
    {
        // 文件面板自己开了一条 SFTP 连接,得连 lifetime 一起释放。
        DetachFilePane();

        foreach (var pane in _panes)
            pane.Dispose();
        _panes.Clear();

        // 远程窗格自己带着会话与计时器,一样要连 lifetime 一起释放。
        _remote?.Dispose();

        // 整页内容可能异步释放(如 TalosLink 停止共享)。
        if (_content is { } content)
        {
            _content = null;
            try
            {
                if (content is IAsyncDisposable asyncDisposable)
                {
                    _ = asyncDisposable.DisposeAsync().AsTask().ContinueWith(
                        t => AppLog.Write($"关闭标签内容失败: {t.Exception?.GetBaseException().Message}"),
                        TaskContinuationOptions.OnlyOnFaulted);
                }
                else
                {
                    (content as IDisposable)?.Dispose();
                }
            }
            catch (Exception ex)
            {
                AppLog.Write($"关闭标签内容失败: {ex.Message}");
            }
        }
    }
}
