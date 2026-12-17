using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;

namespace TalosDesk.Remote;

/// <summary>
/// 本机剪贴板与远端图形会话之间的桥:文本双向,文件清单也双向。
///
/// 【为什么是轮询】Avalonia 没有「剪贴板变了」这个事件,也没有 Win32 的
/// <c>AddClipboardFormatListener</c> 可挂。一个会话挂一个监听本来也太吵
/// (切标签时谁的变更算数说不清),所以整个应用一个桥、定时空转轮询:
/// 内容没变就什么都不做,变了才报给当前标签上的会话。
/// 比事件模型多花的那点开销是每次 tick 读一次剪贴板,和读一次系统状态同级。
///
/// 回环必须挡 —— 从远端取回的内容(文本或落到临时目录的文件列表)写进本机剪贴板,
/// 这一写必然又让下一轮轮询看见,再报回远端就成了两边互相报不停。
/// 这里靠「这就是我刚刚写进去的那一份」来认,认的时间窗给 3 秒;
/// 漏了最多是这次不同步,下次复制照样。
/// </summary>
public sealed class HostClipboard : IDisposable
{
    /// <summary>写完到下一轮轮询抵达之间的最长间隔。超过就当是用户自己复制的。</summary>
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(3);

    /// <summary>轮询间隔。比人手一次复制的节奏细,又不至于每帧都去读剪贴板。</summary>
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(700);

    /// <summary>一次本机剪贴板快照:文本与文件清单(可同时为空,那不算一次变更)。</summary>
    public sealed record Snapshot(string Text, IReadOnlyList<string> Files)
    {
        public bool IsEmpty => Text.Length == 0 && Files.Count == 0;
    }

    /// <summary>本机剪贴板内容变了,在 UI 线程触发;全空的内容不触发。</summary>
    public event Action<Snapshot>? LocalChanged;

    private readonly TopLevel _host;
    private readonly DispatcherTimer _timer;

    /// <summary>上一轮看到的内容。轮询是没有事件的,不自己记一份就分不清变没变。</summary>
    private Snapshot _current = new("", []);

    private string? _lastWrittenFromRemote;
    private IReadOnlyList<string>? _lastWrittenFilesFromRemote;
    private DateTime _writtenAt;
    private bool _polling;
    private bool _disposed;

    /// <param name="host">宿主窗口。剪贴板与存储提供程序都从这里取。</param>
    public HostClipboard(TopLevel host)
    {
        _host = host;
        _timer = new DispatcherTimer { Interval = PollInterval };
        _timer.Tick += (_, _) => _ = PollAsync();
        _timer.Start();

        // 建起来先读一次:监听模型只报"变更",而连上那一刻剪贴板里往往已经有东西,
        // 用户不重新复制,本机→远端这一趟就没有格式表可报。
        _ = PollAsync();
    }

    /// <summary>
    /// 读一遍剪贴板,和上一轮比。命中「刚由远端写进来的那一份」就不报。
    /// 别的进程改剪贴板也会走到这里,但内容对得上、又只在写完的短暂窗口内 —— 判得准。
    /// </summary>
    private async Task PollAsync()
    {
        // 上一轮还没回来就跳过这一拍:剪贴板慢的时候别把读取排成队。
        if (_disposed || _polling)
            return;

        _polling = true;
        try
        {
            var snapshot = await ReadAsync();
            var previous = _current;
            if (string.Equals(snapshot.Text, previous.Text, StringComparison.Ordinal)
                && SameFiles(snapshot.Files, previous.Files))
                return;

            _current = snapshot;

            var echoed = DateTime.Now - _writtenAt < EchoWindow;
            if (echoed && snapshot.Text.Length > 0 && snapshot.Text == _lastWrittenFromRemote)
                return;
            if (echoed && snapshot.Files.Count > 0 && SameFiles(snapshot.Files, _lastWrittenFilesFromRemote))
                return;

            if (snapshot.IsEmpty)
                return;

            LocalChanged?.Invoke(snapshot);
        }
        catch (Exception ex)
        {
            AppLog.Write($"轮询本机剪贴板失败:{ex.Message}");
        }
        finally
        {
            _polling = false;
        }
    }

