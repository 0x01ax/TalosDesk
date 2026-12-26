using System.IO;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// 会话底部的文件面板:左边本机,右边远端。
///
/// 【它是什么】
/// 终端已经连上了,所以这里没有连接按钮、没有独立状态栏 ——
/// 只有两栏文件和一行「现在在干什么」。传输走后台队列,一行一条极简进度。
///
/// 【为什么单独做一个,不复用 SftpView】
/// SftpView 是工作区里的独立页面,有连接器、传输记录区、占满一整页;
/// 这里要的是贴在会话下面的一条,高度两百出头。底层用的是同一个 SftpClient,
/// 但界面不该互相将就。
///
/// 【为什么是代码构筑】
/// Avalonia 壳里代码构筑 + RefreshTheme 重建,是这套界面的统一做法:
/// 主题色是快照取来的,换主题就重建一遍,不留旧色。
/// </summary>
public sealed partial class SessionFilePane : UserControl, IDisposable
{
    private SftpClient? _client;
    private SftpClientContext? _clientContext;
    private SshOptions? _options;
    private CancellationTokenSource? _lifetime = new();
    private CancellationTokenSource? _connectionCts;
    private int _connectionGeneration;
    private int _navigationGeneration;
    private bool _disposed;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";

    // 重建时要还原的文案。
    private string _status = Loc.T("未连接");
    private string _remoteTitle = Loc.T("远端");
    private string _remotePathLabel = "/";

    /// <summary>
    /// shell 最近一次报的目录(OSC 7)。
    ///
    /// 【它不是「已经跟到哪了」,而是「上次听说的那个目录」】
    /// 提示符每次重画都会重报同一个目录 —— 面板拿这个挡掉重复,
    /// 否则用户刚在面板里翻到 /var/log,一次回车就被拽回 ~。
    /// </summary>
    private string _lastAnnouncedPath = "";

    /// <summary>
    /// 用户要把某个远端目录交给终端(右键「在终端中打开此目录」)。
    ///
    /// 【面板只报一声,不自己敲命令】
    /// 远端 shell 长什么样只有宿主知道(还有没有活着的窗格、要不要加引号),
    /// 面板管好自己这一栏就够。
    /// </summary>
    public event Action<string>? RevealInShell;

    // ---- 界面元件(每次重建都换一批) ----
    private Panel _popupHost = null!;
    private TextBox _remoteTitleText = null!;
    private TextBox _remotePathText = null!;
    private TextBox _localPathText = null!;
    private StackPanel _localList = null!;
    private StackPanel _remoteList = null!;
    private TextBox _statusText = null!;
    private Button _refreshButton = null!;
    private Button _uploadButton = null!;
    private Button _downloadButton = null!;
    private Button _cancelButton = null!;
    private Button _editButton = null!;
    private Button _permissionsButton = null!;

    // ---- 两栏的行与选中 ----
    private enum PaneSide
    {
        Local,
        Remote,
    }

    private readonly List<(Border Row, string Path, string Name, bool IsDirectory)> _localItems = new();
    private readonly Dictionary<Border, int> _localIndex = new();
    private readonly SelectionModel _localSelection = new();

    private readonly List<(Border Row, SftpEntry Entry)> _remoteItems = new();
    private readonly Dictionary<Border, int> _remoteIndex = new();
    private readonly SelectionModel _remoteSelection = new();

    /// <summary>最后点的是哪一栏 —— 键盘动作(F2/Delete/Ctrl+A/V)按它决定作用对象。</summary>
    private PaneSide _lastSide = PaneSide.Local;

