using System.Windows;
using System.Windows.Controls;
using TalosDesk.Remote;

namespace TalosDesk.Sessions;

/// <summary>
/// 一个标签页。里面可以只有一个窗格,也可以左右分成两个。
///
/// 标签是「工作区」而不是「会话」:分屏后两个 shell 在同一标签里,
/// 关闭标签就是把这几个窗格一起收掉,不留在后台。
///
/// 远程图形会话(VNC/RDP)不走分屏:一块远端的桌面没有「再来一块」的意义,
/// 所以那种标签里只有一个 RemotePane。
/// </summary>
public sealed class SessionTab
{
    private readonly Grid _root = new();
    private readonly List<TerminalPane> _panes = new();
    private readonly Func<TerminalPane>? _createPane;
    private readonly RemotePane? _remote;
    private TerminalPane? _active;
    private bool _split;

    public string Title { get; set; }
    public Grid Root => _root;
    public IReadOnlyList<TerminalPane> Panes => _panes;

    /// <summary>当前终端窗格。远程图形会话的标签里是 null。</summary>
    public TerminalPane? ActivePane => _active;

    /// <summary>远程图形窗格。终端会话的标签里是 null。</summary>
    public RemotePane? Remote => _remote;

    public bool IsSplit => _split;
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

    /// <param name="createPane">建窗格。分屏时也用它 —— 同一个标签里两边是同一类会话。</param>
    public SessionTab(string title, Func<TerminalPane> createPane)
    {
        Title = title;
        _createPane = createPane;

        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        _active = AddPane(createPane());
        _root.Children.Add(_active);
    }

    /// <summary>远程图形会话:画面窗格直接挂上去,不参与分屏。</summary>
    public SessionTab(string title, RemotePane remote)
    {
        Title = title;
        _remote = remote;

        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(remote);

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

    /// <summary>左右分成两格。已经分过、或是远程图形会话就不再动作。</summary>
    public bool Split()
    {
        if (_split || _createPane is null || _remote is not null)
            return false;

        _root.ColumnDefinitions.Clear();
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(5) });
        _root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        Grid.SetColumn(_panes[0], 0);

        var splitter = new GridSplitter
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ResizeBehavior = GridResizeBehavior.PreviousAndNext,
            ResizeDirection = GridResizeDirection.Columns,
        };
        splitter.SetResourceReference(Control.BackgroundProperty, "LineBrush");
        Grid.SetColumn(splitter, 1);
        _root.Children.Add(splitter);

        var pane = AddPane(_createPane());
        Grid.SetColumn(pane, 2);
        _root.Children.Add(pane);

        _split = true;
        _active = pane;
        return true;
    }

    public void FocusActive()
    {
        if (_remote is not null)
        {
            _remote.FocusTerminal();
            return;
        }

        _active?.FocusTerminal();
    }

    public void Close()
    {
        _remote?.Dispose();
        foreach (var pane in _panes)
            pane.Dispose();
        _panes.Clear();
    }

    private TerminalPane AddPane(TerminalPane pane)
    {
        pane.Exited += (p, code) => PaneExited?.Invoke(this, p, code);
        pane.GridChanged += p => PaneGridChanged?.Invoke(this, p);
        pane.Activated += p =>
        {
            if (ReferenceEquals(_active, p))
                return;
            _active = p;
            PaneActivated?.Invoke(this, p);
        };
        _panes.Add(pane);
        return pane;
    }
}
