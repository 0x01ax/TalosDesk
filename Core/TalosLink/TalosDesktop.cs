namespace TalosDesk.TalosLink;

public enum TalosMode : byte { View = 0, Control = 1 }
public sealed record TalosMonitor(string Id, string Name, int Width, int Height);

/// <summary>光标形状使用物理像素，位置相对当前共享显示器；形状数组发布后不可再修改。</summary>
public sealed record TalosCursorSnapshot(int X, int Y, int DesktopWidth, int DesktopHeight,
    bool Visible, TalosDesk.Remote.RemotePointerShape? Shape, bool OutsideSharedDesktop = false, bool Available = true);

/// <summary>可选的无光标采集与独立光标源。实现必须保证 CaptureWithoutCursor 不含光标。</summary>
public interface ITalosCursorSource
{
    TalosCapture? CaptureWithoutCursor(string monitorId, bool onlyNew);
    TalosCursorSnapshot? CaptureCursor(string monitorId);
}
/// <summary>捕获像素仅在归还前有效；调用方负责 Dispose，不能保留可写数组作为增量基线。</summary>
public sealed record TalosCapture : IDisposable
{
    private readonly byte[] _pixels;
    private Action<byte[]>? _return;
    private int _disposed;
    public byte[] Bgra { get { ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this); return _pixels; } }
    public int Width { get; }
    public int Height { get; }
    public TalosCapture(byte[] Bgra, int Width, int Height) : this(Bgra, Width, Height, null) { }
    internal TalosCapture(byte[] pixels, int width, int height, Action<byte[]>? release)
    { _pixels = pixels; Width = width; Height = height; _return = release; }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0) Interlocked.Exchange(ref _return, null)?.Invoke(_pixels);
    }
}

/// <summary>会话内精确长度缓冲池；最多保留三幅已归还画面，不与当前捕获共享可写存储。</summary>
internal sealed class TalosCapturePool : IDisposable
{
    private readonly object _gate = new();
    private readonly Stack<byte[]> _free = new();
    private int _length;
    private bool _disposed;
    public TalosCapture Rent(int width, int height)
    {
        var length = checked(width * height * 4);
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_length != length) { _free.Clear(); _length = length; }
            return new(_free.TryPop(out var pixels) ? pixels : new byte[length], width, height, Return);
        }
    }
    private void Return(byte[] pixels)
    { lock (_gate) if (!_disposed && pixels.Length == _length && _free.Count < 3) _free.Push(pixels); }
    public void Dispose() { lock (_gate) { _disposed = true; _free.Clear(); } }
}
/// <summary>仅捕获已登录桌面；锁屏或安全桌面期间拒绝捕屏及输入，由会话层保持连接并等待桌面恢复。</summary>
public interface ITalosDesktop : IDisposable
{
    IReadOnlyList<TalosMonitor> Monitors { get; }
    /// <summary>重读显示器最新矩形与拓扑；句柄失效或拓扑变化时回退到可用显示器并返回其最新 Id。</summary>
    TalosMonitor? RefreshMonitor(string monitorId) =>
        Monitors.FirstOrDefault(m => m.Id == monitorId) ?? Monitors.FirstOrDefault();
    /// <summary>只允许无光标像素；光标必须由独立消息提供。</summary>
    TalosCapture Capture(string monitorId);
    /// <summary>等待并捕获下一帧新桌面；桌面静止无更新时返回 null（不重复拷贝旧画面）。默认实现退化为 Capture。</summary>
    TalosCapture? CaptureIfUpdated(string monitorId) => Capture(monitorId);
    void Key(bool down, int keysym);
    void Text(string text);
    void Pointer(int x, int y, int buttons);
    void Wheel(int delta, bool horizontal);
    void ReleaseAll();
    /// <summary>确保断开的会话可自动切回可用桌面（Windows 预授权任务）；allowPrompt 仅限本地用户主动开启协助时传入。</summary>
    Task EnsureSessionRecoveryAsync(bool allowPrompt) => Task.CompletedTask;
}

/// <summary>可选实现：主动探测桌面当前是否可共享（不抛异常）；没有实现时按捕获异常推断。</summary>
internal interface ITalosDesktopStatus
{
    TalosDesktopState ProbeState();
}

/// <summary>宿主剪贴板文本访问；工作进程在同一交互会话内直接读写系统剪贴板，不依赖界面进程。</summary>
public interface ITalosHostClipboard
{
    string? GetText();
    void SetText(string text);
}

/// <summary>可选实现：读取显示器当前刷新率（Hz），未知返回 0。</summary>
internal interface ITalosRefreshRate
{
    int RefreshRateFor(string monitorId);
}

