using System.Diagnostics;
using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using Path = Avalonia.Controls.Shapes.Path;

namespace TalosDesk.Views;

/// <summary>
/// SFTP 页面:两栏的列表这一篇 —— 列目录、翻目录、选中、行内右键、拖放、改名删目录。
/// </summary>
public sealed partial class SftpView
{
    // 选中模型:两栏各自一份「行清单 + 选中集合」。Ctrl 逐个加减,Shift 选一段,
    // 单击只留当前行 —— 上传/下载按钮和拖拽都作用于整个选区。
    private readonly List<(Border Row, string Path, bool IsDirectory)> _localItems = new();
    private readonly HashSet<Border> _localSelection = new();
    private int _localAnchor = -1;
    private readonly List<(Border Row, SftpEntry Entry)> _remoteItems = new();
    private readonly HashSet<Border> _remoteSelection = new();
    private int _remoteAnchor = -1;

    // 分块渲染:万文件目录一次性建几万颗视觉树会把界面冻住几秒。
    // 首块同步上屏,其余用 15ms 定时器续块 —— 两块之间调度队列是空的,
    // 消息泵(输入/UIA 都走泵)必然能插进来。
    // 世代号:切目录之后旧块不能再往新清单里追加行。
    private const int RowChunk = 200;
    private int _localGen;
    private int _remoteGen;

    // ---- 本机 ----

    private void LoadLocal()
    {
        _localPathBox.Text = _localPath;
        _localList.Children.Clear();
        _localItems.Clear();
        _localSelection.Clear();
        _localAnchor = -1;
        var gen = ++_localGen;

        DirectoryInfo info;
        try
        {
            info = new DirectoryInfo(_localPath);
            if (!info.Exists)
            {
                AddEmptyRow(_localList, Loc.T("这个目录已经不在了"));
                return;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException)
        {
            AddEmptyRow(_localList, Loc.T($"打不开: {ex.Message}"));
            return;
        }

        if (info.Parent is not null)
            _localList.Children.Add(BuildLocalRow("..", true, "", info.Parent.FullName));

        var specs = new List<(string Name, bool Dir, string Detail, string Path)>();
        try
        {
            foreach (var directory in info.GetDirectories().OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
                specs.Add((directory.Name, true, "", directory.FullName));

            foreach (var file in info.GetFiles().OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase))
                specs.Add((file.Name, false, HumanSize(file.Length), file.FullName));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AddEmptyRow(_localList, Loc.T($"读不下去: {ex.Message}"));
        }

        AddLocalChunk(specs, 0, gen, Stopwatch.StartNew());
    }

    private void AddLocalChunk(List<(string Name, bool Dir, string Detail, string Path)> specs, int start, int gen,
        Stopwatch sw)
    {
        if (gen != _localGen)
            return;

        var end = Math.Min(start + RowChunk, specs.Count);
        for (var i = start; i < end; i++)
        {
            var spec = specs[i];
            var row = BuildLocalRow(spec.Name, spec.Dir, spec.Detail, spec.Path);
            _localList.Children.Add(row);
            _localItems.Add((row, spec.Path, spec.Dir));
        }

        if (end < specs.Count)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                AddLocalChunk(specs, end, gen, sw);
            };
            timer.Start();
            return;
        }

