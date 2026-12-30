using System.ComponentModel;
using System.Runtime.InteropServices;
using TalosDesk.Rdp;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>GDI 捕获当前输入桌面，SendInput 注入；锁屏及 UAC 安全桌面绝不回退捕获。</summary>
internal sealed partial class WindowsTalosDesktop : ITalosDesktop, ITalosRefreshRate, ITalosCursorSource
{
    private readonly object _gate = new();
    private readonly object _inputGate = new();
    private readonly Dictionary<string, Rect> _monitors = [];
    private readonly Dictionary<int, (ushort Scan, uint Flags)> _keys = [];
    private int _buttons;
    private sealed record PointerOrigin(int X, int Y, int Width = 0, int Height = 0, string MonitorId = "");
    private PointerOrigin _pointerOrigin = new(0, 0);
    private volatile bool _disposed;
    private readonly TalosCapturePool _captures = new();
    private nint _screen, _memory, _bitmap, _previous, _bits;
    private int _captureWidth, _captureHeight;
    private nint _cursorDc, _cursorBitmap, _cursorPrevious, _cursorBits;
    private const int CursorPatchSize = 256;
#if TALOS_WINDOWS_PLATFORM
    private WindowsDxgiCapture? _dxgi;
    private string? _dxgiMonitor;
    private int _dxgiRetry;
    private WindowsWgcCapture? _wgc;
    private string? _wgcMonitor;
    private int _wgcWidth, _wgcHeight;
    private int _wgcRetry, _lastWgcCursorX = -1, _lastWgcCursorY = -1;
    private nint _lastWgcCursorHandle;
    private string _activeBackend = "GDI DIBSection";
    internal string CaptureBackend => _activeBackend;
#else
    internal string CaptureBackend => "GDI DIBSection";
#endif
    public IReadOnlyList<TalosMonitor> Monitors { get; private set; } = [];
    /// <summary>提升进程时钟粒度到 1ms：默认 15.6ms 会让节拍等待与 1ms 轮询一次睡满整帧。</summary>
    static WindowsTalosDesktop()
    {
        try { TimeBeginPeriod(1); } catch (DllNotFoundException) { }
    }
    public WindowsTalosDesktop()
    {
        // 不在构造时检查输入桌面：锁屏或 RDP 刚断开时也允许开启协助并监听，等待切回用户桌面后自动推流。
        var prevDpi = EnterPhysicalPixels();
        try { EnumerateMonitors(); }
        finally { LeavePhysicalPixels(prevDpi); }
        var selected = _monitors[Monitors[0].Id];
        _pointerOrigin = new(selected.Left, selected.Top, selected.Right - selected.Left, selected.Bottom - selected.Top, Monitors[0].Id);
    }
    private void EnumerateMonitors()
    {
        _monitors.Clear();
        var monitors = new List<TalosMonitor>();
        MonitorProc callback = (nint monitor, nint _, ref Rect rect, nint data) =>
        {
            var id = monitor.ToString(); _monitors[id] = rect;
            monitors.Add(new(id, $"显示器 {monitors.Count + 1} · {rect.Right - rect.Left}×{rect.Bottom - rect.Top}", rect.Right - rect.Left, rect.Bottom - rect.Top));
            return true;
        };
        if (!EnumDisplayMonitors(0, 0, callback, 0) || monitors.Count == 0) throw new Win32Exception("无法枚举显示器");
        Monitors = monitors;
    }
    private bool TryMonitorRect(string monitorId, out Rect rect)
    {
        rect = default;
        if (!nint.TryParse(monitorId, out var handle) || handle == 0) return false;
        var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
        if (!GetMonitorInfo(handle, ref info)) return false;
        rect = info.Monitor;
        return rect.Right - rect.Left > 0 && rect.Bottom - rect.Top > 0;
    }
    public TalosMonitor? RefreshMonitor(string monitorId)
    {
        lock (_gate)
        {
            if (_disposed) return null;
            var prevDpi = EnterPhysicalPixels();
            try
            {
                if (!TryMonitorRect(monitorId, out var rect))
                {
                    // 分辨率/拓扑切换后 HMONITOR 可能失效：重枚举并回退到可用显示器，不能守着旧句柄报错。
                    EnumerateMonitors();
                    var fallback = Monitors.FirstOrDefault(m => m.Id == monitorId) ?? Monitors.FirstOrDefault();
                    if (fallback is null) return null;
                    monitorId = fallback.Id;
                    TryMonitorRect(monitorId, out rect);
                }
                var width = rect.Right - rect.Left; var height = rect.Bottom - rect.Top;
                var current = new TalosMonitor(monitorId, $"显示器 · {width}×{height}", width, height);
                var list = Monitors.ToList();
                var index = list.FindIndex(m => m.Id == monitorId);
                if (index >= 0) { current = current with { Name = $"显示器 {index + 1} · {width}×{height}" }; list[index] = current; }
                else { list.Add(current); index = list.Count - 1; }
                _monitors[monitorId] = rect;
                Monitors = list;
                return current;
            }
            finally { LeavePhysicalPixels(prevDpi); }
        }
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
    public TalosCapture Capture(string monitorId) => CaptureCore(monitorId, onlyNew: false)!;
    public TalosCapture? CaptureIfUpdated(string monitorId) => CaptureCore(monitorId, onlyNew: true);

    public int RefreshRateFor(string monitorId)
    {
        try
        {
            lock (_gate)
            {
                var target = nint.Parse(monitorId);
                var info = new MonitorInfoEx { Size = Marshal.SizeOf<MonitorInfoEx>() };
                if (!GetMonitorInfo(target, ref info)) return 0;
                var mode = new DevMode { Size = (ushort)Marshal.SizeOf<DevMode>(), Fields = 0x400000 };
                if (!EnumDisplaySettings(info.Device, -1, ref mode)) return 0;
                return mode.DisplayFrequency is >= 1 and <= 1000 ? (int)mode.DisplayFrequency : 0;
            }
        }
        catch (Exception ex) when (ex is FormatException or Win32Exception) { return 0; }
    }

    public TalosCapture? CaptureWithoutCursor(string monitorId, bool onlyNew) => CaptureCore(monitorId, onlyNew, includeCursor: false);

    private TalosCapture? CaptureCore(string monitorId, bool onlyNew, bool includeCursor = true)
    {
        lock (_gate)
        {
            var prevDpi = EnterPhysicalPixels();
            try { return CaptureCorePhysical(monitorId, onlyNew, includeCursor); }
            finally { LeavePhysicalPixels(prevDpi); }
        }
    }

    private TalosCapture? CaptureCorePhysical(string monitorId, bool onlyNew, bool includeCursor)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TryReattachDisconnectedSession();
        EnsureDesktop();
        var currentMonitor = RefreshMonitor(monitorId) ?? throw new InvalidOperationException("显示器暂不可用");
        monitorId = currentMonitor.Id;
        if (!_monitors.TryGetValue(monitorId, out var rect)) throw new InvalidOperationException("显示器已移除");
            var origin = Volatile.Read(ref _pointerOrigin);
            var width = rect.Right - rect.Left; var height = rect.Bottom - rect.Top;
            if (origin.X != rect.Left || origin.Y != rect.Top || origin.Width != width || origin.Height != height || origin.MonitorId != monitorId)
                Volatile.Write(ref _pointerOrigin, new(rect.Left, rect.Top, width, height, monitorId));
            if (width < 1 || height < 1 || (long)width * height > TalosFrames.MaxPixels) throw new InvalidOperationException("显示器尺寸超出捕获限制");
            var capture = _captures.Rent(width, height);
            try
            {
                var duplicated = false; var drawCursor = true;
#if TALOS_WINDOWS_PLATFORM
                // WGC 优先：不挑 GPU 归属与虚拟屏/RDP 会话，DWM 合成路径直出；DXGI 与 GDI 依次兜底，兼容所有显卡与会话形态。
                if (_wgc is { Alive: false }) { _wgc.Dispose(); _wgc = null; _wgcRetry = 0; }
                if (_wgcMonitor != monitorId || _wgc is { Alive: true } && (_wgcWidth != width || _wgcHeight != height))
                {
                    _wgc?.Dispose(); _wgc = WindowsWgcCapture.TryCreate(nint.Parse(monitorId), width, height); _wgcMonitor = monitorId; _wgcWidth = width; _wgcHeight = height; _wgcRetry = 0;
                }
                else if (_wgc is null && ++_wgcRetry >= 600)
                {
                    // WGC 不可用或曾失效时限频重试；间隔拉大避免每帧都重建会话。
                    _wgcRetry = 0; _wgc = WindowsWgcCapture.TryCreate(nint.Parse(monitorId), width, height); _wgcWidth = width; _wgcHeight = height;
                }
                if (_wgc is { Alive: true } && (includeCursor || _wgc.CursorDisabled))
                {
                    var got = _wgc.TryCapture(capture.Bgra, width, height, onlyNew ? 0 : 8, onlyNew);
                    if (!_wgc.Alive) { _wgc.Dispose(); _wgc = null; _wgcRetry = 0; }
                    else if (got) { duplicated = true; drawCursor = true; _activeBackend = "Windows Graphics Capture"; }
                    else if (_wgc.HasFrame)
                    {
                        if (onlyNew)
                        {
                            if (!includeCursor) { capture.Dispose(); return null; }
                            // WGC 关闭了内嵌光标：纯鼠标移动不触发新帧，用最近画面叠加光标即可低延迟跟手。
                            var ci = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                            var moved = GetCursorInfo(ref ci) && (ci.X != _lastWgcCursorX || ci.Y != _lastWgcCursorY || ci.Cursor != _lastWgcCursorHandle);
                            if (!moved) { capture.Dispose(); return null; }
                        }
                        _wgc.CopyLast(capture.Bgra); duplicated = true; drawCursor = true; _activeBackend = "Windows Graphics Capture";
                    }
                    // 首帧预热期内不空等，落到 DXGI 让首屏尽快可见。
                }
                // DXGI 可能已把光标写进图像；独立模式只使用已确认关闭光标的 WGC 或 GDI。
                if (!duplicated && includeCursor)
                {
                    if (_dxgiMonitor != monitorId)
                    {
                        _dxgi?.Dispose(); _dxgi = WindowsDxgiCapture.TryCreate(nint.Parse(monitorId)); _dxgiMonitor = monitorId; _dxgiRetry = 0;
                    }
                    else if (_dxgi is null && ++_dxgiRetry >= 300)
                    {
                        // RDP 会话下 Desktop Duplication 不可用，回到控制台会话后周期性重试。
                        _dxgiRetry = 0; _dxgi = WindowsDxgiCapture.TryCreate(nint.Parse(monitorId));
                    }
                    if (_dxgi is not null) duplicated = _dxgi.Capture(capture.Bgra, width, height, out drawCursor, onlyNew ? 4 : 0, onlyNew);
                    // DXGI 会话存在且明确无新帧时跳过；WGC 预热期或 force 全量帧绝不因 DXGI 空返回漏帧。
                    if (!duplicated && onlyNew && _dxgi is not null && _wgc is null) { capture.Dispose(); return null; }
                    if (!duplicated && onlyNew && _wgc is { Alive: true, HasFrame: false }) { capture.Dispose(); return null; }
                    if (duplicated) _activeBackend = "DXGI Desktop Duplication";
                }
#endif
                if (!duplicated)
                {
                    _activeBackend = "GDI DIBSection";
                    EnsureCapture(width, height);
                    if (!BitBlt(_memory, 0, 0, width, height, _screen, rect.Left, rect.Top, 0x40cc0020)) throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                var cursor = new CursorInfo { Size = Marshal.SizeOf<CursorInfo>() };
                if (includeCursor && (!duplicated || drawCursor) && GetCursorInfo(ref cursor) && (cursor.Flags & 1) != 0)
                {
                    var icon = new IconInfo();
                    if (GetIconInfo(cursor.Cursor, out icon))
                    {
                        try
                        {
                            if (duplicated) DrawCursorPatch(capture.Bgra, width, height, rect, cursor, icon);
                            else DrawIconEx(_memory, cursor.X - rect.Left - (int)icon.XHotspot, cursor.Y - rect.Top - (int)icon.YHotspot, cursor.Cursor, 0, 0, 0, 0, 3);
                        }
                        finally { if (icon.Mask != 0) DeleteObject(icon.Mask); if (icon.Color != 0) DeleteObject(icon.Color); }
                    }
                }
                GdiFlush();
#if TALOS_WINDOWS_PLATFORM
                if (duplicated && _wgc is not null) { _lastWgcCursorX = cursor.X; _lastWgcCursorY = cursor.Y; _lastWgcCursorHandle = cursor.Cursor; }
#endif
                if (!duplicated)
                {
                    EnsureCapture(width, height);
                    for (var y = 0; y < height; y++) Marshal.Copy(_bits + y * width * 4, capture.Bgra, y * width * 4, width * 4);
                }
                TalosFrames.NormalizePixels(capture.Bgra);
                return capture;
            }
            catch { capture.Dispose(); ResetCapture(); throw; }
    }

    private static readonly nint PerMonitorV2Context = -4;
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint dpiContext);
    // 临时把当前线程切到 PerMonitorV2：GetMonitorInfo/GetCursorInfo/SetCursorPos/BitBlt 全部统一物理像素，退出即恢复原上下文。
    private static nint EnterPhysicalPixels()
    {
        try { return SetThreadDpiAwarenessContext(PerMonitorV2Context); }
        catch (EntryPointNotFoundException) { return 0; }
    }
    private static void LeavePhysicalPixels(nint previous)
    {
        if (previous == 0) return;
        try { SetThreadDpiAwarenessContext(previous); } catch (EntryPointNotFoundException) { }
    }