/// <summary>可选实现：把键鼠注入固定到专用线程（Windows 在该线程固定物理像素 DPI 上下文）。</summary>
internal interface ITalosInputThread
{
    void AttachInputThread();
}

/// <summary>可选实现：把共享显示器切到请求的画幅，使远端画面宽高比贴近协助端窗格后等比铺满。</summary>
internal interface ITalosDisplayResize
{
    bool TrySetDisplaySize(string? monitorId, int width, int height);
}

internal static class TalosDisplayModePlanner
{
    internal const int MinWidth = 320, MinHeight = 200;

    internal static (int Width, int Height)? NormalizeTarget(int width, int height)
    {
        var w = width & ~1; var h = height & ~1;
        if (w < MinWidth || h < MinHeight || w > TalosFrames.MaxDimension || h > TalosFrames.MaxDimension
            || (long)w * h > TalosFrames.MaxPixels) return null;
        return (w, h);
    }

    internal static (int Width, int Height)? SelectBestMode(IEnumerable<(int Width, int Height)> modes, int targetWidth, int targetHeight)
    {
        if (NormalizeTarget(targetWidth, targetHeight) is not { } target) return null;
        var targetRatio = (double)target.Width / target.Height;
        (int Width, int Height)? best = null;
        double bestRatioError = double.MaxValue;
        long bestPixelDelta = long.MaxValue;
        foreach (var (mw, mh) in modes)
        {
            if (mw < MinWidth || mh < MinHeight || mw > TalosFrames.MaxDimension || mh > TalosFrames.MaxDimension
                || (long)mw * mh > TalosFrames.MaxPixels) continue;
            // 六位小数消除 1920/1080 与 3840/2160 这类同比例模式的浮点尾差，再按像素差取更接近当前负载的一档。
            var ratioError = Math.Round(Math.Abs((double)mw / mh - targetRatio), 6);
            var pixelDelta = Math.Abs((long)mw * mh - (long)target.Width * target.Height);
            if (best is not null && (ratioError > bestRatioError || ratioError == bestRatioError && pixelDelta >= bestPixelDelta)) continue;
            best = (mw, mh); bestRatioError = ratioError; bestPixelDelta = pixelDelta;
        }
        return best;
    }
}

/// <summary>会话级权限闸门。输入与撤权串行，世代号阻止降权前的网络队列在升级后重放。</summary>
internal sealed class TalosPermission(ITalosDesktop desktop)
{
    private readonly object _gate = new();
    private TalosMode _mode;
    private int _epoch;
    private bool _clipboard;
    public (TalosMode Mode, int Epoch, bool Clipboard) Snapshot
    {
        get { lock (_gate) return (_mode, _epoch, _clipboard); }
    }
    public int Set(TalosMode mode, bool clipboard = false)
    {
        lock (_gate)
        {
            desktop.ReleaseAll();
            _mode = mode;
            _clipboard = clipboard && mode == TalosMode.Control;
            return ++_epoch;
        }
    }
    public bool EnableClipboard(bool enabled)
    {
        lock (_gate)
        {
            var next = enabled && _mode == TalosMode.Control;
            if (next != _clipboard)
            {
                desktop.ReleaseAll();
                _clipboard = next;
                ++_epoch;
            }
            return _clipboard;
        }
    }
    public bool Execute(int epoch, Action action, bool clipboard = false)
    {
        lock (_gate)
        {
            if (!Allowed(epoch, clipboard)) return false;
            action();
            return true;
        }
    }
    // 输入线程热路径直接调用类型化方法，不在注入期间分配闭包。
    internal bool Key(int epoch, bool down, int keysym)
    {
        lock (_gate)
        {
            if (!Allowed(epoch)) return false;
            desktop.Key(down, keysym);
            return true;
        }
    }
    internal bool Text(int epoch, string text)
    {
        lock (_gate)
        {
            if (!Allowed(epoch)) return false;
            desktop.Text(text);
            return true;
        }
    }
    internal bool Pointer(int epoch, int x, int y, int buttons)
    {
        lock (_gate)
        {
            if (!Allowed(epoch)) return false;
            desktop.Pointer(x, y, buttons);
            return true;
        }
    }
    internal bool Wheel(int epoch, int delta, bool horizontal)
    {
        lock (_gate)
        {
            if (!Allowed(epoch)) return false;
            desktop.Wheel(delta, horizontal);
            return true;
        }
    }
    private bool Allowed(int epoch, bool clipboard = false) =>
        _mode == TalosMode.Control && epoch == _epoch && (!clipboard || _clipboard);
}
