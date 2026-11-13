using System.Windows;
using System.Windows.Controls;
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

        InitRoot();
        _paneHost.Children.Add(_terminal);

        _terminal.Exited += (p, code) => PaneExited?.Invoke(this, p, code);
        _terminal.GridChanged += p => PaneGridChanged?.Invoke(this, p);
        _terminal.Activated += p => PaneActivated?.Invoke(this, p);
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
        if (_root.RowDefinitions.Count >= 3)
            _root.RowDefinitions[1].Height = new GridLength(0);
    }

    /// <summary>展开文件面板。</summary>
    public void ExpandFilePane()
    {
        if (_filePane is null)
            return;

        _filePane.Visibility = Visibility.Visible;
        if (_root.RowDefinitions.Count >= 3)
            _root.RowDefinitions[1].Height = new GridLength(5);
    }

    /// <summary>文件面板现在是不是收着的。</summary>
    public bool IsFilePaneCollapsed => _filePane?.Visibility != Visibility.Visible;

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
        _remote?.Dispose();
        foreach (var pane in _panes)
            pane.Dispose();
        _panes.Clear();
    }
}
