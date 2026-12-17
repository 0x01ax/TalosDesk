using System.IO;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using TalosDesk.Ssh;
using TalosDesk.Theming;

namespace TalosDesk.Views;

/// <summary>
/// SFTP 页面:传输这一篇 —— 上传/下载、递归目录、断点续传、传输记录。
/// 对齐 WPF 壳 Views/SftpView.xaml.cs 的同名区段。
/// </summary>
public sealed partial class SftpView
{
    /// <summary>
    /// 传输记录里的一条。
    ///
    /// 【为什么状态放在模型里,而不是直接写在控件上】
    /// 换主题会把整个界面重建一遍,记录不能跟着失忆。
    /// 模型留着,行照着模型重画;正在传的那一条,进度回调改的也是模型。
    /// </summary>
    private sealed class TransferItem
    {
        public TransferItem(string title, Action? retry)
        {
            Title = title;
            Retry = retry;
        }

        public string Title { get; }
        public Action? Retry { get; }
        public string StateText { get; set; } = Loc.T("进行中");
        public bool Ok { get; set; } = true;
        public bool Finished { get; set; }

        // 当前挂在界面上的那一行(重建后换新)。
        public TextBox? State { get; set; }
        public Button? RetryButton { get; set; }
    }

    private readonly List<TransferItem> _transfers = new();

    // ---- 传输记录 ----

    private void RenderTransfers()
    {
        _transferList.Children.Clear();
        foreach (var item in _transfers)
            _transferList.Children.Add(BuildTransferRow(item));
    }