    private static bool SameFiles(IReadOnlyList<string> a, IReadOnlyList<string>? b)
    {
        if (b is null || a.Count != b.Count)
            return false;
        for (var i = 0; i < a.Count; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>
    /// 把远端取回的文本写进本机剪贴板。必须在 UI 线程调用。
    /// 剪贴板被别的进程占着时底层会抛,这里如实记一行,不重试到把 UI 卡住。
    /// </summary>
    public void WriteFromRemote(string text)
    {
        _lastWrittenFromRemote = text;
        _lastWrittenFilesFromRemote = null;
        _writtenAt = DateTime.Now;
        _ = WriteTextAsync(text);
    }

    private async Task WriteTextAsync(string text)
    {
        try
        {
            var clipboard = _host.Clipboard;
            if (clipboard is null)
                return;

            await clipboard.SetTextAsync(text);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端文本写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 把远端取回的文件(已在临时目录落盘)写成本机剪贴板的文件列表。
    /// 同样必须在 UI 线程调用;成败都像实记一句。
    /// </summary>
    public void WriteFromRemoteFiles(IReadOnlyList<string> files)
    {
        _lastWrittenFromRemote = null;
        _lastWrittenFilesFromRemote = files.ToArray();
        _writtenAt = DateTime.Now;
        _ = WriteFilesAsync(files);
    }

    private async Task WriteFilesAsync(IReadOnlyList<string> files)
    {
        try
        {
            var clipboard = _host.Clipboard;
            if (clipboard is null)
                return;

            // 剪贴板要的是 IStorageItem,不是路径字符串;临时文件是刚落盘的,
            // 拿不到就整批放弃 —— 半份文件列表比没有更让人困惑。
            var items = new List<IStorageItem>(files.Count);
            foreach (var path in files)
            {
                var item = await _host.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
                if (item is null)
                {
                    AppLog.Write($"远端文件写进本机剪贴板时找不到:{path}");
                    return;
                }

                items.Add(item);
            }

            if (items.Count > 0)
                await clipboard.SetFilesAsync(items);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端文件列表写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 本机剪贴板此刻的内容快照(文本 + 文件清单)。
    /// 新建远程会话时要用一次:轮询只报"变更",已缓存的那一份才是连上那一刻的现状。
    /// </summary>
    public Snapshot CurrentSnapshot() => _current;

    /// <summary>本机剪贴板此刻的文本,没有就给空串。</summary>
    public string CurrentText() => _current.Text;

    /// <summary>读本机剪贴板的文本与文件列表。没有、或剪贴板正被占用都给空的。</summary>
    private async Task<Snapshot> ReadAsync()
    {
        var text = "";
        var files = new List<string>();

        var clipboard = _host.Clipboard;
        if (clipboard is null)
            return new Snapshot(text, files);

        try
        {
            text = await clipboard.TryGetTextAsync() ?? "";
        }
        catch (Exception ex)
        {
            // CLIPBRD_E_CANT_OPEN:别的进程正握着剪贴板(常见于刚复制完的那一下)。
            AppLog.Write($"读本机剪贴板失败:{ex.Message}");
        }

        try
        {
            var items = await clipboard.TryGetFilesAsync();
            if (items is not null)
                foreach (var item in items)
                {
                    var path = item?.Path.LocalPath;
                    if (!string.IsNullOrEmpty(path))
                        files.Add(path);
                }
        }
        catch (Exception ex)
        {
            AppLog.Write($"读本机剪贴板文件列表失败:{ex.Message}");
        }

        return new Snapshot(text, files);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _timer.Stop();
    }
}