        if (specs.Count > RowChunk)
            AppLog.Write($"SFTP 本机列表 {specs.Count} 行分块渲染完成 {sw.ElapsedMilliseconds}ms");
    }

    private Border BuildLocalRow(string name, bool isDirectory, string detail, string fullPath)
    {
        var up = name == "..";
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, up);

        WireRow(row,
            onClick: mods => SelectLocal(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                    NavigateLocal(fullPath);
            },
            dragFactory: up
                ? null
                : async () =>
                {
                    // 拖的是选中行之一就把整个选区带走;否则只带这一行。
                    // 目录也能拖 —— 对面接收时走递归上传。
                    var paths = _localSelection.Contains(row) && _localSelection.Count > 1
                        ? _localItems.Where(t => _localSelection.Contains(t.Row)).Select(t => t.Path).ToArray()
                        : new[] { fullPath };
                    return (DataTransfer?)await RemoteDrag.PackLocalAsync(paths, TopLevel.GetTopLevel(this)?.StorageProvider);
                });

        // ".." 是导航项,不是文件,没有可重命名的东西。
        if (!up)
            AttachRowMenu(row, () => new (string Text, Action? Action, bool Enabled)[]
            {
                (Loc.T("复制路径"), () => CopyPathToClipboard(fullPath), true),
                (Loc.T("重命名"), () => _ = RenameLocalAsync(fullPath, isDirectory), true),
            });

        return row;
    }

    /// <summary>
    /// 给一行装上「单击选中 / 双击打开 / 按住拖走」。
    ///
    /// 【拖拽的启动条件】按下后移动超过最小拖动距离才起拖,
    /// 否则双击时手抖一下就变成拖拽,双击打开目录就废了。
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

            // 按下就抓住指针:不抓的话鼠标一移出这一行,Move 事件就送不到这里,拖拽根本起不来。
            if (dragFactory is not null && e.ClickCount == 1)
                e.Pointer.Capture(row);
        };
        row.AddHandler(InputElement.PointerPressedEvent, onDown, RoutingStrategies.Tunnel, handledEventsToo: true);

        EventHandler<PointerReleasedEventArgs> onUp = (_, e) =>
        {
            // 没起成拖的,这里把捕获松开;起成拖的已经自己放掉了。
            if (!dragging && ReferenceEquals(e.Pointer.Captured, row))
                e.Pointer.Capture(null);
            press = null;
        };
        row.AddHandler(InputElement.PointerReleasedEvent, onUp, RoutingStrategies.Tunnel, handledEventsToo: true);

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
        row.AddHandler(InputElement.PointerMovedEvent, onMove, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    /// <summary>右键菜单挂在行上:菜单项每次现算,点完即弃。</summary>
    private void AttachRowMenu(Border row, Func<(string Text, Action? Action, bool Enabled)[]> entries)
    {
        EventHandler<PointerPressedEventArgs> onRight = (_, e) =>
        {
            if (!e.GetCurrentPoint(row).Properties.IsRightButtonPressed)
                return;

            PopupMenu.Show(_popupHost, row, entries());
            e.Handled = true;
        };
        row.AddHandler(InputElement.PointerPressedEvent, onRight, RoutingStrategies.Tunnel, handledEventsToo: true);
    }

    private void SelectLocal(Border row, KeyModifiers mods)
    {
        var index = _localItems.FindIndex(t => ReferenceEquals(t.Row, row));
        ApplyClick(_localItems.Select(t => t.Row).ToList(), _localSelection, ref _localAnchor, index, mods);
        PaintSelection(_localItems.Select(t => t.Row), _localSelection);
    }

    private void SelectRemote(Border row, KeyModifiers mods)
    {
        var index = _remoteItems.FindIndex(t => ReferenceEquals(t.Row, row));
        ApplyClick(_remoteItems.Select(t => t.Row).ToList(), _remoteSelection, ref _remoteAnchor, index, mods);
        PaintSelection(_remoteItems.Select(t => t.Row), _remoteSelection);
        UpdateButtons();
    }

    /// <summary>
    /// 通用的单击选中逻辑:Ctrl 加减、Shift 从锚点选一段、裸击只留当前行。
    /// index 为 -1 表示点的是「..」这类导航行 —— 清空选区。
    /// </summary>
    private static void ApplyClick(IReadOnlyList<Border> rows, HashSet<Border> selection, ref int anchor, int index,
        KeyModifiers mods)
    {
        if (index < 0)
        {
            selection.Clear();
            anchor = -1;
            return;
        }

        if ((mods & KeyModifiers.Shift) != 0 && anchor >= 0)
        {
            selection.Clear();
            var (lo, hi) = anchor <= index ? (anchor, index) : (index, anchor);
            for (var i = lo; i <= hi; i++)
                selection.Add(rows[i]);
        }
        else if ((mods & KeyModifiers.Control) != 0)
        {
            if (!selection.Remove(rows[index]))
                selection.Add(rows[index]);
            anchor = index;
        }
        else
        {
            selection.Clear();
            selection.Add(rows[index]);
            anchor = index;
        }
    }

    private static void PaintSelection(IEnumerable<Border> rows, HashSet<Border> selection)
    {
        var accent = ThemeLookup.Brush("AccentFillBrush");
        foreach (var row in rows)
            row.Background = selection.Contains(row) ? accent : Brushes.Transparent;
    }

    private void NavigateLocal(string path)
    {
        _localPath = path;
        LoadLocal();
    }

    private void OnLocalUp()
    {
        if (Directory.GetParent(_localPath) is { } parent)
            NavigateLocal(parent.FullName);
    }

    private void OnLocalPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter)
            return;

        var typed = (_localPathBox.Text ?? "").Trim();
        if (Directory.Exists(typed))
            NavigateLocal(typed);
        else
            SetStatus(Loc.T($"本机没有这个目录: {typed}"));

        e.Handled = true;
    }

    private async Task OnNewLocalFolder()
    {
        if (Owner is not { } owner)
            return;

        var name = await PromptDialog.AskAsync(owner, Loc.T("新建文件夹"), Loc.T($"在 {_localPath} 下新建文件夹:"), "", Loc.T("创建"));
        if (name is null)
            return;

        try
        {
            SafePath.ValidateEntryName(name);
            var target = SafePath.CombineLocal(_localPath, name);
            SafePath.EnsureLocalDirectoryTarget(target, _localPath);
            LoadLocal();
            SetStatus(Loc.T($"已创建 {target}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(Loc.T($"新建文件夹失败: {ex.Message}"));
        }
    }

    private async Task RenameLocalAsync(string fullPath, bool isDirectory)
    {
        if (Owner is not { } owner)
            return;

        var current = System.IO.Path.GetFileName(fullPath);
        var name = await PromptDialog.AskAsync(owner, Loc.T("重命名"), Loc.T($"重命名「{current}」为:"), current, Loc.T("重命名"));
        if (name is null || name == current)
            return;

        try
        {
            SafePath.ValidateEntryName(name);
            SafePath.RejectReparsePoint(fullPath);
            var directory = System.IO.Path.GetDirectoryName(fullPath)!;
            var target = SafePath.CombineLocal(directory, name);
            SafePath.RejectReparsePoint(target);
            if (isDirectory)
                Directory.Move(fullPath, target);
            else
                File.Move(fullPath, target);

            LoadLocal();
            SetStatus(Loc.T($"已重命名为 {name}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            SetStatus(Loc.T($"重命名失败: {ex.Message}"));
        }
    }

    // ---- 远端 ----

    private async Task ReloadRemoteAsync(SftpClientContext? requested = null)
    {
        var context = requested ?? CurrentContext;
        if (context is null || !IsCurrent(context))
            return;

        var path = _remotePath;
        SetRemotePathText(path);
        _remoteList.Children.Clear();
        _remoteItems.Clear();
        _remoteSelection.Clear();
        _remoteAnchor = -1;
        UpdateButtons();
        var gen = ++_remoteGen;

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(path, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (!IsCurrent(context) || gen != _remoteGen)
                return;

            if (ex is OperationCanceledException)
            {
                DisconnectIfCurrent(context);
                SetStatus(Loc.T("已取消,当前连接已作废"));
                return;
            }

            AddEmptyRow(_remoteList, Loc.T($"列目录失败: {ex.Message}"));
            SetStatus(Loc.T($"列目录失败: {ex.Message}"));
            return;
        }

        if (!IsCurrent(context) || gen != _remoteGen)
            return;

        if (path != "/")
            _remoteList.Children.Add(BuildRemoteRow("..", true, "", RemoteParent(path), isParent: true));

        AddRemoteChunk(entries, 0, gen, Stopwatch.StartNew());
        SetStatus(Loc.T($"{path} · {entries.Count} 项"));
    }

    private void AddRemoteChunk(IReadOnlyList<SftpEntry> entries, int start, int gen, Stopwatch sw)
    {
        if (gen != _remoteGen)
            return;

        var end = Math.Min(start + RowChunk, entries.Count);
        for (var i = start; i < end; i++)
        {
            var entry = entries[i];
            var row = BuildRemoteRow(entry.Name, entry.IsDirectory, entry.SizeText, entry.FullPath, entry);
            _remoteList.Children.Add(row);
            _remoteItems.Add((row, entry));
        }

        if (end < entries.Count)
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(15) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                AddRemoteChunk(entries, end, gen, sw);
            };
            timer.Start();
            return;
        }

        if (entries.Count > RowChunk)
            AppLog.Write($"SFTP 远端列表 {entries.Count} 行分块渲染完成 {sw.ElapsedMilliseconds}ms");
    }

    private Border BuildRemoteRow(string name, bool isDirectory, string detail, string fullPath,
        SftpEntry? entry = null, bool isParent = false)
    {
        var row = BuildRow(isDirectory ? "IconFolder" : "IconFile", name, detail, isParent);

        WireRow(row,
            onClick: mods => SelectRemote(row, mods),
            onDoubleClick: () =>
            {
                if (isDirectory)
                    _ = NavigateRemoteAsync(fullPath);
                else if (entry is not null)
                    _ = DownloadEntryAsync(entry);
            },
            dragFactory: entry is null
                ? null
                : () =>
                {
                    // 远端条目 → 拖到本机那一栏 = 下载。选中行之一被拖时整个选区一起走。
                    var payloads = _remoteSelection.Contains(row) && _remoteSelection.Count > 1
                        ? _remoteItems
                            .Where(t => _remoteSelection.Contains(t.Row))
                            .Select(t => new RemoteDragPayload(t.Entry.FullPath, t.Entry.Name, t.Entry.IsDirectory,
                                t.Entry.Size))
                            .ToArray()
                        : new[]
                        {
                            new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size),
                        };

                    return Task.FromResult<DataTransfer?>(RemoteDrag.PackRemote(payloads));
                });

        if (entry is not null && CurrentContext is not null)
        {
            AttachRowMenu(row, () =>
            {
                var menu = new List<(string Text, Action? Action, bool Enabled)>
                {
                    (Loc.T("复制路径"), () => CopyPathToClipboard(entry.FullPath), true),
                    (Loc.T("重命名"), () => _ = RenameRemoteAsync(entry), true),
                };
                // 符号链接与目录不提供文本编辑:前者不跟随,后者不是文本。
                // 文本与权限操作统一由远端工具栏按钮提供。
                // 建在当前目录里,不是建在选中项里面 —— 选中的是文件时后者根本说不通。
                menu.Add((Loc.T("在此新建目录"), () => _ = NewRemoteFolderAsync(), true));
                menu.Add((Loc.T("下载到本机"),
                    () => _ = DownloadRemoteAsync(new RemoteDragPayload(entry.FullPath, entry.Name,
                        entry.IsDirectory, entry.Size)), true));
                menu.Add((Loc.T("删除"), () => _ = DeleteEntryAsync(entry), true));
                return menu.ToArray();
            });
        }

        return row;
    }

    private async Task NavigateRemoteAsync(string path)
    {
        _remotePath = path;
        await ReloadRemoteAsync();
    }

    private void OnRemoteUp()
    {
        if (CurrentContext is null)
            return;
        _ = NavigateRemoteAsync(RemoteParent(_remotePath));
    }

    private async Task NewRemoteFolderAsync()
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus(Loc.T("先连一台主机"));
            return;
        }

        if (Owner is not { } owner)
            return;

        var name = await PromptDialog.AskAsync(owner, Loc.T("新建目录"), Loc.T($"在 {_remotePath} 下新建目录:"), "", Loc.T("创建"));
        if (name is null)
            return;

        string target;
        try
        {
            target = RemoteJoin(_remotePath, name);
        }
        catch (ArgumentException ex)
        {
            SetStatus(Loc.T($"目录名不合法: {ex.Message}"));
            return;
        }

        try
        {
            // SFTP 是一次往返一条请求的同步 API,别在 UI 线程上调,网络一慢窗口就白。
            await Task.Run(() => context.Client.CreateDirectory(target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已创建目录 {target}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"新建目录失败: {ex.Message}"));
        }
    }

    private async Task RenameRemoteAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        if (Owner is not { } owner)
            return;

        var name = await PromptDialog.AskAsync(owner, Loc.T("重命名"), Loc.T($"重命名「{entry.Name}」为:"), entry.Name, Loc.T("重命名"));
        if (name is null || name == entry.Name)
            return;

        string target;
        try
        {
            target = RemoteJoin(RemoteParent(entry.FullPath), name);
        }
        catch (ArgumentException ex)
        {
            SetStatus(Loc.T($"名称不合法: {ex.Message}"));
            return;
        }

        try
        {
            await Task.Run(() => context.Client.Rename(entry.FullPath, target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已重命名为 {target}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"重命名失败: {ex.Message}"));
        }
    }

    private async Task ChangePermissionsAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null || Owner is not { } owner)
            return;

        var initial = entry.ModeText.Length > 0 ? entry.ModeText : "0644";
        var input = await PromptDialog.AskAsync(owner, Loc.T("修改权限"),
            Loc.T($"修改「{entry.Name}」的权限(八进制):"), initial, Loc.T("修改"));
        if (input is null)
            return;
        if (!SftpMode.TryParse(input, out var mode))
        {
            SetStatus(Loc.T("权限只能是 0000-7777 的八进制数"));
            return;
        }

        try
        {
            await Task.Run(() => context.Client.SetPermissions(entry.FullPath, mode, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已修改权限 {entry.Name}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"修改权限失败: {ex.Message}"));
        }
    }

    private async Task EditRemoteTextAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null || Owner is not { } owner)
            return;

        var previousStatus = _status;
        SftpTextContent content;
        try
        {
            SetStatus(Loc.T($"正在读取 {entry.Name}…"));
            content = await Task.Run(() => context.Client.ReadText(entry.FullPath, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"读取失败: {ex.Message}"));
            return;
        }

        if (!IsCurrent(context))
            return;

        SetStatus(previousStatus);
        // 截断的文件只剩前半段,写回去会把后半段抹掉 —— 只给看,不给改。
        var edited = await MultilineEditorDialog.EditAsync(owner, entry.Name, content.Text,
            content.Truncated, content.Truncated ? Loc.T("文件超过 64 KiB,只能查看,不能编辑") : "");
        if (!IsCurrent(context) || edited is null || edited == content.Text)
            return;

        try
        {
            SetStatus(Loc.T($"正在保存 {entry.Name}…"));
            await Task.Run(() => context.Client.WriteText(entry.FullPath, edited, content, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已保存 {entry.Name}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"保存失败: {ex.Message}"));
        }
    }

    private async Task DeleteEntryAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        // 远端没有回收站,删掉就是删掉 —— 先问一句。
        if (Owner is { } owner
            && !await ConfirmDialog.AskAsync(owner, Loc.T("删除"), Loc.T($"删除「{entry.Name}」?")))
            return;

        try
        {
            await Task.Run(() =>
            {
                if (entry.IsDirectory)
                    context.Client.DeleteDirectory(entry.FullPath, context.Token);
                else
                    context.Client.DeleteFile(entry.FullPath, context.Token);
            }, context.Token);

            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已删除 {entry.Name}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"删除失败: {ex.Message}"));
        }
    }

    private void RenderRemotePlaceholder(string message)
    {
        _remoteItems.Clear();
        _remoteSelection.Clear();
        _remoteAnchor = -1;
        _remoteGen++;
        UpdateButtons();
        _remoteList.Children.Clear();
        AddEmptyRow(_remoteList, message);
    }

    // ---- 拖放落点 ----

    /// <summary>远端那一栏接收本机文件 → 上传。</summary>
    private async void OnRemoteDrop(object? sender, DragEventArgs e)
    {
        if (!RemoteDrag.HasLocalFiles(e.DataTransfer))
            return;

        var paths = RemoteDrag.LocalFilesOf(e.DataTransfer);
        if (paths.Length == 0)
            return;

        e.Handled = true;

        foreach (var path in paths)
            await UploadLocalAsync(path);
    }

    /// <summary>本机那一栏接收远端条目 → 下载。</summary>
    private async void OnLocalDrop(object? sender, DragEventArgs e)
    {
        var payloads = RemoteDrag.EntriesOf(e.DataTransfer);
        if (payloads.Length == 0)
            return;

        e.Handled = true;

        foreach (var pick in payloads)
            await DownloadRemoteAsync(pick);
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

    // ---- 行与小件 ----

    private Border BuildRow(string iconKey, string name, string detail, bool dim)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));

        var icon = Icon(iconKey, 14, dim ? "TextFaintBrush" : "TextDimBrush");
        icon.Margin = new Thickness(0, 0, 9, 0);
        grid.Children.Add(icon);

        var label = new TextBlock
        {
            Text = name,
            FontSize = 11,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = ThemeLookup.Brush(dim ? "TextDimBrush" : "TextBrush"),
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        var tail = new TextBlock
        {
            Text = detail,
            FontSize = 10.5,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(10, 0, 0, 0),
            Foreground = ThemeLookup.Brush("TextFaintBrush"),
        };
        Grid.SetColumn(tail, 2);
        grid.Children.Add(tail);

        var row = new Border
        {
            Padding = new Thickness(12, 6, 12, 6),
            Margin = new Thickness(6, 0, 6, 1),
            CornerRadius = new CornerRadius(0),
            Background = Brushes.Transparent,
            Child = grid,
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        var hover = ThemeLookup.Brush("HoverFillBrush");
        row.PointerEntered += (_, _) =>
        {
            if (!_localSelection.Contains(row) && !_remoteSelection.Contains(row))
                row.Background = hover;
        };
        row.PointerExited += (_, _) =>
        {
            if (!_localSelection.Contains(row) && !_remoteSelection.Contains(row))
                row.Background = Brushes.Transparent;
        };
        return row;
    }

    private static void AddEmptyRow(Panel host, string message)
    {
        var text = ViewText.Plain(message, 11.5, "TextFaintBrush");
        text.Margin = new Thickness(14, 10, 14, 10);
        host.Children.Add(text);
    }

    private void CopyPathToClipboard(string text) => _ = CopyTextAsync(text);

    private async Task CopyTextAsync(string text)
    {
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is null)
                return;
            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Write($"复制路径失败: {ex.Message}");
        }
    }
}
