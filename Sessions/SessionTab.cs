using System.Windows;
using System.Windows.Controls;
using TalosDesk.Hosts;
using TalosDesk.Remote;

namespace TalosDesk.Sessions;

/// <summary>
/// 一个标签页。上面是画面,下面是可选的文件面板。
///
/// 标签是「工作区」而不是「会话」:一格画面 + 一串状态(标题、活着没、断开没)。
///
/// 【★ 为什么标签里不再自己分屏】
/// 原来一个标签能左右分成两个窗格(两个 shell)。现在分屏变成了**工作区级别**的事:
/// 一个标签组可以拆成多块,每块是一组自己的标签(见 <see cref="Workspace"/>)。
///
/// 两套分屏并存是灾难:
///   · 用户分不清「标签里的两块」和「屏幕上并排的两组」;
///   · 标签条上只有一个标签,但屏幕上两块画面 —— 点哪个标签都不对。
/// 所以只留工作区这一套:标签 = 一格画面,分屏 = 多组并排。
///
/// 远程图形会话(VNC/RDP)同理:一块远端的桌面没有「再来一块」的意义,
/// 所以那种标签里只有一个 RemotePane。
/// </summary>
public sealed class SessionTab
{
    private readonly Grid _root = new();
    private readonly Grid _paneHost = new();
    private readonly List<TerminalPane> _panes = new();
    private readonly TerminalPane? _terminal;
    private readonly RemotePane? _remote;

    /// <summary>文件面板。SSH 连上之后自动出现(见 SessionFilePane)。</summary>
    private UIElement? _filePane;

    /// <summary>
    /// 文件面板该有多高。
    ///
    /// 记一份是因为收起时要把那一行的高度清成 0,
    /// 展开时得原样还回去 —— 现算的话,用户拖过分隔条之后高度就丢了。
    /// </summary>
    private GridLength _filePaneHeight = new GridLength(220);

    /// <summary>
    /// 这个会话的 SSH 连接参数。
    ///
    /// 【为什么存在标签上】
    /// SFTP 文件面板要自己再开一条连接去拉远端目录,那条连接必须用
    /// **和终端完全一样的凭据**。参数在连上之前就已经定了(连接的那一刻),
    /// 所以存在标签上,等「认证通过」的信号到了再用。
    ///
    /// 本机 shell、Telnet、串口这些没有 SSH 的会话,这里是 null。
    /// </summary>
    public SshOptions? Ssh { get; init; }

    /// <summary>
    /// SSH 认证通过。
    ///
    /// 【它什么时候触发】
    /// 只有 SSH 会话有 —— 本机 shell 一开始就是「连着的」,没有认证这回事。
    /// 触发点是认证完成、通道建好之后,不是刚发出连接请求的时候。
    ///
    /// 【谁在等它】
    /// SFTP 文件面板:它要等这个信号才去开第二条连接探 SFTP 子系统。
    /// 在认证之前就去试,失败的原因会被认证问题盖住,
    /// 用户会看到一句误导性的「不支持 SFTP」。
    /// </summary>
    public event Action<SessionTab>? SshConnected;

    /// <summary>SSH 已认证连接断开;文件面板必须在此时释放。</summary>
    public event Action<SessionTab>? SshDisconnected;

    /// <summary>
    /// shell 报了当前目录(OSC 7),参数是远端绝对路径。
    ///
    /// 【为什么挂在标签上】
    /// 文件面板也挂在标签上:谁跟着谁走由标签统一记账,
    /// 面板重挂/收起时订阅不用重来一遍。
    ///
    /// 只认第一个窗格 —— 文件面板只有一份,分屏出来的另一条 shell
    /// 各报各的目录,一起喂过来只是互相打架。
    /// </summary>
    public event Action<SessionTab, string>? WorkingDirectoryChanged;

    /// <summary>
    /// shell 最近一次报的目录(OSC 7),没报过就是空串。
    ///
    /// 【为什么要留一份】
    /// 文件面板出现得比 shell 晚一步 —— SFTP 能力探测要时间。等它连上,
    /// 用户可能早 cd 到别处了。面板拿这个值直接对齐,不用干等下一次提示符
    /// (那要等用户敲一次回车)。
    /// </summary>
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

    /// <summary>这个标签里的窗格(远程图形会话是空的)。</summary>
    public IReadOnlyList<TerminalPane> Panes => _panes;