    public SessionFilePane()
    {
        BuildUi();
        _lifetime = new CancellationTokenSource();

        // 【面板要自己接键】
        // F2 改名、Delete 删除、Ctrl+A 全选、Ctrl+C/V 复制粘贴、F5 刷新、Esc 取消批量。
        // 不设 Focusable 的话,点完一行焦点还在终端上,这些键全被终端吃掉 ——
        // 用户会以为面板根本不支持键盘。
        Focusable = true;
        AddHandler(KeyDownEvent, OnPaneKeyDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        LoadLocal();
        UpdateSelectionUi();
    }

    private Window? Owner => TopLevel.GetTopLevel(this) as Window;

    // ---- 界面 ----

    private void BuildUi()
    {
        _popupHost = new Panel();
        Grid.SetRowSpan(_popupHost, 3);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition(new GridLength(26)));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        root.RowDefinitions.Add(new RowDefinition(new GridLength(20)));
        root.Children.Add(_popupHost);
        Content = root;

        root.Children.Add(BuildTitleRow());
        root.Children.Add(BuildPanes());
        root.Children.Add(BuildStatusRow());

        // 文案与按钮态还原。
        _statusText.Text = _status;
        _remoteTitleText.Text = _remoteTitle;
        _remotePathText.Text = _remotePathLabel;
        _localPathText.Text = _localPath;
        UpdateSelectionUi();
    }

    /// <summary>标题行:远端路径 + 一排小动作。</summary>
    private Control BuildTitleRow()
    {
        var head = new Grid { Margin = new Thickness(8, 0, 8, 0) };
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        head.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        _remoteTitleText = ViewText.Plain(_remoteTitle, 11.5, "TextDimBrush", wrap: false);
        _remoteTitleText.VerticalAlignment = VerticalAlignment.Center;
        head.Children.Add(_remoteTitleText);

        // 路径:可点的一段一段的 crumb 太重,这里就是一行纯文本。
        _remotePathText = ViewText.Plain(_remotePathLabel, 11, "TextFaintBrush", mono: true, wrap: false);
        _remotePathText.Margin = new Thickness(8, 0, 8, 0);
        _remotePathText.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(_remotePathText, 1);
        head.Children.Add(_remotePathText);

        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
        };

        actions.Children.Add(SmallIconButton("IconUp", 12, Loc.T("上一级"), () => OnUp()));

        _refreshButton = SmallTextButton(Loc.T("刷新"), Loc.T("刷新当前目录"), () => _ = ReloadRemoteAsync());
        actions.Children.Add(_refreshButton);

        _uploadButton = SmallTextButton(Loc.T("上传"), Loc.T("把左边选中的传到远端"), OnUpload);
        actions.Children.Add(_uploadButton);

        _downloadButton = SmallTextButton(Loc.T("下载"), Loc.T("把右边选中的拉到本机"), OnDownload);
        actions.Children.Add(_downloadButton);

        _editButton = SmallIconButton("IconEdit", 12, Loc.T("编辑文本"), () =>
        {
            if (SelectedRemoteAction() is { IsDirectory: false, IsSymbolicLink: false } entry)
                _ = EditRemoteTextAsync(entry);
        }, showToolTip: false);
        actions.Children.Add(_editButton);
        _permissionsButton = SmallIconButton("IconKey", 12, Loc.T("修改权限"), () =>
        {
            if (SelectedRemoteAction() is { IsSymbolicLink: false } entry)
                _ = ChangePermissionsAsync(entry);
        }, showToolTip: false);
        actions.Children.Add(_permissionsButton);

        _cancelButton = SmallTextButton(Loc.T("取消"), Loc.T("取消正在进行的连接或批量传输"), OnCancel);
        actions.Children.Add(_cancelButton);

        Grid.SetColumn(actions, 2);
        head.Children.Add(actions);

