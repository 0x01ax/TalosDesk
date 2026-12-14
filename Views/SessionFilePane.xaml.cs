using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk.Agent;
using TalosDesk.Hosts;
using TalosDesk.Sessions;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// 会话底部的文件面板。
///
/// 【它跟 <see cref="SftpView"/> 的分工】
/// SftpView 是工作区里的独立页面,自己管连接;这里是贴在会话下面的一条,
/// 连接由会话提供 —— 终端已经连上了,面板直接用同一套凭据再开一条 SFTP 连接。
///
/// 【为什么是两条连接而不是复用终端那条】
/// SSH 的传输循环在一条连接上只能串行跑。终端正忙着收发命令的时候,
/// 文件操作没法插进去排队 —— 用户会看到「传文件时终端卡住了」。
/// 所以另开一条,互不干扰。
///
/// 【网络设备没有 SFTP】
/// 交换机、路由器这类设备能开 SSH 终端,但没有 SFTP 子系统。
/// 这种情况下面板会自己安静地收起,不做任何打扰(见 <see cref="SftpCapability"/>)。
/// </summary>
public partial class SessionFilePane : UserControl, IDisposable
{
    /// <summary>
    /// 远端条目在拖拽时用的自定义格式。
    ///
    /// 【为什么不用文件路径】
    /// 远端的东西在本机并不存在,给不出一个能直接读的本地路径。
    /// 所以拖的时候把「远端路径 + 名字 + 大小」打包带走,
    /// 落到本机那一栏时再照着这个信息去远端取。
    /// </summary>
    public const string RemoteDragFormat = "TalosDesk.RemoteEntry";

    /// <summary>拖拽里带的那份远端信息。</summary>
    private sealed record RemoteDragPayload(string FullPath, string Name, bool IsDirectory, long Size);

    /// <summary>本机栏的一行。</summary>
    private sealed record LocalItem(Border Row, string Path, string Name, bool IsDirectory);

    /// <summary>远端栏的一行。</summary>
    private sealed record RemoteItem(Border Row, SftpEntry Entry);

    /// <summary>面板这一侧。键盘快捷键要分清「用户正在看哪一栏」。</summary>
    private enum PaneSide { Local, Remote }

    private SftpClient? _client;
    private SftpClientContext? _clientContext;
    private SshOptions? _options;
    private CancellationTokenSource? _lifetime;
    private CancellationTokenSource? _connectionCts;
    private int _connectionGeneration;
    private int _navigationGeneration;
    private bool _disposed;
    private string _localPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private string _remotePath = "/";

    // 【多选:两栏各一份「行清单 + 选中集合 + 锚点」】
    //
    // 行清单是顺序表,选中集合存的是下标。换目录时两份一起清 ——
    // 留着旧下标的话,用户按「下载」会下到隔壁目录里同名的那个文件。
    private readonly List<LocalItem> _localItems = new();
    private readonly Dictionary<Border, int> _localIndex = new();
    private readonly SelectionModel _localSelection = new();

    private readonly List<RemoteItem> _remoteItems = new();
    private readonly Dictionary<Border, int> _remoteIndex = new();
    private readonly SelectionModel _remoteSelection = new();

    private PaneSide _lastSide = PaneSide.Local;

    // 【剪贴板:面板自己记账】
    //
    // 不走系统剪贴板。远端文件在本机并不存在,真放进去也只是一个不存在的路径,
    // 别的程序拿去用只会莫名其妙;而且系统剪贴板里塞私货会打扰用户。
    private bool _clipFromRemote;
    private RemoteDragPayload[] _clipRemote = Array.Empty<RemoteDragPayload>();
    private (string Path, string Name, bool IsDirectory)[] _clipLocal = Array.Empty<(string, string, bool)>();

    // 【传输队列】
    //
    // 一次传一批:每个任务串行跑,状态栏报「正在传 3/12」。
    // 串行不是偷懒 —— SFTP 一条连接本来就是请求应答式的,
    // 并发几条只会互相排队,还会把进度搅乱。
    private readonly Queue<TransferJob> _jobs = new();
    private CancellationTokenSource? _jobCts;
    private bool _pumping;
    private int _jobTotal;
    private int _jobDone;

    private sealed record TransferJob(string Title, Func<CancellationToken, Task> Run);

    /// <summary>
    /// shell 最近一次报的目录(OSC 7)。
    ///
    /// 【它不是「已经跟到哪了」,而是「上次听说的那个目录」】
    /// 提示符每次重画都会重报同一个目录 —— 面板拿这个挡掉重复,
    /// 否则用户刚在面板里翻到 /var/log,一次回车就被拽回 ~。
    /// 真的 cd 了目录就变了,那时才跟。
    /// </summary>
    private string _lastAnnouncedPath = "";

    /// <summary>
    /// 用户要把某个远端目录交给终端(右键「在终端中打开」)。
    ///
    /// 【面板只报一声,不自己敲命令】
    /// 远端 shell 长什么样只有宿主知道(还有没有活着的窗格、要不要加引号),
    /// 面板管好自己这一栏就够。
    /// </summary>
    public event Action<string>? RevealInShell;

    public SessionFilePane()
    {
        InitializeComponent();
        _lifetime = new CancellationTokenSource();

        // 【面板要自己接键】
        // F2 改名、Delete 删除、Ctrl+A 全选、Ctrl+C/V 复制粘贴、F5 刷新、Esc 取消批量。
        // 不设 Focusable 的话,点完一行焦点还在终端上,这些键全被终端吃掉 ——
        // 用户会以为面板根本不支持键盘。
        Focusable = true;
        PreviewKeyDown += OnPaneKeyDown;

        LoadLocal();
        UpdateSelectionUi();
    }