    private Border BuildTransferRow(TransferItem item)
    {
        var name = ViewText.Plain(item.Title, 11.5, wrap: false);
        name.VerticalAlignment = VerticalAlignment.Center;

        var state = ViewText.Plain(item.StateText, 11, wrap: false);
        state.HorizontalAlignment = HorizontalAlignment.Right;
        state.VerticalAlignment = VerticalAlignment.Center;
        state.Margin = new Thickness(12, 0, 0, 0);
        state.Foreground = ThemeLookup.Brush(item.Finished ? (item.Ok ? "OkBrush" : "DangerBrush") : "TextFaintBrush");

        var retry = new Button
        {
            Classes = { "outline" },
            Content = Loc.T("续传"),
            FontSize = 11,
            Foreground = ThemeLookup.Brush("TextDimBrush"),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsVisible = item.Finished && !item.Ok && item.Retry is not null,
        };
        retry.Click += (_, _) =>
        {
            item.StateText = Loc.T("进行中");
            item.Finished = false;
            item.Ok = true;
            ApplyTransferState(item);
            item.Retry?.Invoke();
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        grid.Children.Add(name);
        Grid.SetColumn(state, 1);
        grid.Children.Add(state);
        Grid.SetColumn(retry, 2);
        grid.Children.Add(retry);

        var row = new Border
        {
            Padding = new Thickness(0, 4, 0, 4),
            Child = grid,
        };

        item.State = state;
        item.RetryButton = retry;
        return row;
    }

    private static void ApplyTransferState(TransferItem item)
    {
        if (item.State is { } state)
        {
            state.Text = item.StateText;
            state.Foreground = ThemeLookup.Brush(
                item.Finished ? (item.Ok ? "OkBrush" : "DangerBrush") : "TextFaintBrush");
        }

        // 失败才露出续传按钮;成功或没给重试入口的行保持干净。
        if (item.RetryButton is { } retry)
            retry.IsVisible = item.Finished && !item.Ok && item.Retry is not null;
    }

    private TransferItem AddTransfer(string title, Action? retry)
    {
        var item = new TransferItem(title, retry);
        _transfers.Add(item);
        _transferList.Children.Add(BuildTransferRow(item));
        return item;
    }

    private void Report(TransferItem item, long done, long total)
    {
        var text = total > 0
            ? $"{done * 100 / total}%  {HumanSize(done)} / {HumanSize(total)}"
            : HumanSize(done);

        RunUi(() =>
        {
            item.StateText = text;
            ApplyTransferState(item);
        });
    }

    private void FinishTransfer(TransferItem item, string text, bool ok)
    {
        RunUi(() =>
        {
            item.StateText = text;
            item.Finished = true;
            item.Ok = ok;
            ApplyTransferState(item);
        });
    }

    private void OnClearTransfers()
    {
        // 只清已经结束的,正在跑的留着。
        _transfers.RemoveAll(t => t.Finished);
        RenderTransfers();
    }

    /// <summary>进度回调来自后台线程;要改界面就回 UI 线程去改。</summary>
    private void RunUi(Action action)
    {
        if (_disposed)
            return;

        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed)
                    action();
            });
    }

    // ---- 入口:按钮 ----

    private async void OnUpload()
    {
        if (CurrentContext is null)
        {
            SetStatus(Loc.T("先连一台主机"));
            return;
        }

        var picks = _localItems.Where(t => _localSelection.Contains(t.Row)).ToList();
        if (picks.Count == 0)
        {
            SetStatus(Loc.T("先在左边选文件或目录(Ctrl/Shift 可多选)"));
            return;
        }

        foreach (var pick in picks)
            await UploadLocalAsync(pick.Path);
    }

    private async void OnDownload()
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus(Loc.T("先连一台主机"));
            return;
        }

        var picks = _remoteItems.Where(t => _remoteSelection.Contains(t.Row)).Select(t => t.Entry).ToList();
        if (picks.Count == 0)
        {
            SetStatus(Loc.T("先在右边选文件或目录(Ctrl/Shift 可多选)"));
            return;
        }

        foreach (var entry in picks)
        {
            if (!IsCurrent(context))
                return;
            var payload = new RemoteDragPayload(entry.FullPath, entry.Name, entry.IsDirectory, entry.Size);
            if (!await DownloadRemoteAsync(payload))
                return;
        }
    }

    /// <summary>双击远端文件 = 拉到本机当前目录。</summary>
    private async Task DownloadEntryAsync(SftpEntry entry)
    {
        var context = CurrentContext;
        if (context is null)
            return;

        try
        {
            var target = SafePath.CombineLocal(_localPath, entry.Name);
            if (await DownloadFileAsync(context, entry.FullPath, target, entry.Size) && IsCurrent(context))
                LoadLocal();
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"下载失败:{ex.Message}"));
        }
    }

    // ---- 上传 ----

    /// <summary>把本机的一个文件(或整棵目录树)传到当前远端目录。</summary>
    private async Task UploadLocalAsync(string localPath)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus(Loc.T("先连一台主机"));
            return;
        }

        bool uploaded;
        try
        {
            SafePath.RejectReparsePoint(localPath);
            if (Directory.Exists(localPath))
            {
                var name = System.IO.Path.GetFileName(localPath.TrimEnd(System.IO.Path.DirectorySeparatorChar));
                uploaded = await UploadDirectoryAsync(context, localPath, RemoteJoin(_remotePath, name));
            }
            else if (File.Exists(localPath))
            {
                var fileName = System.IO.Path.GetFileName(localPath);
                uploaded = await UploadFileAsync(context, localPath, RemoteJoin(_remotePath, fileName));
            }
            else
            {
                return;
            }
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"上传失败:{ex.Message}"));
            return;
        }

        if (uploaded && IsCurrent(context))
            await ReloadRemoteAsync(context);
    }

    private async Task<bool> UploadDirectoryAsync(SftpClientContext context, string localDir, string remoteDir)
    {
        if (!IsCurrent(context))
            return false;
        SetStatus(Loc.T($"正在上传目录 {System.IO.Path.GetFileName(localDir)}…"));

        try
        {
            SafePath.EnsureLocalSourceDirectory(localDir);
            SafePath.ValidateRemotePath(remoteDir);

            var existing = await Task.Run(() => context.Client.LStat(remoteDir, context.Token), context.Token);
            if (existing is null)
                await Task.Run(() => context.Client.CreateDirectory(remoteDir, context.Token), context.Token);
            else if (existing.IsSymbolicLink || !existing.IsDirectory)
                throw new IOException($"远端目录目标不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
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
                    !await UploadDirectoryAsync(context, dir, RemoteJoin(remoteDir, System.IO.Path.GetFileName(dir))))
                    return false;
            }
            foreach (var file in SafePath.EnumerateFiles(localDir))
            {
                if (!IsCurrent(context) ||
                    !await UploadFileAsync(context, file, RemoteJoin(remoteDir, System.IO.Path.GetFileName(file))))
                    return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            else
                AppLog.Write($"递归上传失败: {localDir} {ex.Message}");
            if (IsCurrent(context))
                SetStatus(Loc.T($"递归上传失败:{ex.Message}"));
            return false;
        }
    }

    private async Task<bool> UploadFileAsync(SftpClientContext context, string localPath, string remotePath)
    {
        if (!IsCurrent(context))
            return false;
        try
        {
            SafePath.EnsureLocalSourceFile(localPath);
            var size = new FileInfo(localPath).Length;
            return await RunTransferAsync(context, upload: true, localPath, remotePath, size, resume: false);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"上传失败:{ex.Message}"));
            return false;
        }
    }

    // ---- 下载 ----

    /// <summary>把拖过来的远端条目(文件或目录树)拉到本机当前目录。</summary>
    private async Task<bool> DownloadRemoteAsync(RemoteDragPayload payload)
    {
        var context = CurrentContext;
        if (context is null)
        {
            SetStatus(Loc.T("先连一台主机"));
            return false;
        }

        try
        {
            var target = SafePath.CombineLocal(_localPath, payload.Name);
            var downloaded = payload.IsDirectory
                ? await DownloadDirectoryAsync(context, payload.FullPath, target)
                : await DownloadFileAsync(context, payload.FullPath, target, payload.Size);
            if (downloaded && IsCurrent(context))
                LoadLocal();
            return downloaded;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"下载失败:{ex.Message}"));
            return false;
        }
    }

    private async Task<bool> DownloadDirectoryAsync(SftpClientContext context, string remoteDir, string localDir)
    {
        if (!IsCurrent(context))
            return false;
        SetStatus(Loc.T($"正在下载目录 {System.IO.Path.GetFileName(remoteDir)}…"));

        try
        {
            SafePath.EnsureLocalDirectoryTarget(localDir, _localPath);
            SafePath.ValidateRemotePath(remoteDir);
            var remoteInfo = await Task.Run(() => context.Client.LStat(remoteDir, context.Token), context.Token);
            if (remoteInfo is null || remoteInfo.IsSymbolicLink || !remoteInfo.IsDirectory)
                throw new IOException($"远端目录不安全: {remoteDir}");
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(Loc.T($"建本机目录失败:{ex.Message}"));
            return false;
        }

        IReadOnlyList<SftpEntry> entries;
        try
        {
            entries = await Task.Run(() => context.Client.ListDirectory(remoteDir, context.Token), context.Token);
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException)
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
                var info = await Task.Run(() => context.Client.LStat(entry.FullPath, context.Token), context.Token)
                    ?? throw new IOException($"远端条目不存在: {entry.FullPath}");
                if (info.IsSymbolicLink)
                    throw new IOException($"拒绝下载远端符号链接: {entry.FullPath}");
                var local = SafePath.CombineLocal(localDir, entry.Name);
                if (info.IsDirectory)
                {
                    if (!await DownloadDirectoryAsync(context, entry.FullPath, local))
                        return false;
                }
                else if (!await DownloadFileAsync(context, entry.FullPath, local, info.Size))
                {
                    return false;
                }
            }
            catch (Exception ex)
            {
                if (ex is OperationCanceledException)
                    DisconnectIfCurrent(context);
                if (IsCurrent(context))
                    SetStatus(Loc.T($"递归下载失败:{ex.Message}"));
                return false;
            }
        }
        return true;
    }

    private async Task<bool> DownloadFileAsync(SftpClientContext context, string remotePath, string localPath, long size)
        => await RunTransferAsync(context, upload: false, localPath, remotePath, size, resume: false);

    // ---- 一次传输的统一入口 ----

    /// <summary>
    /// 一次传输的统一入口:上传/下载、首传/续传都走这里。
    /// 失败时传输行上会亮出「续传」按钮 —— 点它就从断点接着来,
    /// 而不是把已经传了一半的文件截掉重传。
    /// </summary>
    private async Task<bool> RunTransferAsync(SftpClientContext context, bool upload, string localPath,
        string remotePath, long size, bool resume)
    {
        if (!IsCurrent(context))
            return false;

        var name = System.IO.Path.GetFileName(upload ? localPath : remotePath);
        var title = upload ? $"↑ {name}  →  {remotePath}" : $"↓ {remotePath}  →  {localPath}";
        var view = AddTransfer(title, () =>
        {
            if (!IsCurrent(context))
            {
                SetStatus(Loc.T("连接已变化,请重新选择文件后续传"));
                return;
            }
            _ = RunTransferAsync(context, upload, localPath, remotePath, size, resume: true);
        });
        SetStatus(upload
            ? (resume ? Loc.T($"正在上传(续传) {name}") : Loc.T($"正在上传 {name}"))
            : (resume ? Loc.T($"正在下载(续传) {name}") : Loc.T($"正在下载 {name}")));

        // 全局流水也记一笔;方向保留内部中文值,显示侧再翻。
        var journal = TransferJournal.Start(title, upload ? "上传" : "下载", size);

        try
        {
            await Task.Run(() =>
            {
                void Progress(long done)
                {
                    Report(view, done, size);
                    ReportJournalProgress(journal, done, size);
                }

                void Checkpoint(TransferTicket ticket) => TransferJournal.BindTicket(journal, ticket.Id);

                if (upload)
                    context.Client.Upload(localPath, remotePath, Progress, context.Token,
                        resume, overwrite: true, checkpointChanged: Checkpoint);
                else
                    context.Client.Download(remotePath, localPath, Progress, context.Token,
                        resume, overwrite: true, localRoot: _localPath, checkpointChanged: Checkpoint);
            }, context.Token);

            FinishTransfer(view, Loc.T("完成"), ok: true);
            TransferJournal.Finish(journal, ok: true);
            if (IsCurrent(context))
                SetStatus(upload ? Loc.T($"已上传 {name}") : Loc.T($"已下载 {name}"));
            return true;
        }
        catch (Exception ex)
        {
            FinishTransfer(view, ex is OperationCanceledException ? Loc.T("已取消") : Loc.T($"失败: {ex.Message}"), ok: false);
            TransferJournal.Finish(journal, ok: false, ex.Message);
            if (ex is OperationCanceledException)
                DisconnectIfCurrent(context);
            if (IsCurrent(context))
                SetStatus(upload ? Loc.T($"上传失败:{ex.Message}") : Loc.T($"下载失败:{ex.Message}"));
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
    /// 所以这里吞掉异常,只记日志。
    /// </summary>
    private static void ReportJournalProgress(TransferRecord journal, long done, long total)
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
}
