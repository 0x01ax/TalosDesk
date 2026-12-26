namespace TalosDesk.TalosLink;

public enum TalosMode : byte { View = 0, Control = 1 }
public sealed record TalosMonitor(string Id, string Name, int Width, int Height);
public sealed record TalosCapture(byte[] Bgra, int Width, int Height);
public sealed record TalosPeerRequest(string Address, string Fingerprint, TalosMode Mode);

/// <summary>仅共享已登录桌面；平台实现必须在锁屏或安全桌面切换时拒绝捕屏及输入。</summary>
public interface ITalosDesktop : IDisposable
{
    IReadOnlyList<TalosMonitor> Monitors { get; }
    TalosCapture Capture(string monitorId);
    void Key(bool down, int keysym);
    void Text(string text);
    void Pointer(int x, int y, int buttons);
    void Wheel(int delta, bool horizontal);
    void ReleaseAll();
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
    public int Set(TalosMode mode)
    {
        lock (_gate)
        {
            desktop.ReleaseAll();
            _mode = mode;
            _clipboard = false;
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
            if (_mode != TalosMode.Control || epoch != _epoch || clipboard && !_clipboard)
                return false;
            action();
            return true;
        }
    }
}