        Grid.SetRow(head, 0);
        return head;
    }

    /// <summary>左右两栏。左栏是下载落点,右栏是上传落点。</summary>
    private Control BuildPanes()
    {
        var panes = new Grid();
        panes.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        panes.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(1)));
        panes.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));

        var local = BuildPane(isLocal: true);
        Grid.SetColumn(local, 0);
        panes.Children.Add(local);

        var divider = new Border { Background = ThemeLookup.Brush("LineBrush") };
        Grid.SetColumn(divider, 1);
        panes.Children.Add(divider);

        var remote = BuildPane(isLocal: false);
        Grid.SetColumn(remote, 2);
        panes.Children.Add(remote);

        Grid.SetRow(panes, 1);
        return panes;
    }

    private Control BuildPane(bool isLocal)
    {
        var pane = new Grid { Margin = new Thickness(isLocal ? 8 : 4, 0, isLocal ? 4 : 8, 0) };
        pane.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        pane.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        pane.RowDefinitions.Add(new RowDefinition(GridLength.Star));

        var label = new Grid();
        label.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        label.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        var name = ViewText.Plain(isLocal ? Loc.T("本机") : Loc.T("远端"), 10.5, "TextFaintBrush", wrap: false);
        label.Children.Add(name);

        if (isLocal)
        {
            _localPathText = ViewText.Plain(_localPath, 10.5, "TextFaintBrush", mono: true, wrap: false);
            _localPathText.HorizontalAlignment = HorizontalAlignment.Right;
            _localPathText.Margin = new Thickness(8, 0, 0, 0);
            Grid.SetColumn(_localPathText, 1);
            label.Children.Add(_localPathText);
        }

        label.Margin = new Thickness(0, 0, 0, 3);
        Grid.SetRow(label, 0);
        pane.Children.Add(label);

        var list = new StackPanel();
        if (isLocal)
            _localList = list;
        else
            _remoteList = list;

        // 落点挂在 ScrollViewer 上而不是里面的 StackPanel ——
        // StackPanel 只跟内容一样高,拖到空白处就落不下了。
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = list,
        };
        DragDrop.SetAllowDrop(scroll, true);
        if (isLocal)
        {
            DragDrop.AddDragOverHandler(scroll, OnLocalDragOver);
            DragDrop.AddDropHandler(scroll, OnLocalDrop);
        }
        else
        {
            DragDrop.AddDragOverHandler(scroll, OnRemoteDragOver);
            DragDrop.AddDropHandler(scroll, OnRemoteDrop);
        }

        Grid.SetRow(scroll, 2);
        pane.Children.Add(scroll);
        return pane;
    }

    private Control BuildStatusRow()
    {
        _statusText = ViewText.Plain(_status, 10.5, "TextFaintBrush", wrap: false);
        _statusText.Margin = new Thickness(8, 0, 8, 0);
        _statusText.VerticalAlignment = VerticalAlignment.Center;

        var border = new Border
        {
            Background = ThemeLookup.Brush("BgInsetBrush"),
            Child = _statusText,
        };
        Grid.SetRow(border, 2);
        return border;
    }

    /// <summary>换主题后重建(连接不动,两栏重新列一遍)。</summary>
    public void RefreshTheme()
    {
        if (_disposed)
            return;

        BuildUi();
        LoadLocal();

        if (CurrentContext is { } context)
            _ = ReloadRemoteAsync(context);
        else
            RenderRemotePlaceholder();
    }

    // ---- 本机 ----

    private void LoadLocal()
    {
        _localPathText.Text = _localPath;
        _localList.Children.Clear();
        ClearLocalRows();

        if (_localPath.Length > 0)
        {
            var parent = System.IO.Path.GetDirectoryName(_localPath);
            if (!string.IsNullOrEmpty(parent) && parent != _localPath)
                _localList.Children.Add(BuildLocalRow("..", true, parent, isParent: true));
        }

        try
        {
            // 【目录和文件分开取】
            // EnumerateFileSystemEntries 会把两种都吐出来,而 FileInfo 对着
            // 一个目录路径不会报错,只是 IsDirectory 永远 false ——
            // 目录就会被当成文件,双击进去失败。所以分两次取,各知自己是什么。
            var entries = new List<(string Name, bool IsDirectory, string Path)>();

            foreach (var dir in Directory.EnumerateDirectories(_localPath))
                entries.Add((System.IO.Path.GetFileName(dir), true, dir));

            foreach (var file in Directory.EnumerateFiles(_localPath))
                entries.Add((System.IO.Path.GetFileName(file), false, file));

            foreach (var entry in entries
                         .OrderByDescending(e => e.IsDirectory)
                         .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                _localList.Children.Add(BuildLocalRow(entry.Name, entry.IsDirectory, entry.Path));
            }
        }
        catch (Exception ex)
        {
            // 本机这一栏的错要写在本机这一栏里,不能串到对面去。
            AddLocalNotice(Loc.T($"列目录失败:{ex.Message}"));
        }
    }

    private Border BuildLocalRow(string name, bool isDirectory, string fullPath, bool isParent = false)
    {
        Border? row = null;
        row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, "", isParent,
            () => row is not null && IsSelected(_localIndex, _localSelection, row));

        if (!isParent)
        {
            _localIndex[row] = _localItems.Count;
            _localItems.Add((row, fullPath, name, isDirectory));
        }

        WireRow(row,
            onClick: mods => SelectLocal(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                {
                    _localPath = fullPath;
                    LoadLocal();
                    SetStatus(Loc.T($"本机 · {_localPath}"));
                }
                else
                {
                    // 双击文件 = 选中它(上传按的是按钮,不是双击)。
                    SelectLocal(row, KeyModifiers.None);
                }
            },
            dragFactory: async () =>
            {
                // 本机文件 → 拖到远端那一栏 = 上传。拖的是选区里的一行,就整批带走。
                var paths = !isParent && IsSelected(_localIndex, _localSelection, row)
                    ? SelectedLocalPaths()
                    : new[] { fullPath };

                return (DataTransfer?)await RemoteDrag.PackLocalAsync(paths,
                    TopLevel.GetTopLevel(this)?.StorageProvider);
            });

        return row;
    }

    private string[] SelectedLocalPaths() =>
        _localSelection.Ordered().Select(i => _localItems[i].Path).ToArray();

    // ---- 远端行 ----

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath,
        SftpEntry? entry = null, bool isParent = false)
    {
        Border? row = null;
        row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent,
            () => row is not null && IsSelected(_remoteIndex, _remoteSelection, row));

        if (!isParent && entry is not null)
        {
            _remoteIndex[row] = _remoteItems.Count;
            _remoteItems.Add((row, entry));
        }

        WireRow(row,
            onClick: mods => SelectRemote(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                {
                    _ = NavigateRemoteAsync(fullPath);
                }
                else if (entry is not null)
                {
                    // 【双击选中的一批里的一员 = 整批下】
                    // 用户已经把它们勾在一起了,再只下双击的那一个就是装傻。
                    if (IsSelected(_remoteIndex, _remoteSelection, row) && _remoteSelection.Count > 1)
                        EnqueueDownloads(SelectedRemotePayloads());
                    else
                        EnqueueDownloads(new[]
                        {
                            new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size),
                        });
                }
            },
            dragFactory: entry is null
                ? null
                : () =>
                {
                    // 远端文件 → 拖到本机那一栏 = 下载。拖的是选区里的一行,就带走整批。
                    var payloads = IsSelected(_remoteIndex, _remoteSelection, row)
                        ? SelectedRemotePayloads()
                        : new[]
                        {
                            new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size),
                        };

                    return Task.FromResult<DataTransfer?>(RemoteDrag.PackRemote(payloads));
                });

        if (!isParent && entry is not null)
        {
            AttachRowMenu(row, entry,
                // 【右键不许误伤】点在没选中的行上,先把选区换成它 ——
                // 否则菜单里的「删除」会对着一批用户没打算管的文件动手。
                onBeforeMenu: () =>
                {
                    if (!IsSelected(_remoteIndex, _remoteSelection, row))
                        SelectRemote(row, KeyModifiers.None);
                });
        }

        return row;
    }

    /// <summary>远端那一行的右键菜单。作用对象永远是「当前选区」,不是右键那一条。</summary>
    private void AttachRowMenu(Border row, SftpEntry entry, Action onBeforeMenu)
    {
        EventHandler<PointerPressedEventArgs> onRight = (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsRightButtonPressed)
                return;

            onBeforeMenu();
            Focus();

            var entries = new List<(string Text, Action? Action, bool Enabled)>
            {
                (Loc.T("下载到本机"), () => EnqueueDownloads(SelectedRemotePayloads()), true),
                (Loc.T("复制"), CopySelection, true),
                // 列表行按下即被捕获拿去拖拽,行内文字选不中 —— 远端路径从这里取。
                (Loc.T("复制路径"), CopySelectedRemotePaths, true),
                (Loc.T("重命名"), () => _ = RenameRemoteAsync(entry), true),
                (Loc.T("删除"), () => _ = DeleteSelectedRemoteAsync(), true),
            };

            // 符号链接与目录不提供文本编辑:前者不跟随,后者不是文本。
            // 文本与权限操作统一由标题行按钮提供。

            if (entry.IsDirectory)
            {
                entries.Add(("", null, true)); // 分隔线
                // 跟随是「终端 cd,面板跟着走」。这条是反方向:面板翻到了,
                // 顺手让终端也过来,省得把路径再手打一遍。
                entries.Add((Loc.T("在终端中打开此目录"), () => RevealInShell?.Invoke(entry.FullPath), true));
            }

            PopupMenu.Show(_popupHost, row, entries);
            e.Handled = true;
        };
        row.AddHandler(InputElement.PointerPressedEvent, onRight, RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    private RemoteDragPayload[] SelectedRemotePayloads() =>
        _remoteSelection.Ordered()
            .Select(i => _remoteItems[i].Entry)
            .Select(e => new RemoteDragPayload(e.FullPath, e.Name, e.IsDirectory, e.Size))
            .ToArray();

    // ---- 行的鼠标行为 ----

    /// <summary>
    /// 给一行装上「单击选中 / 双击打开 / 按住拖走」这三件事。
    ///
    /// 【★ 拖拽的启动条件】
    /// 按下之后移动超过最小拖动距离才起拖 —— 否则双击时
    /// 手抖一下就变成拖拽,双击打开目录就废了。
    /// </summary>
    private void WireRow(Border row, Action<KeyModifiers> onClick, Action onDoubleClick,
        Func<Task<DataTransfer?>>? dragFactory)
    {
        Point down = default;
        var dragging = false;
        PointerPressedEventArgs? press = null;

        EventHandler<PointerPressedEventArgs> onDown = (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                return;

            down = e.GetPosition(row);
            dragging = false;
            press = e;

            // 双击会换掉整个列表:这一行的元素在事件还没走完的时候就被摘掉了,
            // 所以先记下要干什么,等这一轮鼠标事件走完再执行。
            if (e.ClickCount >= 2)
                Dispatcher.UIThread.Post(onDoubleClick, DispatcherPriority.Input);
            else
                onClick(e.KeyModifiers);

            // 按下就抓住指针:不抓的话鼠标一移出这一行,Move 事件就送不到这里。
            if (dragFactory is not null && e.ClickCount == 1)
                e.Pointer.Capture(row);
        };
        row.AddHandler(InputElement.PointerPressedEvent, onDown, RoutingStrategies.Tunnel,
            handledEventsToo: true);

        EventHandler<PointerReleasedEventArgs> onUpReleased = (_, e) =>
        {
            // 没起成拖的,这里把捕获松开;起成拖的已经自己放掉了。
            if (!dragging && ReferenceEquals(e.Pointer.Captured, row))
                e.Pointer.Capture(null);
            press = null;
        };
        row.AddHandler(InputElement.PointerReleasedEvent, onUpReleased, RoutingStrategies.Tunnel,
            handledEventsToo: true);

        EventHandler<PointerEventArgs> onMove = async (_, e) =>
        {
            if (dragging || dragFactory is null)
                return;
            if (!e.GetCurrentPoint(row).Properties.IsLeftButtonPressed)
                return;

            var pos = e.GetPosition(row);
            if (Math.Abs(pos.X - down.X) < RemoteDrag.Threshold
                && Math.Abs(pos.Y - down.Y) < RemoteDrag.Threshold)
                return;

            var startedPress = press;
            if (startedPress is null)
                return;

            var transfer = await dragFactory();
            if (transfer is null)
                return;

            dragging = true;

            // DoDragDrop 要自己管鼠标,先把捕获交出去。
            if (ReferenceEquals(e.Pointer.Captured, row))
                e.Pointer.Capture(null);

            try
            {
                await DragDrop.DoDragDropAsync(startedPress, transfer, DragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                AppLog.Write($"拖拽失败: {ex.Message}");
            }
        };
        row.AddHandler(InputElement.PointerMovedEvent, onMove, RoutingStrategies.Tunnel,
            handledEventsToo: true);
    }

    // ---- 拖放落点 ----

    /// <summary>远端那一栏接收本机文件 → 上传(一批一起排队)。</summary>
    private void OnRemoteDrop(object? sender, DragEventArgs e)
    {
        if (!RemoteDrag.HasLocalFiles(e.DataTransfer))
            return;

        var paths = RemoteDrag.LocalFilesOf(e.DataTransfer);
        if (paths.Length == 0)
            return;

        e.Handled = true;
        EnqueueUploads(paths);
    }

    /// <summary>本机那一栏接收远端条目 → 下载(一批一起排队)。</summary>
    private void OnLocalDrop(object? sender, DragEventArgs e)
    {
        var payloads = RemoteDrag.EntriesOf(e.DataTransfer);
        if (payloads.Length == 0)
            return;

        e.Handled = true;
        EnqueueDownloads(payloads);
    }

    /// <summary>远端那一栏:本机文件可以放上来 → 上传。</summary>
    private void OnRemoteDragOver(object? sender, DragEventArgs e)
    {
        if (RemoteDrag.HasLocalFiles(e.DataTransfer))
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    /// <summary>本机那一栏:远端条目可以放下来 → 下载。</summary>
    private void OnLocalDragOver(object? sender, DragEventArgs e)
    {
        if (RemoteDrag.EntriesOf(e.DataTransfer).Length > 0)
        {
            e.DragEffects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
    }

    // ---- 选中 ----

    private void SelectLocal(Border row, KeyModifiers mods)
    {
        Focus();
        _lastSide = PaneSide.Local;
        var index = _localIndex.TryGetValue(row, out var i) ? i : -1;
        _localSelection.Click(index, _localItems.Count,
            (mods & KeyModifiers.Control) != 0, (mods & KeyModifiers.Shift) != 0);
        PaintSelection();
        UpdateSelectionUi();
    }

    private void SelectRemote(Border row, KeyModifiers mods)
    {
        Focus();
        _lastSide = PaneSide.Remote;
        var index = _remoteIndex.TryGetValue(row, out var i) ? i : -1;
        _remoteSelection.Click(index, _remoteItems.Count,
            (mods & KeyModifiers.Control) != 0, (mods & KeyModifiers.Shift) != 0);
        PaintSelection();
        UpdateSelectionUi();
    }

    /// <summary>
    /// 重画两栏的选中底色。
    ///
    /// 【只重画登记过的行】「..」和「列不出来」这类提示行不在清单里,
    /// 它们不该被选中,也不该被当成批量操作的对象。
    /// </summary>
    private void PaintSelection()
    {
        foreach (var item in _localItems)
            PaintRow(item.Row, IsSelected(_localIndex, _localSelection, item.Row));

        foreach (var item in _remoteItems)
            PaintRow(item.Row, IsSelected(_remoteIndex, _remoteSelection, item.Row));
    }

    private static void PaintRow(Border row, bool selected) =>
        row.Background = selected ? ThemeLookup.Brush("AccentFillBrush") : Brushes.Transparent;

    /// <summary>某个键在两栏各自的索引表里查不出时,当作「没选中」。</summary>
    private static bool IsSelected(Dictionary<Border, int> index, SelectionModel selection, Border row) =>
        index.TryGetValue(row, out var i) && selection.Contains(i);

    private SftpEntry? SelectedRemoteAction() =>
        !_disposed && CurrentContext is not null && _lastSide == PaneSide.Remote ? SingleRemote() : null;

    private void UpdateSelectionUi()
    {
        var selected = SelectedRemoteAction();
        if (_editButton is not null)
            _editButton.IsEnabled = selected is { IsDirectory: false, IsSymbolicLink: false };
        if (_permissionsButton is not null)
            _permissionsButton.IsEnabled = selected is { IsSymbolicLink: false };
        if (_uploadButton is not null)
            _uploadButton.IsEnabled = !_localSelection.IsEmpty;

        if (_downloadButton is not null)
            _downloadButton.IsEnabled = !_remoteSelection.IsEmpty;

        if (_cancelButton is not null)
        {
            var connecting = _client is not null || _connectionCts is not null;
            _cancelButton.Content = connecting ? Loc.T("取消") : (_options is not null ? Loc.T("重连") : Loc.T("取消"));
            _cancelButton.IsEnabled = connecting || _jobCts is not null || _jobs.Count > 0 || _options is not null;
        }
    }

    private void ClearLocalRows()
    {
        _localItems.Clear();
        _localIndex.Clear();
        _localSelection.Reset();
    }

    private void ClearRemoteRows()
    {
        _remoteItems.Clear();
        _remoteIndex.Clear();
        _remoteSelection.Reset();
        UpdateSelectionUi();
    }

    // ---- 行与小件 ----

    private Border BuildRow(string iconKey, string name, string detail, bool isParent, Func<bool> isSelected)
    {
        var inner = new Grid { Margin = new Thickness(0, 0, 0, 1) };
        inner.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(18)));
        inner.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        inner.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var icon = Icon(iconKey, 13, "TextFaintBrush");
        inner.Children.Add(icon);

        var label = new TextBlock
        {
            Text = name,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeLookup.Brush(isParent ? "TextFaintBrush" : "TextDimBrush"),
        };
        Grid.SetColumn(label, 1);
        inner.Children.Add(label);

        if (!string.IsNullOrEmpty(detail))
        {
            var tail = new TextBlock
            {
                Text = detail,
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Foreground = ThemeLookup.Brush("TextFaintBrush"),
            };
            Grid.SetColumn(tail, 2);
            inner.Children.Add(tail);
        }

        var row = new Border
        {
            Padding = new Thickness(3, 2, 3, 2),
            CornerRadius = new CornerRadius(0),
            Background = Brushes.Transparent,
            Child = inner,
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        // 【悬停色不能盖住选中色】
        // 选中的行被划走、再划回来时,还原成底色会把选中标记擦掉 ——
        // 用户看到的是「我明明选着它,一碰就没了」。所以移出时按选中状态还原。
        var hover = ThemeLookup.Brush("HoverFillBrush");
        var dim = ThemeLookup.Brush("TextDimBrush");
        var bright = ThemeLookup.Brush("TextBrush");
        row.PointerEntered += (_, _) =>
        {
            if (!isSelected())
                row.Background = hover;
            label.Foreground = bright;
        };
        row.PointerExited += (_, _) =>
        {
            PaintRow(row, isSelected());
            label.Foreground = isParent ? ThemeLookup.Brush("TextFaintBrush") : dim;
        };

        return row;
    }

    private static Path Icon(string key, double size, string brushKey)
    {
        return new Path
        {
            Classes = { "glyph", "glyphFit" },
            Width = size,
            Height = size,
            // Path 的 Fill 默认是黑色,封闭几何不置空就会被填成黑块。
            Fill = Brushes.Transparent,
            Stroke = ThemeLookup.Brush(brushKey),
            Data = ThemeLookup.IconGeometry(key),
        };
    }

    private static Button SmallIconButton(string iconKey, double size, string tip, Action onClick, bool showToolTip = true)
    {
        var button = new Button
        {
            Classes = { "topToolIcon" },
            Content = Icon(iconKey, size, "TextFaintBrush"),
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (showToolTip)
            ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private static Button SmallTextButton(string text, string tip, Action onClick)
    {
        var button = new Button
        {
            Classes = { "chrome" },
            Content = text,
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
            Padding = new Thickness(6, 2, 6, 2),
            Margin = new Thickness(2, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTip.SetTip(button, tip);
        AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => onClick();
        return button;
    }

    private void AddLocalNotice(string message)
    {
        var text = ViewText.Plain(message, 11, "TextFaintBrush");
        text.Margin = new Thickness(3, 4, 0, 0);
        _localList.Children.Add(new Border { Child = text });
    }

    private void SetStatus(string message)
    {
        _status = message;
        if (_statusText is not null)
            _statusText.Text = message;
    }

    /// <summary>远端路径的上一级。</summary>
    private static string ParentOf(string path)
    {
        if (string.IsNullOrEmpty(path) || path == "/")
            return "/";

        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    /// <summary>把一个名字接到远端目录后面。</summary>
    private static string RemoteJoin(string directory, string name) =>
        SafePath.CombineRemote(directory, name);
}