    // 只在 256×256 小 DIB 上合成光标再贴回对应屏幕矩形，彻底省掉 4K 全屏两次 33MB 往返拷贝。
    private unsafe void DrawCursorPatch(byte[] bgra, int width, int height, Rect rect, CursorInfo cursor, IconInfo icon)
    {
        if (_cursorDc == 0)
        {
            _screen = _screen != 0 ? _screen : GetDC(0);
            _cursorDc = CreateCompatibleDC(_screen);
            var info = new BitmapInfo { Size = 40, Width = CursorPatchSize, Height = -CursorPatchSize, Planes = 1, BitCount = 32 };
            _cursorBitmap = CreateDIBSection(_screen, ref info, 0, out _cursorBits, 0, 0);
            if (_cursorDc == 0 || _cursorBitmap == 0 || _cursorBits == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            _cursorPrevious = SelectObject(_cursorDc, _cursorBitmap);
        }
        var iconX = cursor.X - rect.Left - (int)icon.XHotspot;
        var iconY = cursor.Y - rect.Top - (int)icon.YHotspot;
        var pw = Math.Min(CursorPatchSize, width); var ph = Math.Min(CursorPatchSize, height);
        var left = Math.Clamp(iconX, 0, Math.Max(0, width - pw));
        var top = Math.Clamp(iconY, 0, Math.Max(0, height - ph));
        var stride = pw * 4;
        fixed (byte* source = bgra)
            for (var y = 0; y < ph; y++)
                Buffer.MemoryCopy(source + (long)(top + y) * width * 4 + left * 4,
                    (byte*)_cursorBits + (long)y * stride, stride, stride);
        if (!DrawIconEx(_cursorDc, iconX - left, iconY - top, cursor.Cursor, 0, 0, 0, 0, 3))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        GdiFlush();
        fixed (byte* target = bgra)
            for (var y = 0; y < ph; y++)
                Buffer.MemoryCopy((byte*)_cursorBits + (long)y * stride,
                    target + (long)(top + y) * width * 4 + left * 4, stride, stride);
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
        if (_cursorPrevious != 0 && _cursorPrevious != -1) SelectObject(_cursorDc, _cursorPrevious);
        if (_cursorBitmap != 0) DeleteObject(_cursorBitmap);
        if (_cursorDc != 0) DeleteDC(_cursorDc);
        _cursorDc = _cursorBitmap = _cursorPrevious = _cursorBits = 0;
#if TALOS_WINDOWS_PLATFORM
        _dxgi?.Dispose(); _dxgi = null; _dxgiMonitor = null; _dxgiRetry = 0;
        _wgc?.Dispose(); _wgc = null; _wgcMonitor = null; _wgcWidth = _wgcHeight = 0; _wgcRetry = 0;
#endif
    }
    private static long _lastReattachTick = -60_000;
    private static long _lastUnprivilegedLogTick = -60_000;
    /// <summary>
    /// RDP 正常关闭窗口后 Windows 会把会话置为「已断开」并切到 Winlogon 锁屏，导致自研协议无画面。
    /// 仅对处于已断开状态(WTSDisconnected=4)的会话，在进程已提升权限时调用系统自带 tscon 把会话交回物理控制台（实测切回后解锁 Default 桌面），
    /// 绝不触碰活动会话的手动锁屏与 UAC 安全桌面；仍由 EnsureDesktop 保证切回 Default 后才捕屏。
    /// 非提升进程直接 tscon 必报错误 5；这里改走预授权 S4U 任务（schtasks /Run）切回控制台，全程不弹 UAC，
    /// 仅在预授权任务尚未注册时保活退避等待桌面可用（不在捕获路径弹安全桌面 UAC）。
    /// </summary>
    private static void TryReattachDisconnectedSession()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastReattachTick) < 10_000) return;
        try
        {
            var sessionId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
            if (!WTSQuerySessionInformation(0, sessionId, 8, out var buffer, out var bytes)) return; // 8 = WTSConnectState
            int state;
            try { state = bytes >= 4 ? Marshal.ReadInt32(buffer) : -1; }
            finally { if (buffer != 0) WTSFreeMemory(buffer); }
            if (state != 4) return; // 4 = WTSDisconnected
            Interlocked.Exchange(ref _lastReattachTick, now);
            if (!IsProcessElevated())
            {
                if (TalosSessionReattach.TryRunScheduledReattach())
                {
                    if (now - Interlocked.Read(ref _lastUnprivilegedLogTick) >= 60_000)
                    {
                        Interlocked.Exchange(ref _lastUnprivilegedLogTick, now);
                        AppLog.Write("TalosLink 会话已断开，已通过预授权任务请求切回控制台");
                    }
                }
                else if (now - Interlocked.Read(ref _lastUnprivilegedLogTick) >= 60_000)
                {
                    Interlocked.Exchange(ref _lastUnprivilegedLogTick, now);
                    AppLog.Write("TalosLink 会话已断开且进程未提升权限，保持连接等待桌面解锁（tscon 需管理员权限）");
                }
                return;
            }
            _ = TalosSessionReattach.EnsureTaskRegisteredAsync(false); // 提权运行时顺手补齐预授权任务，后续普通权限运行也能自动切回
            if (TalosSessionReattach.RunTscon(sessionId, out var exitCode))
                AppLog.Write($"TalosLink 检测到 RDP 会话已断开，执行 tscon 切回控制台（exit={exitCode}）");
            else
                AppLog.Write($"TalosLink tscon 切回控制台未完成（exit={exitCode}）");
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException or PlatformNotSupportedException)
        { AppLog.Write("TalosLink tscon 切回控制台失败：" + ex.Message); }
    }

    public Task EnsureSessionRecoveryAsync(bool allowPrompt) => TalosSessionReattach.EnsureTaskRegisteredAsync(allowPrompt);

    private static bool IsProcessElevated() => TalosSessionReattach.IsProcessElevated();

    private static void Send(Input input)
    {
        if (SendInput(1, [input], Marshal.SizeOf<Input>()) != 1) throw new Win32Exception(Marshal.GetLastWin32Error(), "键鼠输入被系统拒绝");
    }
    private static void SendScan(ushort scan, uint flags, bool down) => Send(new Input
    { Type = 1, Data = new InputUnion { Keyboard = new KeyboardInput { Scan = scan, Flags = flags | (down ? 0u : 2u) } } });
    public void Key(bool down, int keysym)
    {
        lock (_inputGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!down && !_keys.ContainsKey(keysym)) return;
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
        lock (_inputGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureDesktop();
            foreach (var c in text) { SendScan(c, 4, true); SendScan(c, 4, false); }
        }
    }
    public void Pointer(int x, int y, int buttons)
    {
        lock (_inputGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            EnsureDesktop();
            var origin = Volatile.Read(ref _pointerOrigin);
            var prevDpi = EnterPhysicalPixels();
            try
            {
                if (!SetCursorPos(origin.X + x, origin.Y + y)) throw new Win32Exception(Marshal.GetLastWin32Error());
            }
            finally { LeavePhysicalPixels(prevDpi); }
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
        lock (_inputGate) { ObjectDisposedException.ThrowIf(_disposed, this); EnsureDesktop(); Send(new Input { Data = new InputUnion { Mouse = new MouseInput { Flags = horizontal ? 0x1000u : 0x800u, MouseData = unchecked((uint)delta) } } }); }
    }
    public void ReleaseAll()
    {
        lock (_inputGate)
        {
            if (_disposed) { _keys.Clear(); _buttons = 0; return; }
            // 仍清空账本；安全桌面切换时不能向另一桌面注入任何事件。
            try { EnsureDesktop(); foreach (var held in _keys.Values) SendScan(held.Scan, held.Flags, false); ChangeButtons(0); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { }
            finally { _keys.Clear(); _buttons = 0; }
        }
    }
    public void Dispose()
    {
        lock (_gate)
        {
            lock (_inputGate)
            {
                if (_disposed) return;
                ReleaseAll(); _disposed = true;
            }
            ResetCapture(); _captures.Dispose();
        }
    }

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
    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSQuerySessionInformation(nint server, int sessionId, int infoClass, out nint buffer, out int bytesReturned);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public int Size; public Rect Monitor; public Rect Work; public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 4)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint DisplayOrientation, DisplayFixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public ushort LogPixels;
        public uint BitsPerPel, PelsWidth, PelsHeight, DisplayFlags, DisplayFrequency;
        public int ICMMethod, ICMIntent, MediaType, DitherType;
        public uint Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MonitorInfoEx info);
    [DllImport("user32.dll", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DevMode devMode);
}
