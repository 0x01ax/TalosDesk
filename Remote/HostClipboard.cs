using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace TalosDesk.Remote;

/// <summary>
/// 本机剪贴板与远端图形会话之间的桥:文本双向,文件清单(CF_HDROP)也双向。
///
/// WPF 没有「剪贴板变了」这回事,只能挂 Win32 的 <c>AddClipboardFormatListener</c>
/// 收 <c>WM_CLIPBOARDUPDATE</c>。一个会话挂一个监听太吵(切标签时谁的变更算数说不清),
/// 所以整个应用挂一个:谁在当前标签上,内容就给谁。
///
/// 回环必须挡 —— 从远端取回的内容(文本或落到临时目录的文件列表)写进本机剪贴板,
/// 这一写必然又触发一次变更通知,再报回远端就成了两边互相报不停。
/// 这里靠「这就是我刚刚写进去的那一份」来认,认的时间窗给 3 秒:系统剪贴板慢的时候
/// 也不会漏,漏了最多是这次不同步,下次复制照样。
/// </summary>
public sealed class HostClipboard : IDisposable
{
    private const int WM_CLIPBOARDUPDATE = 0x031D;

    /// <summary>写完到变更通知抵达之间的最长间隔。超过就当是用户自己复制的。</summary>
    private static readonly TimeSpan EchoWindow = TimeSpan.FromSeconds(3);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    /// <summary>一次本机剪贴板快照:文本与文件清单(可同时为空,那不算一次变更)。</summary>
    public sealed record Snapshot(string Text, IReadOnlyList<string> Files)
    {
        public bool IsEmpty => Text.Length == 0 && Files.Count == 0;
    }

    /// <summary>本机剪贴板内容变了,在 UI 线程触发;全空的内容不触发。</summary>
    public event Action<Snapshot>? LocalChanged;

    private readonly IntPtr _hwnd;
    private readonly HwndSource? _source;
    private readonly HwndSourceHook _hook;
    private bool _listening;

    private string? _lastWrittenFromRemote;
    private IReadOnlyList<string>? _lastWrittenFilesFromRemote;
    private DateTime _writtenAt;

    /// <param name="window">宿主窗口。必须在 HWND 已经建好之后建(OnSourceInitialized 或更晚)。</param>
    public HostClipboard(Window window)
    {
        // 委托实例要先定下来:挂上去和摘下来必须是同一个,后面成没成都一样。
        _hook = OnMessage;

        _hwnd = new WindowInteropHelper(window).Handle;
        _source = HwndSource.FromHwnd(_hwnd);
        if (_hwnd == IntPtr.Zero || _source is null)
        {
            AppLog.Write("剪贴板桥没建起来:窗口句柄还没就绪,远端复制粘贴这一趟不接");
            return;
        }

        _source.AddHook(_hook);
        _listening = AddClipboardFormatListener(_hwnd);
        if (!_listening)
            AppLog.Write("剪贴板监听没挂上(AddClipboardFormatListener 失败),远端复制粘贴这一趟不接");
    }

    private IntPtr OnMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_CLIPBOARDUPDATE)
            OnClipboardUpdate();
        return IntPtr.Zero;
    }

    private void OnClipboardUpdate()
    {
        if (!_listening)
            return;

        var text = ReadText();
        var files = ReadFiles();

        // 刚由远端写进来的那一份不再报回远端。别的进程改剪贴板也会走到这里,
        // 但内容对得上、又只在写完的短暂窗口内 —— 判得准。
        var echoed = DateTime.Now - _writtenAt < EchoWindow;
        if (echoed && text.Length > 0 && text == _lastWrittenFromRemote)
            return;
        if (echoed && files.Count > 0 && SameFiles(files, _lastWrittenFilesFromRemote))
            return;

        if (text.Length == 0 && files.Count == 0)
            return;

        LocalChanged?.Invoke(new Snapshot(text, files));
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
    /// 把远端取回的文本写进本机剪贴板。必须在 UI 线程调用(WPF 的剪贴板只认 STA 线程)。
    /// 剪贴板被别的进程占着时 WPF 直接抛,这里如实记一行,不重试到把 UI 卡住。
    /// </summary>
    public void WriteFromRemote(string text)
    {
        _lastWrittenFromRemote = text;
        _lastWrittenFilesFromRemote = null;
        _writtenAt = DateTime.Now;
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端文本写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 把远端取回的文件(已在临时目录落盘)写成本机剪贴板的文件列表(CF_HDROP)。
    /// 同样必须在 UI 线程调用;成败都像实记一句。
    /// </summary>
    public void WriteFromRemoteFiles(IReadOnlyList<string> files)
    {
        _lastWrittenFromRemote = null;
        _lastWrittenFilesFromRemote = files.ToArray();
        _writtenAt = DateTime.Now;
        try
        {
            var collection = new StringCollection();
            collection.AddRange(files.ToArray());
            Clipboard.SetFileDropList(collection);
        }
        catch (Exception ex)
        {
            AppLog.Write($"远端文件列表写进本机剪贴板失败:{ex.Message}");
        }
    }

    /// <summary>
    /// 本机剪贴板此刻的内容快照(文本 + 文件清单)。
    /// 新建远程会话时要用一次:监听器只报"变更",而连上那一刻剪贴板里往往已经有东西 ——
    /// 用户不重新复制,本机→远端这一趟就没有格式表可报。
    /// </summary>
    public Snapshot CurrentSnapshot() => new(ReadText(), ReadFiles());

    /// <summary>本机剪贴板此刻的文本,没有就给空串。</summary>
    public string CurrentText() => ReadText();

    /// <summary>读本机剪贴板的文本。没有文本或剪贴板正被占用都返回空串。</summary>
    private static string ReadText()
    {
        try
        {
            return Clipboard.ContainsText() ? Clipboard.GetText() : "";
        }
        catch (Exception ex)
        {
            // CLIPBRD_E_CANT_OPEN:别的进程正握着剪贴板(常见于刚复制完的那一下)。
            AppLog.Write($"读本机剪贴板失败:{ex.Message}");
            return "";
        }
    }

    /// <summary>读本机剪贴板的文件列表(CF_HDROP)。没有或正被占用都给空表。</summary>
    private static IReadOnlyList<string> ReadFiles()
    {
        try
        {
            if (!Clipboard.ContainsFileDropList())
                return [];

            var list = new List<string>();
            foreach (string? path in Clipboard.GetFileDropList())
                if (!string.IsNullOrEmpty(path))
                    list.Add(path);
            return list;
        }
        catch (Exception ex)
        {
            AppLog.Write($"读本机剪贴板文件列表失败:{ex.Message}");
            return [];
        }
    }

    public void Dispose()
    {
        if (!_listening)
            return;

        _listening = false;
        RemoveClipboardFormatListener(_hwnd);
        _source?.RemoveHook(_hook);
    }
}