    /// <summary>当前终端窗格。远程图形会话的标签里是 null。</summary>
    public TerminalPane? ActivePane => _terminal;

    /// <summary>远程图形窗格。终端会话的标签里是 null。</summary>
    public RemotePane? Remote => _remote;

    /// <summary>
    /// 这个会话是不是「被分屏隔开了」。
    ///
    /// 【现在它只是给界面用的一个标记】
    /// 分屏本身由 <see cref="Workspace"/> 管,标签不再自己分。
    /// 但用户还是需要一眼看出「这一格是被切出来的」——
    /// 状态栏、树上都靠这个标记提示一下。
    /// </summary>
    public bool IsSplit { get; internal set; }

    public bool IsAlive => _remote is not null ? _remote.IsAlive : _panes.Exists(p => p.IsAlive);

    /// <summary>
    /// 会话是不是「断开过」。断开的标签要在标签条上显出来(红点),
    /// 不能和「还没连上」混为一谈 —— 后者是正常状态,前者要用户去处理。
    /// </summary>
    public bool IsDisconnected { get; private set; }

    /// <summary>会话断开的原因(给提示条用)。没断开过就是 null。</summary>
    public string? DisconnectReason { get; private set; }

    public event Action<SessionTab, TerminalPane>? PaneActivated;
    public event Action<SessionTab, TerminalPane, int>? PaneExited;
    public event Action<SessionTab, TerminalPane>? PaneGridChanged;

    /// <summary>终端窗格原地重连成功(历史保留)。上层据此撤「已断开」标记、刷标签条。</summary>
    public event Action<SessionTab, TerminalPane>? PaneRevived;

    /// <summary>远程图形会话断开,参数是退出码。</summary>
    public event Action<SessionTab, int>? RemoteClosed;

    /// <summary>远程图形会话重连成功,画面回来了。</summary>
    public event Action<SessionTab>? RemoteRestored;

    /// <summary>远程画面尺寸变了。</summary>
    public event Action<SessionTab>? RemoteGridChanged;

    /// <param name="createPane">建窗格。</param>
    public SessionTab(string title, Func<TerminalPane> createPane)
    {
        Title = title;
        _terminal = createPane();
        _panes.Add(_terminal);

        // 【把 SSH 的参数和「认证通过」的信号接过来】
        //
        // 文件面板要等认证通过才去探 SFTP。信号是从会话对象上来的,
        // 会话对象在窗格里建好之前就已经存在了 —— 所以在窗格建好之后
        // 再挂上这个订阅,免得错过早期的一次触发。
        if (_terminal.SshOptions is { } options)
        {
            Ssh = options;

            _terminal.Connected += RaiseSshConnected;
            _terminal.Disconnected += RaiseSshDisconnected;

            // 【补查一次】
            //
            // 连接是在后台线程上建的,可能比这里订阅还快(比如连的是本机)。
            // 那时事件已经发出去,订阅再也收不到 —— 所以订阅之后补查一下状态。
            if (_terminal.IsConnected)
                RaiseSshConnected(_terminal);
        }

        // 【shell 报目录 → 标签转出去】
        //
        // 挂在标签上而不是面板上:面板会随连接断开而撤、随重连而重挂,
        // 而这条订阅从头到尾只该有一份。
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
                DisconnectReason = "连接已断开,可回车或 Ctrl+Shift+R 原地重连";
            }