    /// <summary>
    /// 用这套参数把远端连上。
    ///
    /// 失败不弹窗 —— 调用方(主窗口)已经知道结果了,会自己决定要不要提示。
    /// 这里只是安静地把面板留在「未连接」状态。
    /// </summary>
    public async Task<bool> ConnectAsync(SshOptions options)
    {
        if (_disposed || _lifetime is null)
            return false;

        _options = options;
        var token = BeginConnection();
        var source = _connectionCts;
        var generation = _connectionGeneration;
        var contextPublished = false;
        SetStatus("正在连接…");
        CancelButton.Content = "取消";
        CancelButton.IsEnabled = true;

        try
        {
            var client = await Task.Run(() =>
                SftpClient.Open(options.ToConnectOptions(), line => AppLog.Write($"[sftp] {line}"), token), token);

            if (_disposed || generation != _connectionGeneration || token.IsCancellationRequested)
            {
                _ = Task.Run(client.Dispose);
                return false;
            }

            var context = new SftpClientContext(client, generation, token);
            _client = client;
            _clientContext = context;
            contextPublished = true;
            _remotePath = client.Home;
            _lastAnnouncedPath = "";
            RemoteTitle.Text = $"远端 · {options.User}@{options.Host}";
            SetStatus($"已连接 {options.Host}:{options.Port}");

            await ReloadRemoteAsync(context);
            return IsCurrent(context);
        }
        catch (OperationCanceledException) when (generation != _connectionGeneration || _disposed)
        {
            return false;
        }
        catch (Exception ex)
        {
            // 记完整堆栈 —— 只报 Message 看不出 WPF 跨线程访问发生在哪一行。
            AppLog.Write($"SFTP 连接失败 {options.Host}: {ex}");
            if (generation == _connectionGeneration && !_disposed)
            {
                InvalidateConnection();
                SetStatus(ex is OperationCanceledException ? "连接已取消" : $"未连接:{ex.Message}");
            }
            return false;
        }
        finally
        {
            // 已发布的 client 由 InvalidateConnection 排在 client.Dispose 之后释放 CTS;
            // 尚在 Open 的旧尝试则在这里收尾,避免令牌源被提前释放。
            if (!contextPublished && source is not null && !ReferenceEquals(source, _connectionCts))
                source.Dispose();
        }
    }

