using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using TalosDesk.Controls;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>
/// 会话文件面板:传输这一篇 —— 上传/下载、递归目录、串行队列、键盘与剪贴板。
/// 对齐 WPF 壳 Views/SessionFilePane.xaml.cs 的同名区段。
/// </summary>
public sealed partial class SessionFilePane
{
    /// <summary>
    /// 一次传输任务。
    ///
    /// 【为什么排成队列而不是并发】同一台机器上开几条 SFTP 通道,除了互相抢带宽,
    /// 还会把面板的状态栏搞成「几个任务同时报进度」。队列让状态栏永远只有一句真话。
    /// </summary>
    private sealed record TransferJob(string Title, Func<CancellationToken, Task> Run);

    private readonly Queue<TransferJob> _jobs = new();
    private CancellationTokenSource? _jobCts;
    private bool _pumping;
    private int _jobTotal;
    private int _jobDone;

    // 面板自有的剪贴板:远端条目和本机路径各一份。
    // 不用系统剪贴板 —— 那是给用户互抄文本用的,面板要的是「知道来源哪一栏」。
    private bool _clipFromRemote;
    private RemoteDragPayload[] _clipRemote = Array.Empty<RemoteDragPayload>();
    private (string Path, string Name, bool IsDirectory)[] _clipLocal = Array.Empty<(string, string, bool)>();

    // ---- 队列 ----

    /// <summary>把一批本机路径排进上传队列。</summary>
    private void EnqueueUploads(IEnumerable<string> localPaths)
    {
        if (CurrentContext is null)
        {
            SetStatus(Loc.T("还没连上远端"));
            return;
        }

        var jobs = localPaths
            .Select(path => new TransferJob($"↑ {System.IO.Path.GetFileName(path)}",
                token => UploadLocalAsync(path, token)))
            .ToList();

        Enqueue(jobs);
    }

    private void EnqueueDownloads(IEnumerable<RemoteDragPayload> payloads)
    {
        if (CurrentContext is null)
        {
            SetStatus(Loc.T("还没连上远端"));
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
        UpdateSelectionUi();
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

                if (CurrentContext is not { } context || _lifetime is null)
                {
                    _jobs.Clear();
                    break;
                }

                var job = _jobs.Dequeue();
                SetStatus($"{job.Title}  ({++_jobDone}/{_jobTotal})");

                using var cts = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, context.Token);
                _jobCts = cts;
                UpdateSelectionUi();
                try
                {
                    await job.Run(cts.Token);
                }
                catch (OperationCanceledException)
                {
                    _jobs.Clear();
                    SetStatus(context.Token.IsCancellationRequested ? Loc.T("连接已断开,传输中止") : Loc.T("已取消传输"));
                    break;
                }
                catch (Exception ex)
                {
                    SetStatus(Loc.T($"{job.Title} 失败:{ex.Message}"));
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
            var summary = _status;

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

            UpdateSelectionUi();
        }
    }

    /// <summary>按 Esc:停掉这一批。正在传的那一条也会被掐断。</summary>
    private void CancelQueue()
    {
        if (_jobCts is null && _jobs.Count == 0)
            return;

        EndQueue();
    }

    /// <summary>无条件收掉队列(连断开/重连时用)。</summary>
    private void EndQueue()
    {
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

    private void OnPaneKeyDown(object? sender, KeyEventArgs e)
    {
        var ctrl = (e.KeyModifiers & KeyModifiers.Control) != 0;

        switch (e.Key)
        {
            case Key.F5:
                e.Handled = true;
                _ = RefreshBothAsync();
                break;

            case Key.F2:
                e.Handled = true;
                if (_lastSide != PaneSide.Remote)
                    SetStatus(Loc.T("改名只在远端那一栏"));
                else if (SingleRemote() is { } rename)
                    _ = RenameRemoteAsync(rename);
                else
                    SetStatus(Loc.T("先选中一个条目再改名"));
                break;

            case Key.Delete:
                e.Handled = true;
                if (_lastSide == PaneSide.Remote)
                    _ = DeleteSelectedRemoteAsync();
                else
                    SetStatus(Loc.T("面板只删远端;本机的文件请在资源管理器里删"));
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
                SetStatus(Loc.T("先选中要复制的条目"));
                return;
            }

            _clipFromRemote = true;
            _clipRemote = picks;
            _clipLocal = Array.Empty<(string, string, bool)>();
            SetStatus(Loc.T($"已复制 {picks.Length} 项"));
            return;
        }

        var paths = SelectedLocalPaths();
        if (paths.Length == 0)
        {
            SetStatus(Loc.T("先选中要复制的文件"));
            return;
        }

        _clipFromRemote = false;
        _clipLocal = paths
            .Select(p => (p, System.IO.Path.GetFileName(p), Directory.Exists(p)))
            .ToArray();
        _clipRemote = Array.Empty<RemoteDragPayload>();
        SetStatus(Loc.T($"已复制 {paths.Length} 项"));
    }