            PaneExited?.Invoke(this, p, code);
        };
        _terminal.GridChanged += p => PaneGridChanged?.Invoke(this, p);
        _terminal.Activated += p => PaneActivated?.Invoke(this, p);
        _terminal.Revived += p =>
        {
            // 画面接上了,「已断开」的状态要撤掉 —— 跟远程图形会话 Restored 一个道理。
            IsDisconnected = false;
            DisconnectReason = null;
            PaneRevived?.Invoke(this, p);
        };
    }

    /// <summary>远程图形会话:画面窗格直接挂上去,不参与分屏。</summary>
    public SessionTab(string title, RemotePane remote)
    {
        Title = title;
        _remote = remote;

        InitRoot();
        _paneHost.Children.Add(remote);

        remote.Closed += (_, code) =>
        {
            IsDisconnected = true;
            DisconnectReason = RemotePane.DescribeDisconnect(code);
            RemoteClosed?.Invoke(this, code);
        };
        remote.Restored += _ =>
        {
            // 画面回来了,「已断开」的状态要撤掉。
            IsDisconnected = false;
            DisconnectReason = null;
            RemoteRestored?.Invoke(this);
        };
        remote.GridChanged += _ => RemoteGridChanged?.Invoke(this);
    }

    /// <summary>
    /// 把根容器摆好:第 0 行是画面区,占满剩余空间。
    ///
    /// 文件面板是后来才挂上去的(见 <see cref="AttachFilePane"/>),
    /// 挂的时候往下追加行 —— 所以这里只建第 0 行。
    /// </summary>
    private void InitRoot()
    {
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        Grid.SetRow(_paneHost, 0);
        _root.Children.Add(_paneHost);
    }

    /// <summary>
    /// 只测布局用的空标签。
    ///
    /// 【为什么要有这么一个】
    /// 工作区的平铺逻辑只关心「哪个标签属于哪一组」,不关心标签里有什么。
    /// 但真正建一个标签会拉起终端控件 —— 那需要 WPF 的 STA 线程,
    /// 单元测试跑在 MTA 上,建终端控件会炸。
    /// 所以这里给一个不带窗格的标签:布局怎么摆都能测,不会碰界面。
    /// </summary>
    internal SessionTab(string title)
    {
        Title = title;
        InitRoot();
    }

    /// <summary>
    /// 把文件面板挂到标签底部。
    ///
    /// 【为什么挂在标签里而不是窗口里】
    /// 文件面板是「这个会话的文件」—— 换了会话就该换一份远端目录。
    /// 挂在标签里,它就跟着会话走:会话分离到独立窗口,面板跟着走;
    /// 会话关掉,面板跟着关。挂在窗口里的话这些都得额外维护。
    /// </summary>
    public void AttachFilePane(UIElement pane, GridLength height)
    {
        if (_filePane is not null)
            return;

        _filePane = pane;
        _filePaneHeight = height;

        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(5) });
        _root.RowDefinitions.Add(new RowDefinition { Height = height });

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = GridResizeDirection.Rows,
        };
        splitter.SetResourceReference(Control.BackgroundProperty, "LineBrush");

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

        _filePane.Visibility = Visibility.Collapsed;

        // 【两行都要收】
        // 第 1 行是分隔条,第 2 行是面板本体。只把第 1 行收成 0 的话,
        // 面板那一行还留着高度 —— 画面虽然看不见,但下面被白白占掉 220px。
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

        _filePane.Visibility = Visibility.Visible;

        // 分隔条 5px,面板本体恢复成挂上去时的高度。
        if (_root.RowDefinitions.Count >= 3)
        {
            _root.RowDefinitions[1].Height = new GridLength(5);
            _root.RowDefinitions[2].Height = _filePaneHeight;
        }
    }

    /// <summary>文件面板现在是不是收着的。</summary>
    public bool IsFilePaneCollapsed => _filePane?.Visibility != Visibility.Visible;

    /// <summary>文件面板现在是不是展开着。</summary>
    public bool IsFilePaneExpanded => _filePane?.Visibility == Visibility.Visible;

    /// <summary>挂着的文件面板。没挂就是 null。</summary>
    public UIElement? FilePane => _filePane;

    /// <summary>
    /// 把文件面板撤掉。
    ///
    /// 【什么时候用】
    /// 探到支持,但真去连的时候失败了(比如刚才那台机器把 SFTP 关了)。
    /// 这时不能留一条空白的窄条在屏幕下面 —— 它既没内容也没用,
    /// 只是把终端压矮了一截。
    /// </summary>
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

    /// <summary>
    /// 重新连一次远程会话。断开之后用户常常就是想接着用,不该逼他关标签重开。
    /// </summary>
    public void ReconnectRemote()
    {
        if (_remote is null)
            return;

        IsDisconnected = false;
        DisconnectReason = null;
        _remote.Reconnect();
    }

    public void FocusActive()
    {
        if (_remote is not null)
        {
            _remote.FocusTerminal();
            return;
        }

        _terminal?.FocusTerminal();
    }

    public void Close()
    {
        // 文件面板自己开了一条 SFTP 连接,得连 lifetime 一起释放 ——
        // 不然会话关了,那条连接还挂着,服务端的会话表里一直留着。
        DetachFilePane();

        _remote?.Dispose();
        foreach (var pane in _panes)
            pane.Dispose();
        _panes.Clear();
    }
}