    private CancellationToken BeginConnection()
    {
        InvalidateConnection();
        _connectionGeneration++;
        _navigationGeneration++;
        _connectionCts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token);
        return _connectionCts.Token;
    }

    private void InvalidateConnection()
    {
        var context = _clientContext;
        var source = _connectionCts;
        _client = null;
        _clientContext = null;
        _connectionCts = null;
        _connectionGeneration++;
        _navigationGeneration++;
        source?.Cancel();
        if (context is not null)
            _ = Task.Run(() => { context.Client.Dispose(); source?.Dispose(); });
    }

    private bool IsCurrent(SftpClientContext context) =>
        !_disposed && ReferenceEquals(_clientContext, context) && ReferenceEquals(_client, context.Client);

    /// <summary>当前尝试仍在连接,或已经持有可用 client;调用方据此避免撤掉更新的连接。</summary>
    internal bool HasActiveConnection => !_disposed && (_connectionCts is not null || CurrentContext is not null);

    private SftpClientContext? CurrentContext =>
        _clientContext is { } context && IsCurrent(context) ? context : null;

    private bool DisconnectIfCurrent(SftpClientContext context)
    {
        if (!IsCurrent(context))
            return false;
        Disconnect();
        return true;
    }

    /// <summary>断开,把远端那一栏清空。</summary>
    public void Disconnect()
    {
        InvalidateConnection();
        CancelQueue();
        ClearRemoteRows();
        RemoteList.Children.Clear();
        RemoteTitle.Text = "远端";
        _remotePath = "/";
        _lastAnnouncedPath = "";
        RemotePathText.Text = "/";
        CancelButton.Content = _options is null ? "取消" : "重连";
        CancelButton.IsEnabled = _options is not null && !_disposed;
        UpdateSelectionUi();
        SetStatus("未连接");
    }

    private async void OnCancel(object sender, RoutedEventArgs e)
    {
        if (_client is not null || _connectionCts is not null)
        {
            Disconnect();
            SetStatus("已取消,当前连接已作废");
            return;
        }

        if (_options is { } options)
            await ConnectAsync(options);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        InvalidateConnection();
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _lifetime = null;
    }

    // ---- 本机 ----

    private void LoadLocal()
    {
        LocalPathText.Text = _localPath;
        ClearLocalRows();
        LocalList.Children.Clear();

        // 清空行就把「上传」一起按灰:以前换目录后按钮还亮着,
        // 点下去只会说「先在左边选文件」—— 界面在邀请用户去点一个空操作。
        UpdateSelectionUi();

        if (_localPath.Length > 0)
        {
            var parent = Path.GetDirectoryName(_localPath);
            if (!string.IsNullOrEmpty(parent) && parent != _localPath)
                LocalList.Children.Add(BuildLocalRow("..", true, "", parent, isParent: true));
        }

        try
        {
            // 【目录和文件分开取】
            //
            // Directory.EnumerateFileSystemEntries 会把两种都吐出来,
            // 而 FileInfo 对着一个目录路径不会报错,只是 IsDirectory 永远是 false ——
            // 目录就会被当成文件,双击进去失败。
            // 所以这里分两次取,各自知道自己是啥。
            var entries = new List<(string Name, bool IsDirectory, string Path)>();

            foreach (var dir in Directory.EnumerateDirectories(_localPath))
                entries.Add((Path.GetFileName(dir), true, dir));

            foreach (var file in Directory.EnumerateFiles(_localPath))
                entries.Add((Path.GetFileName(file), false, file));

            foreach (var entry in entries.OrderByDescending(e => e.IsDirectory)
                         .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase))
            {
                LocalList.Children.Add(BuildLocalRow(entry.Name, entry.IsDirectory, "", entry.Path));
            }
        }
        catch (Exception ex)
        {
            // 本机这一栏的错要写在本机这一栏里 —— 以前写成远端那种空行,
            // 结果是「左边列不出来,提示却出现在右边」。
            AddLocalNotice($"列目录失败:{ex.Message}");
        }
    }

    private Border BuildLocalRow(string name, bool isDirectory, string detail, string fullPath, bool isParent = false)
    {
        // 先声明再赋值:悬停/选中判断要引用这一行自己,而它得等 BuildRow 返回才存在。
        Border? row = null;
        row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent,
            () => IsSelected(_localIndex, _localSelection, row!));

        if (!isParent)
        {
            _localIndex[row] = _localItems.Count;
            _localItems.Add(new LocalItem(row, fullPath, name, isDirectory));
        }

        // 【★ 为什么用 PreviewMouseLeftButtonDown 而不是 MouseLeftButtonUp】
        //
        // 之前这一行挂在 MouseLeftButtonUp 上,按双击毫无反应 ——
        // 原因有两个:
        //   1. MouseLeftButtonUp 是**冒泡**事件。行里套着 Path/TextBlock,
        //      按下时焦点会跳到最近的可聚焦祖先,鼠标捕获随之易主,
        //      抬起事件就不在原来的行上了,冒泡链也就断了。
        //   2. ClickCount 是**抬起**时才算出来的,中途任何一次焦点/捕获变化
        //      都会让它退回 1 —— 于是「双击」被当成两次单击。
        //
        // Preview 是**隧道**事件:从根往下传,必经这一行。
        // 就算孩子把事件标成 Handled,也拦不住它 —— 双击因此稳了。
        WireRow(row,
            onClick: () => SelectLocal(row),
            onDoubleClick: () =>
            {
                if (isDirectory)
                {
                    _localPath = fullPath;
                    LoadLocal();
                    SetStatus($"本机 · {_localPath}");
                }
                else
                {
                    // 双击文件 = 选中它(上传按的是按钮,不是双击)。
                    SelectLocal(row);
                }
            },
            dragFactory: () =>
            {
                // 本机文件 → 拖到远端那一栏 = 上传。
                // 拖的是选区里的一行,就把整批一起带走。
                var paths = !isParent && IsSelected(_localIndex, _localSelection, row)
                    ? SelectedLocalPaths()
                    : new[] { fullPath };

                return new DataObject(DataFormats.FileDrop, paths);
            });

        return row;
    }

    private string[] SelectedLocalPaths() =>
        _localSelection.Ordered().Select(i => _localItems[i].Path).ToArray();

    // ---- 远端 ----

    private async Task ReloadRemoteAsync(SftpClientContext? requested = null)
    {
        var context = requested ?? CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var generation = ++_navigationGeneration;
        var path = _remotePath;
        RemotePathText.Text = path;
        ClearRemoteRows();
        RemoteList.Children.Clear();

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(context) || generation != _navigationGeneration)
                return;
            if (ex is OperationCanceledException)
            {
                DisconnectIfCurrent(context);
                SetStatus("已取消,当前连接已作废");
                return;
            }
            AddEmptyRow($"列目录失败:{ex.Message}");
            SetStatus($"列目录失败:{ex.Message}");
            return;
        }

        if (!IsCurrent(context) || generation != _navigationGeneration)
            return;

        RenderRemote(path, entries);
    }

    /// <summary>
    /// 把已经列好的一栏画上去。
    ///
    /// 手动翻目录和跟随 shell 目录最后都落到这里 —— 两条路的差别只在
    /// 「列失败了怎么办」,画的是同一栏东西,不该有两份实现各自长歪。
    /// </summary>
    private void RenderRemote(string path, IReadOnlyList<SftpEntry> entries)
    {
        RemotePathText.Text = path;
        ClearRemoteRows();
        RemoteList.Children.Clear();

        if (path != "/" && path.Length > 0)
            RemoteList.Children.Add(BuildRemoteRow("..", true, "", ParentOf(path), isParent: true));

        foreach (var entry in entries)
            RemoteList.Children.Add(BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry));

        UpdateSelectionUi();
        SetStatus($"{path} · {entries.Count} 项");
    }

    // ---- 跟随 shell 目录 ----

    /// <summary>
    /// shell 报了它现在所在的目录(OSC 7)。真的换了目录才跟过去。
    ///
    /// 【★ 三条规矩】
    ///   1. 只认「和上次听说不一样的」目录 —— 提示符每重画一次都会重报同一个目录,
    ///      那不是换目录。不挡这一下,用户刚在面板里翻到别处,敲个回车就被拽回去。
    ///   2. 列不出来就不动:面板留在原来那一栏,不刷成一片空白,也不报错。
    ///      跟随是机器自己动的,失败就该悄悄留在原地。
    ///   3. 没连上、已释放、路径不绝对 —— 一律当没收到。
    /// </summary>
    public void FollowRemote(string path)
    {
        if (_disposed || CurrentContext is null)
            return;

        var directory = NormalizeRemotePath(path);
        if (directory.Length == 0 || directory == _lastAnnouncedPath)
            return;

        _lastAnnouncedPath = directory;
        if (directory == _remotePath)
            return;

        _ = FollowRemoteAsync(directory);
    }

    /// <summary>
    /// 先列,列成了再换栏 —— 和手动翻目录(先换路径再列)刚好相反。
    ///
    /// 手动翻是用户明确要去:列不出来也得让他看到「这里列不出来」;
    /// 跟随不是,失败了留在原地才对。
    /// </summary>
    private async Task FollowRemoteAsync(string path)
    {
        var context = CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var generation = ++_navigationGeneration;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception)
        {
            // 没权限、目录刚被删、连接抖一下:都不值得打扰。
            return;
        }

        if (!IsCurrent(context) || generation != _navigationGeneration)
            return;

        _remotePath = path;
        RenderRemote(path, entries);
    }

    /// <summary>
    /// shell 报来的路径整理成面板的形状:去空白、去尾斜杠、只收绝对路径。
    ///
    /// OSC 7 那边已经校过一遍,这里再兜一次 —— 面板是最后一道关口,
    /// 进来一个半截路径就是一次「列目录失败」白闪。
    /// </summary>
    private static string NormalizeRemotePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return "";

        var trimmed = path.Trim();
        if (trimmed[0] != '/')
            return "";

        trimmed = trimmed.TrimEnd('/');
        return trimmed.Length == 0 ? "/" : trimmed;
    }

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath,
        SftpEntry? entry = null, bool isParent = false)
    {
        Border? row = null;
        row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent,
            () => IsSelected(_remoteIndex, _remoteSelection, row!));

        if (!isParent && entry is not null)
        {
            _remoteIndex[row] = _remoteItems.Count;
            _remoteItems.Add(new RemoteItem(row, entry));
        }

        WireRow(row,
            onClick: () => SelectRemote(row),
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
                        EnqueueDownloads(new[] { new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size) });
                }
            },
            dragFactory: () =>
            {
                if (entry is null)
                    return null;

                // 远端文件 → 拖到本机那一栏 = 下载。拖的是选区里的一行,就带走整批。
                var payloads = IsSelected(_remoteIndex, _remoteSelection, row)
                    ? SelectedRemotePayloads()
                    : new[] { new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size) };

                var data = new DataObject();
                data.SetData(RemoteDragFormat, payloads);
                data.SetData("Text", payloads[0].FullPath);
                return data;
            });

        if (!isParent && entry is not null)
        {
            // 【右键不许误伤】点在没选中的行上,先把选区换成它 ——
            // 否则菜单里的「删除」会对着一批用户没打算管的文件动手。
            row.PreviewMouseRightButtonDown += (_, _) =>
            {
                if (IsSelected(_remoteIndex, _remoteSelection, row))
                    Focus();
                else
                    SelectRemote(row);
            };

            row.ContextMenu = BuildRemoteMenu(entry);
        }

        return row;
    }

    /// <summary>远端那一行的右键菜单。作用对象永远是「当前选区」,不是右键那一条。</summary>
    private ContextMenu BuildRemoteMenu(SftpEntry entry)
    {
        var menu = new ContextMenu { Style = (Style)FindResource("MenuDark") };

        var download = new MenuItem { Header = "下载到本机", Style = (Style)FindResource("MenuItemDark") };
        download.Click += (_, _) => EnqueueDownloads(SelectedRemotePayloads());
        menu.Items.Add(download);

        var copy = new MenuItem { Header = "复制", Style = (Style)FindResource("MenuItemDark") };
        copy.Click += (_, _) => CopySelection();
        menu.Items.Add(copy);

        // 列表行按下即被捕获拿去拖拽,行内文字选不中 —— 远端路径从这里取。
        var copyPath = new MenuItem { Header = "复制路径", Style = (Style)FindResource("MenuItemDark") };
        copyPath.Click += (_, _) =>
        {
            var paths = SelectedRemotePayloads();
            if (paths.Length > 0)
                Clipboard.SetText(string.Join(Environment.NewLine, paths.Select(p => p.FullPath)));
        };
        menu.Items.Add(copyPath);

        var rename = new MenuItem { Header = "重命名", Style = (Style)FindResource("MenuItemDark") };
        rename.Click += (_, _) => _ = RenameRemoteAsync(entry);
        menu.Items.Add(rename);

        var delete = new MenuItem { Header = "删除", Style = (Style)FindResource("MenuItemDark") };
        delete.Click += (_, _) => _ = DeleteSelectedRemoteAsync();
        menu.Items.Add(delete);

        if (entry.IsDirectory)
        {
            menu.Items.Add(new Separator());

            // 跟随是「终端 cd,面板跟着走」。这条是反方向:面板翻到了,
            // 顺手让终端也过来,省得把路径再手打一遍。
            var reveal = new MenuItem { Header = "在终端中打开此目录", Style = (Style)FindResource("MenuItemDark") };
            reveal.Click += (_, _) => RevealInShell?.Invoke(entry.FullPath);
            menu.Items.Add(reveal);
        }

        return menu;
    }

    private RemoteDragPayload[] SelectedRemotePayloads() =>
        _remoteSelection.Ordered()
            .Select(i => _remoteItems[i].Entry)
            .Select(e => new RemoteDragPayload(e.FullPath, e.Name, e.IsDirectory, e.Size))
            .ToArray();

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    // ---- 行的鼠标行为 ----

    /// <summary>
    /// 给一行装上「单击选中 / 双击打开 / 按住拖走」这三件事。
    ///
    /// 【★ 拖拽的启动条件】
    /// 按下之后移动超过系统的最小拖动距离才起拖 —— 否则双击时
    /// 手抖一下就变成拖拽,双击打开目录就废了。
    /// </summary>
    private void WireRow(Border row, Action onClick, Action onDoubleClick, Func<DataObject?>? dragFactory)
    {
        Point downPoint = default;
        var dragging = false;

        row.PreviewMouseLeftButtonDown += (_, e) =>
        {
            downPoint = e.GetPosition(this);
            dragging = false;

            // 【★ 双击的处理要往后放一拍】
            //
            // 双击目录 = 换掉整个列表。这一行的元素在事件还没走完的时候
            // 就被从可视树上摘掉了 —— WPF 里这会让后续的 MouseUp / CaptureMouse
            // 找不着对象,行为随版本变。稳妥做法:先记下要干什么,
            // 等这一轮鼠标事件走完再执行。
            if (e.ClickCount >= 2)
                Dispatcher.BeginInvoke(() => onDoubleClick(), DispatcherPriority.Input);
            else
                onClick();

            // 【★ 按下就抓住鼠标】
            //
            // 不抓的话,鼠标一旦移出这一行,Move 事件就不再送到这一行,
            // 拖拽根本起不来 —— 用户必须「按住不动地移出」才行,那不叫拖拽。
            if (dragFactory is not null && e.ClickCount == 1)
                row.CaptureMouse();
        };

        row.PreviewMouseLeftButtonUp += (_, _) =>
        {
            // 没起成拖的,这里把捕获松开;起成拖的已经自己放掉了。
            if (!dragging && row.IsMouseCaptured)
                row.ReleaseMouseCapture();
        };

        row.PreviewMouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed || dragging || dragFactory is null)
                return;

            var moved = e.GetPosition(this) - downPoint;
            if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
                return;

            var data = dragFactory();
            if (data is null)
                return;

            dragging = true;

            // DoDragDrop 要自己管鼠标,先把捕获交出去。
            if (row.IsMouseCaptured)
                row.ReleaseMouseCapture();

            try
            {
                DragDrop.DoDragDrop(row, data, DragDropEffects.Copy);
            }
            catch (Exception ex)
            {
                AppLog.Write($"拖拽失败: {ex.Message}");
            }
        };
    }

    // ---- 拖放:落点 ----

    /// <summary>远端那一栏接收本机文件 → 上传(一批一起排队)。</summary>
    private void OnRemoteDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || paths.Length == 0)
            return;

        e.Handled = true;
        EnqueueUploads(paths);
    }

    /// <summary>本机那一栏接收远端条目 → 下载(一批一起排队)。</summary>
    private void OnLocalDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(RemoteDragFormat) is not { } data)
            return;

        e.Handled = true;

        // 拖一个和拖十个走同一条路 —— 两种载荷只是外面那层壳不一样。
        var payloads = data switch
        {
            RemoteDragPayload[] many => many,
            RemoteDragPayload one => new[] { one },
            _ => Array.Empty<RemoteDragPayload>(),
        };

        EnqueueDownloads(payloads);
    }

    /// <summary>远端那一栏:本机文件可以放上来 → 上传。</summary>
    private void OnRemoteDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    /// <summary>本机那一栏:远端条目可以放下来 → 下载。</summary>
    private void OnLocalDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(RemoteDragFormat))
        {
            e.Effects = DragDropEffects.Copy;
            e.Handled = true;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
    }

    // ---- 传输队列 ----

    /// <summary>面板所在的窗口(弹确认框、输入框要它做属主)。</summary>
    private Window? Owner => Window.GetWindow(this);

    /// <summary>把一批本机路径排进上传队列。</summary>
    private void EnqueueUploads(IEnumerable<string> localPaths)
    {
        if (CurrentContext is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var jobs = localPaths
            .Select(path => new TransferJob($"↑ {Path.GetFileName(path)}",
                token => UploadLocalAsync(path, token)))
            .ToList();

        Enqueue(jobs);
    }

    private void EnqueueDownloads(IEnumerable<RemoteDragPayload> payloads)
    {
        if (CurrentContext is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var jobs = payloads
            .Select(payload => new TransferJob($"↓ {payload.Name}",
                token => DownloadRemoteAsync(payload, token)))
            .ToList();

        Enqueue(jobs);
    }

    private void Enqueue(IReadOnlyList<TransferJob> jobs)
    {
        if (jobs.Count == 0)
            return;

        foreach (var job in jobs)
            _jobs.Enqueue(job);

        _jobTotal += jobs.Count;
        _ = PumpAsync();
    }

    /// <summary>
    /// 一个一个把队列跑完。
    ///
    /// 【★ 单个失败不中止整批】
    /// 十个文件里有一个没权限,用户要的是「其余九个成功」,
    /// 而不是「第一个失败就全停,剩下九个自己一个个重来」。
    /// 只有两种情况下必须停:连接断了、或者用户按了 Esc —— 那时后面的也跑不动了。
    /// </summary>
    private async Task PumpAsync()
    {
        if (_pumping)
            return;

        _pumping = true;
        try
        {
            while (_jobs.Count > 0)
            {
                if (_disposed)
                    break;

                if (CurrentContext is not { } context)
                {
                    _jobs.Clear();
                    break;
                }

                var job = _jobs.Dequeue();
                SetStatus($"{job.Title}  ({++_jobDone}/{_jobTotal})");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime!.Token, context.Token);
                _jobCts = cts;
                try
                {
                    await job.Run(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _jobs.Clear();
                    SetStatus(context.Token.IsCancellationRequested ? "连接已断开,传输中止" : "已取消传输");
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus($"{job.Title} 失败:{ex.Message}");
                }
                finally
                {
                    _jobCts = null;
                }
            }
        }
        finally
        {
            _jobTotal = 0;
            _jobDone = 0;
            _pumping = false;

            // 【刷新不能把刚说完的话抹掉】
            // RefreshBothAsync 会把状态栏改成「路径 · N 项」。批量传输的结尾
            // ——尤其是「已取消传输」—— 一旦被这句话盖掉,用户按了 Esc 看上去什么都没发生。
            var summary = StatusText.Text;

            // finally 里不能 return(C# 不允许从 finally 里离开),所以收尾全包在 if 里。
            if (!_disposed)
            {
                // 传完/删完/改完名之后两栏一起对齐 —— 让用户自己按刷新是不体面的。
                await RefreshBothAsync();

                if (!_disposed && !_pumping && CurrentContext is not null)
                {
                    if (summary.Length > 0)
                        SetStatus(summary);

                    // 【刷新这段时间里又排进来的】RefreshBothAsync 是 await,消息泵在转,
                    // 用户完全可能又拖一批下来。Enqueue 那边看到 _pumping 还是 false 会自己起泵;
                    // 但这个空档里已经排进来的那一批没人管,所以这里再兜一次。
                    if (_jobs.Count > 0)
                        _ = PumpAsync();
                }
            }
        }
    }

    /// <summary>按 Esc:停掉这一批。正在传的那一条也会被掐断。</summary>
    private void CancelQueue()
    {
        if (_jobCts is null && _jobs.Count == 0)
            return;

        _jobs.Clear();
        _jobCts?.Cancel();
    }

    private async Task RefreshBothAsync()
    {
        if (_disposed)
            return;

        LoadLocal();
        await ReloadRemoteAsync();
    }

    // ---- 键盘 ----

    private void OnPaneKeyDown(object sender, KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

        switch (e.Key)
        {
            case Key.F5:
                e.Handled = true;
                _ = RefreshBothAsync();
                break;

            case Key.F2:
                e.Handled = true;
                if (_lastSide != PaneSide.Remote)
                    SetStatus("改名只在远端那一栏");
                else if (SingleRemote() is { } rename)
                    _ = RenameRemoteAsync(rename);
                else
                    SetStatus("先选中一个条目再改名");
                break;

            case Key.Delete:
                e.Handled = true;
                if (_lastSide == PaneSide.Remote)
                    _ = DeleteSelectedRemoteAsync();
                else
                    SetStatus("面板只删远端;本机的文件请在资源管理器里删");
                break;

            case Key.A when ctrl:
                e.Handled = true;
                if (_lastSide == PaneSide.Local)
                    _localSelection.SelectAll(_localItems.Count);
                else
                    _remoteSelection.SelectAll(_remoteItems.Count);

                PaintSelection();
                UpdateSelectionUi();
                break;

            case Key.C when ctrl:
                e.Handled = true;
                CopySelection();
                break;

            case Key.V when ctrl:
                e.Handled = true;
                PasteSelection();
                break;

            case Key.Escape when _jobCts is not null || _jobs.Count > 0:
                e.Handled = true;
                CancelQueue();
                break;
        }
    }

    /// <summary>选区里正好一个远端条目时把它交出来,否则 null。</summary>
    private SftpEntry? SingleRemote()
    {
        if (_remoteSelection.Count != 1)
            return null;

        var index = _remoteSelection.Ordered()[0];
        return index < _remoteItems.Count ? _remoteItems[index].Entry : null;
    }

    // ---- 复制 / 粘贴 ----

    private void CopySelection()
    {
        if (_lastSide == PaneSide.Remote)
        {
            var picks = SelectedRemotePayloads();
            if (picks.Length == 0)
            {
                SetStatus("先选中要复制的条目");
                return;
            }

            _clipFromRemote = true;
            _clipRemote = picks;
            _clipLocal = Array.Empty<(string, string, bool)>();
            SetStatus($"已复制 {picks.Length} 项");
            return;
        }

        var paths = SelectedLocalPaths();
        if (paths.Length == 0)
        {
            SetStatus("先选中要复制的文件");
            return;
        }

        _clipFromRemote = false;
        _clipLocal = paths
            .Select(p => (p, Path.GetFileName(p), Directory.Exists(p)))
            .ToArray();
        _clipRemote = Array.Empty<RemoteDragPayload>();
        SetStatus($"已复制 {paths.Length} 项");
    }

    /// <summary>
    /// 粘到「用户正在看的那一栏」。
    ///
    /// 【为什么同栏粘贴直接拒绝】
    /// 远端到远端要「读出来再写回去」,和「传到本机再传回去」一样慢,
    /// 却更危险(写坏一半没人知道)。同栏请用重命名,或者拖到另一栏再拖回来。
    /// </summary>
    private void PasteSelection()
    {
        if (_clipFromRemote)
        {
            if (_clipRemote.Length == 0)
            {
                SetStatus("剪贴板是空的");
                return;
            }

            if (_lastSide == PaneSide.Remote)
            {
                SetStatus("同栏粘贴没有意义 —— 换到左边那一栏再粘");
                return;
            }

            EnqueueDownloads(_clipRemote);
            return;
        }

        if (_clipLocal.Length == 0)
        {
            SetStatus("剪贴板是空的");
            return;
        }

        if (_lastSide == PaneSide.Local)
        {
            SetStatus("同栏粘贴没有意义 —— 换到右边那一栏再粘");
            return;
        }

        EnqueueUploads(_clipLocal.Select(t => t.Path));
    }

    // ---- 删除 / 改名(远端)----

    /// <summary>
    /// 删远端选中的一批。
    ///
    /// 【删之前一定问】远端没有回收站,删掉就是删掉。批量删除尤其不能「点了就没了」。
    /// </summary>
    private async Task DeleteSelectedRemoteAsync()
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var picks = SelectedRemotePayloads();
        if (picks.Length == 0)
        {
            SetStatus("先选中要删的条目");
            return;
        }

        var what = picks.Length == 1 ? $"「{picks[0].Name}」" : $"这 {picks.Length} 项";
        if (Owner is { } owner)
        {
            var answer = MessageBox.Show(owner, $"删除远端{what}?", "删除",
                MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK)
                return;
        }

        var failed = 0;
        foreach (var pick in picks)
        {
            if (!IsCurrent(context))
                return;

            try
            {
                await Task.Run(() =>
                {
                    // 目录只删空的:递归删除是另一个量级的破坏力,不该藏在面板的 Del 键后面。
                    if (pick.IsDirectory)
                        context.Client.DeleteDirectory(pick.FullPath, context.Token);
                    else
                        context.Client.DeleteFile(pick.FullPath, context.Token);
                }, context.Token);
            }
            catch (Exception ex)
            {
                failed++;
                AppLog.Write($"删除失败 {pick.FullPath}: {ex.Message}");
            }
        }

        SetStatus(failed == 0
            ? $"已删除 {picks.Length} 项"
            : $"删了 {picks.Length - failed} 项,{failed} 项失败(目录非空或有权限限制)");

        await ReloadRemoteAsync();
    }

    private async Task RenameRemoteAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        var name = PromptDialog.Ask(Owner, "重命名", $"重命名「{entry.Name}」为:", entry.Name, "重命名");
        if (name is null || name == entry.Name)
            return;

        if (name.Contains('/') || name is "." or "..")
        {
            SetStatus("名字里不能带 /,也不能是 . 或 ..");
            return;
        }

        try
        {
            var target = RemoteJoin(ParentOf(entry.FullPath), name);
            await Task.Run(() => context.Client.Rename(entry.FullPath, target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus($"已重命名为 {name}");
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"重命名失败:{ex.Message}");
        }
    }

    // ---- 传输 ----

    /// <summary>
    /// 把本机的一个文件(或整棵目录树)传到当前远端目录。
    ///
    /// 【token 是队列给的】它连着面板的 lifetime 和这条 SFTP 连接。
    /// 用户按 Esc 取消时,只有这一批会停 —— 连接本身不动;连接真断了,
    /// 取消由 context.Token 传上来,那时才把面板置成断开。
    /// </summary>
    private async Task UploadLocalAsync(string localPath, CancellationToken token)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        try
        {
            SafePath.RejectReparsePoint(localPath);
            if (Directory.Exists(localPath))
            {
                var name = Path.GetFileName(localPath.TrimEnd(Path.DirectorySeparatorChar));
                await UploadDirectoryAsync(context, localPath, RemoteJoin(_remotePath, name), token);
            }
            else if (File.Exists(localPath))
            {
                var fileName = Path.GetFileName(localPath);
                await UploadFileAsync(context, localPath, RemoteJoin(_remotePath, fileName), token);
            }
        }
        catch (Exception ex)
        {
            // 只有「连接没了」才拆面板;用户取消不该把好好的连接一起作废。
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"上传失败:{ex.Message}");
        }
    }

    private async Task<bool> UploadDirectoryAsync(SftpClientContext context, string localDir, string remoteDir,
        CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        ShowJobStatus($"正在上传目录 {Path.GetFileName(localDir)}…");

        try
        {
            SafePath.EnsureLocalSourceDirectory(localDir);
            SafePath.ValidateRemotePath(remoteDir);
            if (!context.Client.Extensions.Contains("lstat@openssh.com"))
                throw new NotSupportedException("服务端未声明 lstat@openssh.com,拒绝递归上传");

            var existing = await Task.Run(() => context.Client.LStat(remoteDir, token), token);
            if (existing is null)
                await Task.Run(() => context.Client.CreateDirectory(remoteDir, token), token);
            else if (existing.IsSymbolicLink || !existing.IsDirectory)
                throw new IOException($"远端目录目标不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            else
                AppLog.Write($"建远端目录失败: {remoteDir} {ex.Message}");
            if (IsCurrent(context))
                SetStatus($"上传目录失败:{ex.Message}");
            return false;
        }

        try
        {
            foreach (var dir in SafePath.EnumerateDirectories(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadDirectoryAsync(context, dir, RemoteJoin(remoteDir, Path.GetFileName(dir)), token))
                    return false;
            }

            foreach (var file in SafePath.EnumerateFiles(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadFileAsync(context, file, RemoteJoin(remoteDir, Path.GetFileName(file)), token))
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            else
                AppLog.Write($"递归上传失败: {localDir} {ex.Message}");
            if (IsCurrent(context))
                SetStatus($"递归上传失败:{ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 报进度。进度回调是「锦上添花」,它出问题不能把传输本身带崩。
    ///
    /// 【★ 为什么这里要兜一层】
    /// 进度回调是在 <c>client.Download</c> 的后台线程里被调用的,
    /// 它一抛异常,整个下载就被当成「失败」——
    /// 用户看到的是「下载失败:某个跟下载毫无关系的异常」。
    /// 所以这里吞掉异常,只记日志:进度条少更新一次没人会怪它,
    /// 但传输被误杀用户会直接放弃用这个功能。
    /// </summary>
    private static void ReportProgress(TransferRecord journal, long done, long total)
    {
        try
        {
            TransferJournal.Report(journal, done, total);
        }
        catch (Exception ex)
        {
            AppLog.Write($"报传输进度失败(忽略): {ex.Message}");
        }
    }

    /// <summary>
    /// 传一个文件。
    ///
    /// 【resume: true —— 面板没有「续传」按钮】
    /// 独立 SFTP 页面失败后还能点一下续传;面板是「拖进来就走」的地方,
    /// 没人愿意守着一个大文件从头重传。断点文件本来就在(服务端/本机的 .talos-part),
    /// 打开续传就等于「上次没传完的接着传」,用户什么都不用按。
    /// </summary>
    private async Task<bool> UploadFileAsync(SftpClientContext context, string localPath, string remotePath,
        CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        TransferRecord? journal = null;
        try
        {
            SafePath.EnsureLocalSourceFile(localPath);
            var name = Path.GetFileName(localPath);
            var size = new FileInfo(localPath).Length;
            ShowJobStatus($"正在上传 {name}…");

            journal = TransferJournal.Start($"↑ {name}", "上传", size);

            await Task.Run(() => context.Client.Upload(localPath, remotePath,
                done => ReportProgress(journal, done, size), token, resume: true, overwrite: true,
                checkpointChanged: ticket => TransferJournal.BindTicket(journal, ticket.Id)), token);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                ShowJobStatus($"已上传 {name}");
            return true;
        }
        catch (Exception ex)
        {
            if (journal is not null)
                TransferJournal.Finish(journal, ok: false, ex.Message);

            // 只有连接真断了才拆面板;用户按 Esc 不该把好好的连接一起作废。
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"上传失败:{ex.Message}");
            return false;
        }
    }

    private void OnUpload(object sender, RoutedEventArgs e)
    {
        if (CurrentContext is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var paths = SelectedLocalPaths();
        if (paths.Length == 0)
        {
            SetStatus("先在左边选文件(Ctrl/Shift 可多选)");
            return;
        }

        EnqueueUploads(paths);
    }

    private void OnDownload(object sender, RoutedEventArgs e)
    {
        if (CurrentContext is null)
        {
            SetStatus("还没连上远端");
            return;
        }

        var picks = SelectedRemotePayloads();
        if (picks.Length == 0)
        {
            SetStatus("先在右边选条目(Ctrl/Shift 可多选)");
            return;
        }

        EnqueueDownloads(picks);
    }

    /// <summary>
    /// 把一条远端条目(文件或整棵目录树)拉到本机当前目录。
    ///
    /// 【取消的两层含义】token 连着 lifetime 和这条 SFTP 连接。
    /// 用户按 Esc 只是停这一批,连接照旧;连接真的断了,context.Token 才会跟着取消,
    /// 那时才把面板置成断开 —— 两者混为一谈的话,按一次 Esc 就能把用户的会话拆掉。
    /// </summary>
    private async Task<bool> DownloadRemoteAsync(RemoteDragPayload payload, CancellationToken token)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus("还没连上远端");
            return false;
        }

        try
        {
            var target = SafePath.CombineLocal(_localPath, payload.Name);
            return payload.IsDirectory
                ? await DownloadDirectoryAsync(context, payload.FullPath, target, token)
                : await DownloadFileAsync(context, payload.FullPath, target, payload.Size, token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"下载失败:{ex.Message}");
            return false;
        }
    }

    private async Task<bool> DownloadDirectoryAsync(SftpClientContext context, string remoteDir, string localDir,
        CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        ShowJobStatus($"正在下载目录 {Path.GetFileName(remoteDir)}…");

        try
        {
            SafePath.EnsureLocalDirectoryTarget(localDir, _localPath);
            SafePath.ValidateRemotePath(remoteDir);
            if (!context.Client.Extensions.Contains("lstat@openssh.com"))
                throw new NotSupportedException("服务端未声明 lstat@openssh.com,拒绝递归下载");
            var remoteInfo = await Task.Run(() => context.Client.LStat(remoteDir, token), token);
            if (remoteInfo is null || remoteInfo.IsSymbolicLink || !remoteInfo.IsDirectory)
                throw new IOException($"远端目录不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"建本机目录失败:{ex.Message}");
            return false;
        }

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(remoteDir, token), token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"读远端目录失败:{ex.Message}");
            return false;
        }

        foreach (var entry in entries)
        {
            if (!IsCurrent(context))
                return false;
            try
            {
                SafePath.ToLocalName(entry.Name);
                var info = await Task.Run(() => context.Client.LStat(entry.FullPath, token), token)
                    ?? throw new IOException($"远端条目不存在: {entry.FullPath}");
                if (info.IsSymbolicLink)
                    throw new IOException($"拒绝下载远端符号链接: {entry.FullPath}");
                var local = SafePath.CombineLocal(localDir, entry.Name);
                if (info.IsDirectory)
                {
                    if (!await DownloadDirectoryAsync(context, entry.FullPath, local, token))
                        return false;
                }
                else if (!await DownloadFileAsync(context, entry.FullPath, local, info.Size, token))
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                    DisconnectIfCurrent(context);
                if (IsCurrent(context))
                    SetStatus($"递归下载失败:{ex.Message}");
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// 拉一个文件。和上传一样开着 resume:断点文件在本机(.talos-part + SHA256 校验),
    /// 接着传不会把上次那一截当成完整文件交出去。
    /// </summary>
    private async Task<bool> DownloadFileAsync(SftpClientContext context, string remotePath, string localPath,
        long size, CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        var name = Path.GetFileName(localPath);
        ShowJobStatus($"正在下载 {name}…");

        var journal = TransferJournal.Start($"↓ {remotePath}", "下载", size);

        try
        {
            await Task.Run(() => context.Client.Download(remotePath, localPath,
                done => ReportProgress(journal, done, size), token,
                resume: true, overwrite: true, localRoot: _localPath,
                checkpointChanged: ticket => TransferJournal.BindTicket(journal, ticket.Id)), token);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                ShowJobStatus($"已下载 {name}");
            return true;
        }
        catch (Exception ex)
        {
            TransferJournal.Finish(journal, ok: false, ex.Message);
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus($"下载失败:{ex.Message}");
            return false;
        }
    }

    private async void OnUp(object sender, RoutedEventArgs e)
    {
        if (CurrentContext is null)
            return;

        await NavigateRemoteAsync(ParentOf(_remotePath));
    }

    private async void OnRefresh(object sender, RoutedEventArgs e) => await ReloadRemoteAsync();

    // ---- 行 ----

    private Border BuildRow(string iconKey, string name, string detail, bool isParent, Func<bool> isSelected)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 1) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new System.Windows.Shapes.Path
        {
            Style = (Style)FindResource("GlyphFit"),
            Width = 13,
            Height = 13,
            // 【必须置空 Fill】Path 的 Fill 默认是黑色,封闭几何不置空会变成黑块。
            Fill = Brushes.Transparent,
        };
        icon.SetResourceReference(System.Windows.Shapes.Path.DataProperty, iconKey);
        icon.SetResourceReference(System.Windows.Shapes.Path.StrokeProperty, "TextFaintBrush");
        Grid.SetColumn(icon, 0);
        row.Children.Add(icon);

        var text = new TextBlock
        {
            Text = name,
            FontSize = 11.5,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        if (!string.IsNullOrEmpty(detail))
        {
            var size = new TextBlock
            {
                Text = detail,
                FontSize = 10.5,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            size.SetResourceReference(TextBlock.ForegroundProperty, "TextFaintBrush");
            Grid.SetColumn(size, 2);
            row.Children.Add(size);
        }

        var border = new Border
        {
            Padding = new Thickness(3, 2, 3, 2),
            CornerRadius = new CornerRadius(0),
            Background = Brushes.Transparent,
            Child = row,
            Cursor = System.Windows.Input.Cursors.Hand,
        };

        // 【悬停色不能盖住选中色】
        //
        // 选中的行被划走、再划回来时,还原成底色会把选中标记擦掉 ——
        // 用户看到的是「我明明选着它,一碰就没了」。所以移出时按选中状态还原。
        border.MouseEnter += (_, _) =>
        {
            if (!isSelected())
                border.SetResourceReference(Border.BackgroundProperty, "HoverFillBrush");
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        };
        border.MouseLeave += (_, _) =>
        {
            PaintRow(border, isSelected());
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextDimBrush");
        };

        return border;
    }

    /// <summary>按「选没选中」给一行上底色。</summary>
    private static void PaintRow(Border row, bool selected)
    {
        if (selected)
            row.SetResourceReference(Border.BackgroundProperty, "AccentFillBrush");
        else
            row.Background = Brushes.Transparent;
    }

    /// <summary>某个键在两栏各自的索引表里查不出时,当作「没选中」。</summary>
    private static bool IsSelected(Dictionary<Border, int> index, SelectionModel selection, Border row) =>
        index.TryGetValue(row, out var i) && selection.Contains(i);

    // ---- 选中 ----

    private void SelectLocal(Border row)
    {
        Focus();
        Select(PaneSide.Local, row);
    }

    private void SelectRemote(Border row)
    {
        Focus();
        Select(PaneSide.Remote, row);
    }

    private void Select(PaneSide side, Border row)
    {
        _lastSide = side;
        var mods = Keyboard.Modifiers;
        var ctrl = (mods & ModifierKeys.Control) != 0;
        var shift = (mods & ModifierKeys.Shift) != 0;

        if (side == PaneSide.Local)
        {
            var index = _localIndex.TryGetValue(row, out var i) ? i : -1;
            _localSelection.Click(index, _localItems.Count, ctrl, shift);
        }
        else
        {
            var index = _remoteIndex.TryGetValue(row, out var i) ? i : -1;
            _remoteSelection.Click(index, _remoteItems.Count, ctrl, shift);
        }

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

    private void UpdateSelectionUi()
    {
        UploadButton.IsEnabled = !_localSelection.IsEmpty;
        DownloadButton.IsEnabled = !_remoteSelection.IsEmpty;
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
    }

    private void AddEmptyRow(string message)
    {
        var text = SelectableText.Plain(message, 11, "TextFaintBrush");
        text.Margin = new Thickness(3, 4, 0, 0);

        var border = new Border { Child = text };
        RemoteList.Children.Add(border);
    }

    /// <summary>本机那一栏的提示行。和 <see cref="AddEmptyRow"/> 分开,免得消息串到对面去。</summary>
    private void AddLocalNotice(string message)
    {
        var text = SelectableText.Plain(message, 11, "TextFaintBrush");
        text.Margin = new Thickness(3, 4, 0, 0);

        LocalList.Children.Add(new Border { Child = text });
    }

    private void SetStatus(string message) => StatusText.Text = message;

    /// <summary>
    /// 传输中报进度:把「第几条 / 共几条」一起带上。
    ///
    /// 【为什么要合进一句】状态栏只有一行。批量传的时候,
    /// 「正在上传 a.txt」和「3/12」是两个互相掐架的写法 ——
    /// 用户只能看到最后写的那个,于是永远不知道还剩几个。
    /// 单条任务不显示计数:那时候「(1/1)」是废话。
    /// </summary>
    private void ShowJobStatus(string message) =>
        SetStatus(_jobTotal > 1 ? $"{message}({_jobDone}/{_jobTotal})" : message);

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
