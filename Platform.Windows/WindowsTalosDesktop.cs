using System.ComponentModel;
using System.Runtime.InteropServices;
using TalosDesk.Rdp;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>GDI 捕获当前输入桌面，SendInput 注入；锁屏及 UAC 安全桌面绝不回退捕获。</summary>
internal sealed class WindowsTalosDesktop : ITalosDesktop
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Rect> _monitors = [];
    private readonly Dictionary<int, (ushort Scan, uint Flags)> _keys = [];
    private int _buttons;
    private Rect _selected;
    private bool _disposed;
    private readonly TalosCapturePool _captures = new();
    private nint _screen, _memory, _bitmap, _previous, _bits;
    private int _captureWidth, _captureHeight;
#if TALOS_WINDOWS_PLATFORM
    private WindowsDxgiCapture? _dxgi;
    private string? _dxgiMonitor;
    private int _dxgiRetry;
    internal string CaptureBackend => _dxgi is null ? "GDI DIBSection" : "DXGI Desktop Duplication";
#else
    internal string CaptureBackend => "GDI DIBSection";
#endif
    public IReadOnlyList<TalosMonitor> Monitors { get; }
    /// <summary>提升进程时钟粒度到 1ms：默认 15.6ms 会让节拍等待与 1ms 轮询一次睡满整帧。</summary>
    static WindowsTalosDesktop()
    {
        try { TimeBeginPeriod(1); } catch (DllNotFoundException) { }
    }
    public WindowsTalosDesktop()
    {
        EnsureDesktop();
        var monitors = new List<TalosMonitor>();
        MonitorProc callback = (nint monitor, nint _, ref Rect rect, nint data) =>
        {
            var id = monitor.ToString(); _monitors[id] = rect;
            monitors.Add(new(id, $"显示器 {monitors.Count + 1} · {rect.Right - rect.Left}×{rect.Bottom - rect.Top}", rect.Right - rect.Left, rect.Bottom - rect.Top));
            return true;
        };
        if (!EnumDisplayMonitors(0, 0, callback, 0) || monitors.Count == 0) throw new Win32Exception("无法枚举显示器");
        Monitors = monitors; _selected = _monitors[monitors[0].Id];
    }
    private static string DesktopName(nint desktop)
    {
        var buffer = new char[256];
        if (!GetUserObjectInformation(desktop, 2, buffer, buffer.Length * 2, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new string(buffer).TrimEnd('\0');
    }
    private static void EnsureDesktop()
    {
        var desktop = OpenInputDesktop(0, false, 1);
        if (desktop == 0) throw new InvalidOperationException("输入桌面不可访问，共享已暂停");
        try
        {
            var name = DesktopName(desktop);
            if (name.Equals("Winlogon", StringComparison.OrdinalIgnoreCase)
                || !name.Equals(DesktopName(GetThreadDesktop(GetCurrentThreadId())), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("锁屏或安全桌面不能共享");
        }
        finally { CloseDesktop(desktop); }
    }
    public TalosCapture Capture(string monitorId)
    {
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this); EnsureDesktop();
            if (!_monitors.TryGetValue(monitorId, out var rect)) throw new InvalidOperationException("显示器已移除");
            _selected = rect;
            var width = rect.Right - rect.Left; var height = rect.Bottom - rect.Top;
            if (width < 1 || height < 1 || (long)width * height > 16777216) throw new InvalidOperationException("显示器尺寸超出捕获限制");
            EnsureCapture(width, height);
            var capture = _captures.Rent(width, height);
            try
            {
                var duplicated = false; var drawCursor = true;
#if TALOS_WINDOWS_PLATFORM
                if (_dxgiMonitor != monitorId)
                {
                    _dxgi?.Dispose(); _dxgi = WindowsDxgiCapture.TryCreate(nint.Parse(monitorId)); _dxgiMonitor = monitorId; _dxgiRetry = 0;
                }
                else if (_dxgi is null && ++_dxgiRetry >= 300)
                {
                    // RDP 会话下 Desktop Duplication 不可用，回到控制台会话后周期性重试。
                    _dxgiRetry = 0; _dxgi = WindowsDxgiCapture.TryCreate(nint.Parse(monitorId));
                }
                if (_dxgi is not null) duplicated = _dxgi.Capture(capture.Bgra, width, height, out drawCursor);
                if (duplicated && drawCursor) Marshal.Copy(capture.Bgra, 0, _bits, capture.Bgra.Length);
#endif
                if (!duplicated && !BitBlt(_memory, 0, 0, width, height, _screen, rect.Left, rect.Top, 0x40cc0020)) throw new Win32Exception(Marshal.GetLastWin32Error());
                var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                if ((!duplicated || drawCursor) && GetCursorInfo(ref cursor) && (cursor.Flags & 1) != 0)
                {
                    var icon = new IconInfo();
                    if (GetIconInfo(cursor.Cursor, out icon))
                    {
                        try { DrawIconEx(_memory, cursor.X - rect.Left - (int)icon.XHotspot, cursor.Y - rect.Top - (int)icon.YHotspot, cursor.Cursor, 0, 0, 0, 0, 3); }
                        finally { if (icon.Mask != 0) DeleteObject(icon.Mask); if (icon.Color != 0) DeleteObject(icon.Color); }
                    }
                }
                if (!GdiFlush()) throw new Win32Exception(Marshal.GetLastWin32Error());
                if (!duplicated || drawCursor) Marshal.Copy(_bits, capture.Bgra, 0, capture.Bgra.Length);
                TalosFrames.NormalizePixels(capture.Bgra);
                EnsureDesktop();
                return capture;
            }
            catch { capture.Dispose(); ResetCapture(); throw; }
        }
    }
    private void EnsureCapture(int width, int height)
    {
        if (_bitmap != 0 && width == _captureWidth && height == _captureHeight) return;
        ResetCapture();
        try
        {
            _screen = GetDC(0); _memory = CreateCompatibleDC(_screen);
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
            _bitmap = CreateDIBSection(_screen, ref info, 0, out _bits, 0, 0);
            if (_screen == 0 || _memory == 0 || _bitmap == 0 || _bits == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _previous = SelectObject(_memory, _bitmap);
            if (_previous == 0 || _previous == -1) throw new Win32Exception(Marshal.GetLastWin32Error());
            _captureWidth = width; _captureHeight = height;
        }
        catch { ResetCapture(); throw; }
    }
    private void ResetCapture()
    {
        if (_previous != 0 && _previous != -1) SelectObject(_memory, _previous);
        if (_bitmap != 0) DeleteObject(_bitmap);
        if (_memory != 0) DeleteDC(_memory);
        if (_screen != 0) ReleaseDC(0, _screen);
        _screen = _memory = _bitmap = _previous = _bits = 0;
#if TALOS_WINDOWS_PLATFORM
        _dxgi?.Dispose(); _dxgi = null; _dxgiMonitor = null; _dxgiRetry = 0;
#endif
    }
    private static void Send(Input input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1) throw new Win32Exception(Marshal.GetLastWin32Error(), "键鼠输入被系统拒绝");
    }
    private static void SendScan(ushort scan, uint flags, bool down) => Send(new Input
    { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = scan, Flags = flags | (down ? 0u : 2u) } } });
    public void Key(bool down, int keysym)
    {
        lock (_gate)
        {
            EnsureDesktop();
            if (_keys.TryGetValue(keysym, out var held))
            {
                SendScan(held.Scan, held.Flags, down);
                if (!down) _keys.Remove(keysym);
                return;
            }
            if (!down) return;
            if (!RdpKeymap.TryMap(keysym, out var scan, out var extended))
            {
                var value = (keysym & 0xff000000) == 0x01000000 ? keysym & 0xffffff : keysym;
                if (System.Text.Rune.IsValid(value) && (value < 0xff00 || value > 0xffff)) Text(char.ConvertFromUtf32(value));
                return;
            }
            if (_keys.Count >= 256) throw new InvalidOperationException("按键数超出限制");
            var flags = 8u | (extended ? 1u : 0u);
            SendScan(scan, flags, true); _keys[keysym] = (scan, flags);
        }
    }
    public void Text(string text)
    {
        lock (_gate)
        {
            EnsureDesktop();
            foreach (var c in text) { SendScan(c, 4, true); SendScan(c, 4, false); }
        }
    }
    public void Pointer(int x, int y, int buttons)
    {
        lock (_gate)
        {
            EnsureDesktop();
            if (!SetCursorPos(_selected.Left + x, _selected.Top + y)) throw new Win32Exception(Marshal.GetLastWin32Error());
            ChangeButtons(buttons);
        }
    }
    private void ChangeButtons(int buttons)
    {
        uint flags = 0;
        int[] masks = [1, 2, 4]; uint[] downs = [2, 32, 8]; uint[] ups = [4, 64, 16];
        for (var i = 0; i < 3; i++) if (((_buttons ^ buttons) & masks[i]) != 0) flags |= (buttons & masks[i]) != 0 ? downs[i] : ups[i];
        if (flags != 0) Send(new Input { Data = new InputUnion { Mouse = new MouseInput { Flags = flags } } });
        _buttons = buttons;
    }
    public void Wheel(int delta, bool horizontal)
    {
        lock (_gate) { EnsureDesktop(); Send(new Input { Data = new InputUnion { Mouse = new MouseInput { Flags = horizontal ? 0x1000u : 0x800u, MouseData = unchecked((uint)delta) } } }); }
    }
    public void ReleaseAll()
    {
        lock (_gate)
        {
            // 仍清空账本；安全桌面切换时不能向另一桌面注入任何事件。
            try { EnsureDesktop(); foreach (var held in _keys.Values) SendScan(held.Scan, held.Flags, false); ChangeButtons(0); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            finally { _keys.Clear(); _buttons = 0; }
        }
    }
    public void Dispose() { lock (_gate) { if (_disposed) return; ReleaseAll(); ResetCapture(); _captures.Dispose(); _disposed = true; } }

    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    private delegate bool MonitorProc(nint monitor, nint dc, ref Rect rect, nint data);
    [StructLayout(LayoutKind.Sequential)] private struct BitmapInfo
    { public uint Size; public int Width, Height; public ushort Planes, BitCount; public uint Compression, SizeImage; public int XPels, YPels; public uint Used, Important, Color; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo { public int Size; public uint Flags; public nint Cursor; public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct IconInfo { public int IsIcon; public uint XHotspot, YHotspot; public nint Mask, Color; }
    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Type; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion
    { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyboardInput Keyboard; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint MouseData, Flags, Time; public nuint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyboardInput { public ushort VirtualKey, Scan; public uint Flags, Time; public nuint Extra; }
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EnumDisplayMonitors(nint dc, nint rect, MonitorProc callback, nint data);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint OpenInputDesktop(uint flags, bool inherit, uint access);
    [DllImport("user32.dll")] private static extern bool CloseDesktop(nint desktop);
    [DllImport("user32.dll")] private static extern nint GetThreadDesktop(uint threadId);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", EntryPoint = "GetUserObjectInformationW", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool GetUserObjectInformation(nint obj, int index, [Out] char[] buffer, int length, out int needed);
    [DllImport("user32.dll")] private static extern nint GetDC(nint window);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint window, nint dc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool GdiFlush();
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint dc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool BitBlt(nint dest, int x, int y, int width, int height, nint source, int sx, int sy, uint operation);
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint milliseconds);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int GetDIBits(nint dc, nint bitmap, uint start, uint lines, [Out] byte[] bits, ref BitmapInfo info, uint usage);
    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CursorInfo info);
    [DllImport("user32.dll")] private static extern bool GetIconInfo(nint icon, out IconInfo info);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint dc, int x, int y, nint icon, int width, int height, uint step, nint brush, uint flags);
    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetCursorPos(int x, int y);
}