    /// <summary>把选中条目的远端路径抄进系统剪贴板(行内文字选不中,只能从这里取)。</summary>
    private void CopySelectedRemotePaths()
    {
        var paths = SelectedRemotePayloads();
        if (paths.Length == 0)
        {
            SetStatus(Loc.T("先选中要复制的条目"));
            return;
        }

        _ = CopyTextAsync(string.Join(Environment.NewLine, paths.Select(p => p.FullPath)));
    }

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
                SetStatus(Loc.T("剪贴板是空的"));
                return;
            }

            if (_lastSide == PaneSide.Remote)
            {
                SetStatus(Loc.T("同栏粘贴没有意义 —— 换到左边那一栏再粘"));
                return;
            }

            EnqueueDownloads(_clipRemote);
            return;
        }

        if (_clipLocal.Length == 0)
        {
            SetStatus(Loc.T("剪贴板是空的"));
            return;
        }

        if (_lastSide == PaneSide.Local)
        {
            SetStatus(Loc.T("同栏粘贴没有意义 —— 换到右边那一栏再粘"));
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
            SetStatus(Loc.T("还没连上远端"));
            return;
        }

        var picks = SelectedRemotePayloads();
        if (picks.Length == 0)
        {
            SetStatus(Loc.T("先选中要删的条目"));
            return;
        }

        var what = picks.Length == 1 ? Loc.T($"「{picks[0].Name}」") : Loc.T($"这 {picks.Length} 项");
        if (Owner is { } owner && !await ConfirmDialog.AskAsync(owner, Loc.T("删除"), Loc.T($"删除远端{what}?")))
            return;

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
            ? Loc.T($"已删除 {picks.Length} 项")
            : Loc.T($"删了 {picks.Length - failed} 项,{failed} 项失败(目录非空或有权限限制)"));

        await ReloadRemoteAsync();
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

        if (name.Contains('/') || name is "." or "..")
        {
            SetStatus(Loc.T("名字里不能带 /,也不能是 . 或 .."));
            return;
        }

        try
        {
            var target = RemoteJoin(ParentOf(entry.FullPath), name);
            await Task.Run(() => context.Client.Rename(entry.FullPath, target, context.Token), context.Token);
            if (!IsCurrent(context))
                return;
            SetStatus(Loc.T($"已重命名为 {name}"));
            await ReloadRemoteAsync(context);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"重命名失败:{ex.Message}"));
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
            SetStatus(Loc.T("还没连上远端"));
            return;
        }

        try
        {
            SafePath.RejectReparsePoint(localPath);
            if (Directory.Exists(localPath))
            {
                var name = System.IO.Path.GetFileName(localPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                await UploadDirectoryAsync(context, localPath, RemoteJoin(_remotePath, name), token);
            }
            else if (File.Exists(localPath))
            {
                var fileName = System.IO.Path.GetFileName(localPath);
                await UploadFileAsync(context, localPath, RemoteJoin(_remotePath, fileName), token);
            }
        }
        catch (Exception ex)
        {
            // 只有「连接没了」才拆面板;用户取消不该把好好的连接一起作废。
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"上传失败:{ex.Message}"));
        }
    }

    private async Task<bool> UploadDirectoryAsync(SftpClientContext context, string localDir, string remoteDir,
        CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        ShowJobStatus(Loc.T($"正在上传目录 {System.IO.Path.GetFileName(localDir)}…"));

        try
        {
            SafePath.EnsureLocalSourceDirectory(localDir);
            SafePath.ValidateRemotePath(remoteDir);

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
                SetStatus(Loc.T($"上传目录失败:{ex.Message}"));
            return false;
        }

        try
        {
            foreach (var dir in SafePath.EnumerateDirectories(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadDirectoryAsync(context, dir, RemoteJoin(remoteDir, System.IO.Path.GetFileName(dir)),
                        token))
                    return false;
            }

            foreach (var file in SafePath.EnumerateFiles(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadFileAsync(context, file, RemoteJoin(remoteDir, System.IO.Path.GetFileName(file)),
                        token))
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
                SetStatus(Loc.T($"递归上传失败:{ex.Message}"));
            return false;
        }
    }

    /// <summary>
    /// 报进度。进度回调是「锦上添花」,它出问题不能把传输本身带崩。
    ///
    /// 【★ 为什么这里要兜一层】
    /// 进度回调是在 <c>client.Upload/Download</c> 的后台线程里被调用的,
    /// 它一抛异常,整个传输就被当成「失败」——
    /// 用户看到的是「失败:某个跟传输毫无关系的异常」。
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
            var name = System.IO.Path.GetFileName(localPath);
            var size = new FileInfo(localPath).Length;
            ShowJobStatus(Loc.T($"正在上传 {name}…"));

            journal = TransferJournal.Start($"↑ {name}", Loc.T("上传"), size);

            await Task.Run(() => context.Client.Upload(localPath, remotePath,
                done => ReportProgress(journal, done, size), token, resume: true, overwrite: true,
                checkpointChanged: ticket => TransferJournal.BindTicket(journal, ticket.Id)), token);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                ShowJobStatus(Loc.T($"已上传 {name}"));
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
                SetStatus(Loc.T($"上传失败:{ex.Message}"));
            return false;
        }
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
            SetStatus(Loc.T("还没连上远端"));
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
                SetStatus(Loc.T($"下载失败:{ex.Message}"));
            return false;
        }
    }

    private async Task<bool> DownloadDirectoryAsync(SftpClientContext context, string remoteDir, string localDir,
        CancellationToken token)
    {
        if (!IsCurrent(context))
            return false;
        ShowJobStatus(Loc.T($"正在下载目录 {System.IO.Path.GetFileName(remoteDir)}…"));

        try
        {
            SafePath.EnsureLocalDirectoryTarget(localDir, _localPath);
            SafePath.ValidateRemotePath(remoteDir);
            var remoteInfo = await Task.Run(() => context.Client.LStat(remoteDir, token), token);
            if (remoteInfo is null || remoteInfo.IsSymbolicLink || !remoteInfo.IsDirectory)
                throw new IOException($"远端目录不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"建本机目录失败:{ex.Message}"));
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
                SetStatus(Loc.T($"读远端目录失败:{ex.Message}"));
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
                    SetStatus(Loc.T($"递归下载失败:{ex.Message}"));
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
        var name = System.IO.Path.GetFileName(localPath);
        ShowJobStatus(Loc.T($"正在下载 {name}…"));

        var journal = TransferJournal.Start($"↓ {remotePath}", Loc.T("下载"), size);

        try
        {
            await Task.Run(() => context.Client.Download(remotePath, localPath,
                done => ReportProgress(journal, done, size), token,
                resume: true, overwrite: true, localRoot: _localPath,
                checkpointChanged: ticket => TransferJournal.BindTicket(journal, ticket.Id)), token);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                ShowJobStatus(Loc.T($"已下载 {name}"));
            return true;
        }
        catch (Exception ex)
        {
            TransferJournal.Finish(journal, ok: false, ex.Message);
            if (ex is OperationCanceledException && context.Token.IsCancellationRequested)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"下载失败:{ex.Message}"));
            return false;
        }
    }

    // ---- 按钮入口 ----

    private void OnUpload()
    {
        if (CurrentContext is null)
        {
            SetStatus(Loc.T("还没连上远端"));
            return;
        }

        var paths = SelectedLocalPaths();
        if (paths.Length == 0)
        {
            SetStatus(Loc.T("先在左边选文件(Ctrl/Shift 可多选)"));
            return;
        }

        EnqueueUploads(paths);
    }

    private void OnDownload()
    {
        if (CurrentContext is null)
        {
            SetStatus(Loc.T("还没连上远端"));
            return;
        }

        var picks = SelectedRemotePayloads();
        if (picks.Length == 0)
        {
            SetStatus(Loc.T("先在右边选条目(Ctrl/Shift 可多选)"));
            return;
        }

        EnqueueDownloads(picks);
    }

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
}
