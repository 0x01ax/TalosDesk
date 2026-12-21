using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TalosDesk.Rdp;

namespace TalosDesk.Remote;

/// <summary>
/// 本机剪贴板与远端图形会话之间的桥:文本、文件清单、位图(CF_DIB)与 HTML 双向。
///
/// 【为什么是轮询】Avalonia 没有「剪贴板变了」这个事件,也没有 Win32 的
/// <c>AddClipboardFormatListener</c> 可挂。一个会话挂一个监听本来也太吵
/// (切标签时谁的变更算数说不清),所以整个应用一个桥、定时空转轮询:
/// 内容没变就什么都不做,变了才报给当前标签上的会话。
/// 比事件模型多花的那点开销是每次 tick 读一次剪贴板,和读一次系统状态同级。
///
/// 位图比较贵,只在剪贴板里既没文本也没文件时才读它 —— 复制图片时通常就是这个形态;
/// 浏览器「复制图片」会同时给 HTML/文本的,按 HTML/文本走。
///
/// 回环必须挡 —— 从远端取回的内容写进本机剪贴板,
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

    /// <summary>Windows 注册格式 "HTML Format" 在 Avalonia 里的平台格式通道。</summary>
    private static readonly DataFormat<byte[]> HtmlFormat =
        DataFormat.CreateBytesPlatformFormat(RdpClipFormats.FormatHtml);

    /// <summary>一次本机剪贴板快照:文本、文件清单、位图(CF_DIB)与 HTML(可同时为空,那不算一次变更)。</summary>
    public sealed record Snapshot(string Text, IReadOnlyList<string> Files, byte[]? Dib = null, string? Html = null)
    {
        public bool IsEmpty => Text.Length == 0 && Files.Count == 0 &&
            Dib is not { Length: > 0 } && string.IsNullOrEmpty(Html);
    }

    /// <summary>本机剪贴板内容变了,在 UI 线程触发;全空的内容不触发。</summary>
    public event Action<Snapshot>? LocalChanged;

    private readonly TopLevel _host;
    private readonly DispatcherTimer _timer;

    /// <summary>上一轮看到的内容。轮询是没有事件的,不自己记一份就分不清变没变。</summary>
    private Snapshot _current = new("", []);

    private string? _lastWrittenFromRemote;
    private IReadOnlyList<string>? _lastWrittenFilesFromRemote;
    private byte[]? _lastWrittenDib;
    private string? _lastWrittenHtml;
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
            if (SameSnapshot(snapshot, previous))
                return;

            _current = snapshot;

            if (MatchesLastWritten(snapshot))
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

    private static bool SameSnapshot(Snapshot a, Snapshot b) =>
        string.Equals(a.Text, b.Text, StringComparison.Ordinal)
        && SameFiles(a.Files, b.Files)
        && SameBytes(a.Dib, b.Dib)
        && string.Equals(a.Html ?? "", b.Html ?? "", StringComparison.Ordinal);

    private static bool SameBytes(byte[]? a, byte[]? b)
    {
        if (a is null || a.Length == 0)
            return b is null || b.Length == 0;
        if (b is null || a.Length != b.Length)
            return false;
        return a.AsSpan().SequenceEqual(b);
    }

    private bool MatchesLastWritten(Snapshot snapshot)
    {
        if (DateTime.Now - _writtenAt >= EchoWindow)
            return false;

        if (snapshot.Text.Length > 0 && snapshot.Text == _lastWrittenFromRemote)
            return true;
        if (snapshot.Files.Count > 0 && SameFiles(snapshot.Files, _lastWrittenFilesFromRemote))
            return true;
        if (snapshot.Dib is { Length: > 0 } && SameBytes(snapshot.Dib, _lastWrittenDib))
            return true;
        if (!string.IsNullOrEmpty(snapshot.Html) && snapshot.Html == _lastWrittenHtml)
            return true;

        return false;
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
        _lastWrittenDib = null;
        _lastWrittenHtml = null;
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
        _lastWrittenDib = null;
        _lastWrittenHtml = null;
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
                IStorageItem? item = null;
                try
                {
                    // 目录也要能进剪贴板:递归取回的文件可能有目录项。
                    if (Directory.Exists(path))
                        item = await _host.StorageProvider.TryGetFolderFromPathAsync(new Uri(path));
                    else
                        item = await _host.StorageProvider.TryGetFileFromPathAsync(new Uri(path));
                }
                catch (Exception ex)
                {
                    AppLog.Write($"远端文件写进本机剪贴板时取不到:{path}({ex.Message})");
                }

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
    /// 把远端取回的位图(CF_DIB 原始字节)写进本机剪贴板。必须在 UI 线程调用。
    /// </summary>
    public void WriteFromRemoteImage(byte[] dib)
    {
        _lastWrittenFromRemote = null;
        _lastWrittenFilesFromRemote = null;
        _lastWrittenDib = dib;
        _lastWrittenHtml = null;
        _writtenAt = DateTime.Now;
        _ = WriteImageAsync(dib);
    }

    private async Task WriteImageAsync(byte[] dib)
    {
        try
        {
            var clipboard = _host.Clipboard;
            if (clipboard is null || !RdpClipFormats.LooksLikeDib(dib))
                return;

            // CF_DIB 没有 "BM" 文件头,解码器只认完整 BMP,先补头再解。
            using var stream = new MemoryStream(RdpClipFormats.WrapDibAsBmp(dib), writable: false);
            using var bitmap = new Bitmap(stream);
            await clipboard.SetBitmapAsync(bitmap);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端位图写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 把远端取回的 HTML 片段以 Windows "HTML Format" 写进本机剪贴板。必须在 UI 线程调用。
    /// </summary>
    public void WriteFromRemoteHtml(string html)
    {
        _lastWrittenFromRemote = null;
        _lastWrittenFilesFromRemote = null;
        _lastWrittenDib = null;
        _lastWrittenHtml = html;
        _writtenAt = DateTime.Now;
        _ = WriteHtmlAsync(html);
    }

    private async Task WriteHtmlAsync(string html)
    {
        try
        {
            var clipboard = _host.Clipboard;
            if (clipboard is null || string.IsNullOrEmpty(html))
                return;

            var encoded = RdpClipFormats.EncodeHtml(html);
            await clipboard.SetValueAsync(HtmlFormat, encoded);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端 HTML 写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 本机剪贴板此刻的内容快照(文本 + 文件清单 + 位图 + HTML)。
    /// 新建远程会话时要用一次:轮询只报"变更",已缓存的那一份才是连上那一刻的现状。
    /// </summary>
    public Snapshot CurrentSnapshot() => _current;

    /// <summary>本机剪贴板此刻的文本,没有就给空串。</summary>
    public string CurrentText() => _current.Text;

    /// <summary>读本机剪贴板的文本、文件列表、HTML 与位图。没有、或剪贴板正被占用都给空的。</summary>
    private async Task<Snapshot> ReadAsync()
    {
        var text = "";
        var files = new List<string>();
        byte[]? dib = null;
        string? html = null;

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

        try
        {
            var formats = await clipboard.GetDataFormatsAsync();
            if (formats.Contains(HtmlFormat))
            {
                var bytes = await clipboard.TryGetValueAsync(HtmlFormat);
                if (bytes is { Length: > 0 })
                    html = RdpClipFormats.DecodeHtml(bytes);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"读本机剪贴板 HTML 失败:{ex.Message}");
        }

        // 位图只在既没文本也没文件时才读:图片剪贴板通常是这个形态,
        // 而每 700ms 把一张图拷出来转 DIB 太贵,有文本/HTML 时优先走轻的两路。
        if (text.Length == 0 && files.Count == 0)
        {
            try
            {
                using var bitmap = await clipboard.TryGetBitmapAsync();
                if (bitmap is not null)
                    dib = BitmapToDib(bitmap);
            }
            catch (Exception ex)
            {
                AppLog.Write($"读本机剪贴板位图失败:{ex.Message}");
            }
        }

        return new Snapshot(text, files, dib, html);
    }

    /// <summary>把 Avalonia 的 Bitmap 拷成 CF_DIB(32 位 BI_RGB、自下而上)。</summary>
    private static byte[]? BitmapToDib(Bitmap bitmap)
    {
        var width = bitmap.PixelSize.Width;
        var height = bitmap.PixelSize.Height;
        if (width <= 0 || height <= 0)
            return null;

        using var surface = new WriteableBitmap(
            new PixelSize(width, height), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
        using (var locked = surface.Lock())
            bitmap.CopyPixels(locked);

        var pixels = new byte[width * height * 4];
        using (var locked = surface.Lock())
        {
            for (var y = 0; y < height; y++)
                Marshal.Copy(locked.Address + (y * locked.RowBytes), pixels, y * width * 4, width * 4);
        }

        return RdpClipFormats.BuildDibFromBgra(pixels, width, height, width * 4);
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _timer.Stop();
    }
}
