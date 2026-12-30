using System.Numerics;
using System.Text;
using System.Runtime.InteropServices;
using TalosDesk.TalosLink;
using TalosDesk.Remote;

namespace TalosDesk.PlatformSupport;

/// <summary>X11 捕屏及 XTest 输入。Wayland 和无法核验锁屏状态的会话显式拒绝共享。</summary>
internal sealed class LinuxTalosDesktop : ITalosDesktop, ITalosCursorSource
{
    private readonly object _gate = new();
    private nint _display, _bus;
    private readonly string _sessionPath;
    private readonly nuint _root;
    private readonly Dictionary<string, (int X, int Y, int W, int H)> _monitors = [];
    private readonly Dictionary<int, uint> _held = [];
    private (int X, int Y, int W, int H) _selected;
    private int _buttons;
    private int _spare, _mapWidth;
    private nuint[]? _originalMap;
    private readonly TalosCapturePool _captures = new();
    private X11SharedCapture? _shared;
    private (int W, int H) _captureSize;
    private byte[] _raw = [];
    private nuint _cursorSerial;
    private RemotePointerShape? _cursorShape;
    private bool _cursorHasPixels;
    internal string CaptureBackend => _shared is null ? "XGetImage" : "MIT-SHM";
    public IReadOnlyList<TalosMonitor> Monitors { get; }
    // 仅测试探针指定嵌套 X11 显示；仍核验当前已登录会话，生产工厂不传此参数。
    internal LinuxTalosDesktop(string? isolatedDisplay = null)
    {
        if (Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") == "wayland"
            || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            throw new PlatformNotSupportedException("Wayland 暂不支持受控共享，请使用 X11 会话");
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY"))) throw new PlatformNotSupportedException("没有 X11 桌面");
        try
        {
            _display = XOpenDisplay(0);
            if (_display == 0) throw new InvalidOperationException("无法连接 X11 桌面");
            _root = XDefaultRootWindow(_display);
            if (sd_bus_open_system(out _bus) < 0) throw new InvalidOperationException("无法核验会话锁屏状态");
            // 应用可能由 user service 启动，进程本身不一定挂在 logind 图形会话下。
            // 绑定本用户的前台图形会话，不能误用 SSH 会话的 LockedHint。
            if (sd_uid_get_display(getuid(), out var session) < 0)
                throw new InvalidOperationException("当前用户没有已登录桌面会话");
            string sessionId;
            try { sessionId = Marshal.PtrToStringUTF8(session) ?? throw new InvalidOperationException("桌面会话为空"); }
            finally { free(session); }
            if (sd_session_get_type(sessionId, out var type) < 0) throw new InvalidOperationException("无法核验桌面类型");
            try
            {
                if (Marshal.PtrToStringUTF8(type) != "x11") throw new PlatformNotSupportedException("Wayland 暂不支持受控共享，请使用 X11 会话");
            }
            finally { free(type); }
            if (sd_session_get_display(sessionId, out var displayName) < 0) throw new InvalidOperationException("无法核验 X11 显示地址");
            try
            {
                var actual = Marshal.PtrToStringUTF8(displayName);
                var requested = Environment.GetEnvironmentVariable("DISPLAY");
                if (NormalizeDisplay(actual) != NormalizeDisplay(requested)) throw new InvalidOperationException("X11 显示地址与已登录会话不符");
            }
            finally { free(displayName); }
            if (sd_bus_call_method(_bus, "org.freedesktop.login1", "/org/freedesktop/login1", "org.freedesktop.login1.Manager",
                "GetSession", 0, out var reply, "s", sessionId) < 0)
                throw new InvalidOperationException("无法取得已登录桌面会话");
            try
            {
                if (sd_bus_message_read(reply, "o", out var path) < 0) throw new InvalidOperationException("无法取得桌面会话");
                _sessionPath = Marshal.PtrToStringUTF8(path) ?? throw new InvalidOperationException("桌面会话路径为空");
            }
            finally { sd_bus_message_unref(reply); }
            EnsureUnlocked();
            if (isolatedDisplay is not null)
            {
                XCloseDisplay(_display); _display = XOpenNamedDisplay(isolatedDisplay);
                if (_display == 0) throw new InvalidOperationException("无法连接隔离 X11 显示");
                _root = XDefaultRootWindow(_display);
            }
            var monitors = new List<TalosMonitor>();
            var native = XRRGetMonitors(_display, _root, true, out var count);
            try
            {
                if (count is > 0 and <= 64 && native != 0)
                    for (var i = 0; i < count; i++)
                    {
                        var m = Marshal.PtrToStructure<MonitorInfo>(native + i * Marshal.SizeOf<MonitorInfo>());
                        var id = m.Name.ToString(); _monitors[id] = (m.X, m.Y, m.Width, m.Height);
                        monitors.Add(new(id, $"显示器 {i + 1} · {m.Width}×{m.Height}", m.Width, m.Height));
                    }
            }
            finally { if (native != 0) XRRFreeMonitors(native); }
            if (monitors.Count == 0)
            {
                var width = XDisplayWidth(_display, XDefaultScreen(_display)); var height = XDisplayHeight(_display, XDefaultScreen(_display));
                _monitors["root"] = (0, 0, width, height); monitors.Add(new("root", $"显示器 · {width}×{height}", width, height));
            }
            if (!XTestQueryExtension(_display, out _, out _, out _, out _)) throw new PlatformNotSupportedException("X11 未启用 XTest 扩展");
            Monitors = monitors; _selected = _monitors[monitors[0].Id];
        }
        catch { if (_display != 0) XCloseDisplay(_display); if (_bus != 0) sd_bus_unref(_bus); _display = _bus = 0; throw; }
    }
    private static string? NormalizeDisplay(string? display) => display?.EndsWith(".0", StringComparison.Ordinal) == true ? display[..^2] : display;
    private void EnsureUnlocked()
    {
        ObjectDisposedException.ThrowIf(_display == 0, this);
        if (sd_bus_get_property_trivial(_bus, "org.freedesktop.login1", _sessionPath, "org.freedesktop.login1.Session", "LockedHint", 0, (byte)'b', out var locked) < 0)
            throw new InvalidOperationException("无法核验锁屏状态，共享已停止");
        if (locked != 0) throw new InvalidOperationException("锁屏桌面不能共享");
        if (sd_bus_get_property_trivial(_bus, "org.freedesktop.login1", _sessionPath, "org.freedesktop.login1.Session", "Active", 0, (byte)'b', out var active) < 0 || active == 0)
            throw new InvalidOperationException("桌面会话未激活，共享已停止");
    }
    public TalosCapture Capture(string monitorId) => CaptureCore(monitorId, includeCursor: true);
    public TalosCapture CaptureWithoutCursor(string monitorId, bool onlyNew) => CaptureCore(monitorId, includeCursor: false);
    private TalosCapture CaptureCore(string monitorId, bool includeCursor)
    {
        lock (_gate)
        {
            EnsureUnlocked();
            if (!_monitors.TryGetValue(monitorId, out var m)) throw new InvalidOperationException("显示器不存在");
            _selected = m;
            if (m.W < 1 || m.H < 1 || (long)m.W * m.H > TalosFrames.MaxPixels) throw new InvalidOperationException("显示器尺寸超出捕获限制");
            if (_captureSize != (m.W, m.H))
            {
                _shared?.Dispose(); _shared = X11SharedCapture.TryCreate(_display, m.W, m.H);
                _captureSize = (m.W, m.H);
            }
            if (_shared is not null && !_shared.Capture(_root, m.X, m.Y))
            { _shared.Dispose(); _shared = null; }
            var shared = _shared is not null;
            var image = _shared?.Image ?? XGetImage(_display, _root, m.X, m.Y, (uint)m.W, (uint)m.H, nuint.MaxValue, 2);
            if (image == 0) throw new InvalidOperationException("X11 捕屏失败");
            var capture = _captures.Rent(m.W, m.H);
            try
            {
                var info = Marshal.PtrToStructure<ImageInfo>(image);
                if (info.BitsPerPixel is not (24 or 32) || info.BytesPerLine < m.W * (info.BitsPerPixel / 8)
                    || info.BytesPerLine > m.W * 8) throw new InvalidOperationException("X11 像素格式不支持");
                var pixels = capture.Bgra;
                if (BitConverter.IsLittleEndian && info.ByteOrder == 0 && info.BitsPerPixel == 32
                    && info.RedMask == 0xff0000 && info.GreenMask == 0xff00 && info.BlueMask == 0xff)
                {
                    for (var y = 0; y < m.H; y++) Marshal.Copy(info.Data + y * info.BytesPerLine, pixels, y * m.W * 4, m.W * 4);
                    TalosFrames.NormalizePixels(pixels);
                }
                else
                {
                    var length = checked(info.BytesPerLine * m.H);
                    if (_raw.Length != length) _raw = new byte[length];
                    Marshal.Copy(info.Data, _raw, 0, length);
                    var bytes = info.BitsPerPixel / 8;
                    for (var y = 0; y < m.H; y++)
                        for (var x = 0; x < m.W; x++)
                        {
                            var at = y * info.BytesPerLine + x * bytes; uint value = 0;
                            for (var c = 0; c < bytes; c++) value |= (uint)_raw[at + c] << ((info.ByteOrder == 0 ? c : bytes - 1 - c) * 8);
                            var target = (y * m.W + x) * 4;
                            pixels[target] = Channel(value, info.BlueMask); pixels[target + 1] = Channel(value, info.GreenMask);
                            pixels[target + 2] = Channel(value, info.RedMask); pixels[target + 3] = 255;
                        }
                }
                if (includeCursor) BurnCursor(pixels, m);
                EnsureUnlocked();
                return capture;
            }
            catch { capture.Dispose(); throw; }
            finally { if (!shared) XDestroyImage(image); }
        }
    }
    public TalosCursorSnapshot? CaptureCursor(string monitorId)
    {
        // Xlib 与 logind 连接延续原来的串行访问，绝不从另一会话采样。
        lock (_gate)
        {
            EnsureUnlocked();
            if (!_monitors.TryGetValue(monitorId, out var m)) return null;
            var pointer = XFixesGetCursorImage(_display);
            if (pointer == 0) return null;
            try
            {
                var cursor = Marshal.PtrToStructure<CursorInfo>(pointer);
                var x = cursor.X - m.X; var y = cursor.Y - m.Y;
                var outside = x < 0 || y < 0 || x >= m.W || y >= m.H;
                if (cursor.Pixels == 0 || cursor.Width is < 1 or > 256 || cursor.Height is < 1 or > 256 || cursor.XHot >= cursor.Width || cursor.YHot >= cursor.Height)
                    return new(0, 0, m.W, m.H, false, null);
                if (!outside && (_cursorShape is null || _cursorSerial != cursor.Serial))
                {
                    var pixels = new byte[cursor.Width * cursor.Height * 4];
                    _cursorHasPixels = false;
                    for (var i = 0; i < pixels.Length / 4; i++)
                    {
                        var color = unchecked((uint)Marshal.ReadInt64(cursor.Pixels, i * 8));
                        var alpha = (int)(color >> 24); pixels[i * 4 + 3] = (byte)alpha;
                        if (alpha == 0) continue;
                        _cursorHasPixels = true;
                        for (var c = 0; c < 3; c++) pixels[i * 4 + c] = (byte)Math.Min(255, ((color >> (c * 8)) & 255) * 255 / alpha);
                    }
                    _cursorShape = new(pixels, cursor.Width, cursor.Height, cursor.XHot, cursor.YHot);
                    _cursorSerial = cursor.Serial;
                }
                EnsureUnlocked();
                return new(Math.Clamp(x, 0, m.W - 1), Math.Clamp(y, 0, m.H - 1), m.W, m.H, outside || _cursorHasPixels, _cursorShape, outside);
            }
            finally { XFree(pointer); }
        }
    }

    private static byte Channel(uint value, nuint mask)
    {
        if (mask == 0) return 0;
        var shift = BitOperations.TrailingZeroCount((ulong)mask); var maximum = (ulong)mask >> shift;
        return (byte)(((value & (ulong)mask) >> shift) * 255 / maximum);
    }
    private void BurnCursor(byte[] pixels, (int X, int Y, int W, int H) m)
    {
        var pointer = XFixesGetCursorImage(_display);
        if (pointer == 0) return;
        try
        {
            var cursor = Marshal.PtrToStructure<CursorInfo>(pointer);
            if ((long)cursor.Width * cursor.Height > 65536) return;
            for (var y = 0; y < cursor.Height; y++)
                for (var x = 0; x < cursor.Width; x++)
                {
                    var dx = cursor.X - cursor.XHot - m.X + x; var dy = cursor.Y - cursor.YHot - m.Y + y;
                    if (dx < 0 || dy < 0 || dx >= m.W || dy >= m.H) continue;
                    var color = unchecked((uint)Marshal.ReadInt64(cursor.Pixels, (y * cursor.Width + x) * 8)); var alpha = color >> 24;
                    var at = (dy * m.W + dx) * 4;
                    for (var c = 0; c < 3; c++) pixels[at + c] = (byte)Math.Min(255, ((color >> (c * 8)) & 255) + pixels[at + c] * (255 - alpha) / 255);
                }
        }
        finally { XFree(pointer); }
    }
    public void Key(bool down, int keysym)
    {
        lock (_gate)
        {
            EnsureUnlocked();
            if (_held.TryGetValue(keysym, out var held)) { FakeKey(held, down); if (!down) _held.Remove(keysym); return; }
            if (!down) return;
            if (_held.Count >= 256) throw new InvalidOperationException("按键数超出限制");
            var code = XKeysymToKeycode(_display, unchecked((nuint)keysym));
            if (code == 0)
            {
                var rune = (keysym & 0xff000000) == 0x01000000 ? keysym & 0xffffff : keysym;
                if (System.Text.Rune.IsValid(rune) && (rune < 0xff00 || rune > 0xffff)) Text(char.ConvertFromUtf32(rune));
                return;
            }
            FakeKey(code, true); _held[keysym] = code;
        }
    }
    private void FakeKey(uint code, bool down)
    { if (!XTestFakeKeyEvent(_display, code, down, 0)) throw new InvalidOperationException("X11 输入失败"); XSync(_display, false); }
    public void Text(string text)
    {
        lock (_gate)
        {
            EnsureUnlocked();
            foreach (var rune in text.EnumerateRunes())
            {
                EnsureUnlocked();
                var symbol = rune.Value <= 255 ? (nuint)rune.Value : (nuint)(0x01000000 | rune.Value);
                var code = XKeysymToKeycode(_display, symbol);
                if (code == 0)
                {
                    if (_originalMap is null)
                    {
                        XDisplayKeycodes(_display, out var min, out var max);
                        // 只使用原本完全空闲的键码，不改动用户已有按键布局。
                        for (var spare = max; spare >= min; spare--)
                        {
                            var map = XGetKeyboardMapping(_display, (byte)spare, 1, out var width);
                            try
                            {
                                if (map == 0 || width is < 1 or > 64) continue;
                                var entries = Enumerable.Range(0, width).Select(i => (nuint)Marshal.ReadInt64(map, i * 8)).ToArray();
                                if (entries.Any(v => v != 0)) continue;
                                _spare = spare; _mapWidth = width; _originalMap = entries; break;
                            }
                            finally { if (map != 0) XFree(map); }
                        }
                        if (_originalMap is null) throw new InvalidOperationException("没有可用于 Unicode 输入的空闲 X11 键码");
                    }
                    var symbols = new nuint[_mapWidth]; Array.Fill(symbols, symbol);
                    XChangeKeyboardMapping(_display, _spare, _mapWidth, symbols, 1); XSync(_display, false); code = (byte)_spare;
                }
                FakeKey(code, true); FakeKey(code, false);
                // 等目标处理 MappingNotify/KeyPress，映射保留到下一个字符或会话结束。
                Thread.Sleep(5);
            }
        }
    }
    public void Pointer(int x, int y, int buttons)
    {
        lock (_gate)
        {
            EnsureUnlocked();
            XTestFakeMotionEvent(_display, -1, _selected.X + x, _selected.Y + y, 0);
            ChangeButtons(buttons); XSync(_display, false);
        }
    }
    private void ChangeButtons(int buttons)
    {
        for (var i = 0; i < 3; i++) if (((_buttons ^ buttons) & (1 << i)) != 0) XTestFakeButtonEvent(_display, (uint)i + 1, (buttons & (1 << i)) != 0, 0);
        _buttons = buttons;
    }
    public void Wheel(int delta, bool horizontal)
    {
        lock (_gate)
        {
            EnsureUnlocked(); var button = horizontal ? delta > 0 ? 7u : 6u : delta > 0 ? 4u : 5u;
            for (var i = 0; i < Math.Max(1, Math.Abs(delta) / 120); i++) { XTestFakeButtonEvent(_display, button, true, 0); XTestFakeButtonEvent(_display, button, false, 0); }
            XSync(_display, false);
        }
    }
    public void ReleaseAll()
    {
        lock (_gate)
        {
            if (_display == 0) return;
            try { EnsureUnlocked(); foreach (var code in _held.Values) FakeKey(code, false); ChangeButtons(0); }
            catch (InvalidOperationException) { }
            finally
            {
                _held.Clear(); _buttons = 0;
                if (_originalMap is not null) { XChangeKeyboardMapping(_display, _spare, _mapWidth, _originalMap, 1); _originalMap = null; }
                XSync(_display, false);
            }
        }
    }
    public void Dispose() { lock (_gate) { if (_display == 0) return; ReleaseAll(); _shared?.Dispose(); _shared = null; _captures.Dispose(); _raw = []; XCloseDisplay(_display); sd_bus_unref(_bus); _display = _bus = 0; } }

    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo
    { public nuint Name; public int Primary, Automatic, OutputsCount, X, Y, Width, Height, WidthMm, HeightMm; public nint Outputs; }
    [StructLayout(LayoutKind.Sequential)] private struct ImageInfo
    { public int Width, Height, XOffset, Format; public nint Data; public int ByteOrder, BitmapUnit, BitmapBitOrder, BitmapPad, Depth, BytesPerLine, BitsPerPixel; public nuint RedMask, GreenMask, BlueMask; }
    [StructLayout(LayoutKind.Sequential)] private struct CursorInfo
    { public short X, Y; public ushort Width, Height, XHot, YHot; public nuint Serial; public nint Pixels; }
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6", EntryPoint = "XOpenDisplay")] private static extern nint XOpenNamedDisplay(string name);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);
    [DllImport("libX11.so.6")] private static extern nuint XDefaultRootWindow(nint display);
    [DllImport("libX11.so.6")] private static extern int XDefaultScreen(nint display);
    [DllImport("libX11.so.6")] private static extern int XDisplayWidth(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern int XDisplayHeight(nint display, int screen);
    [DllImport("libX11.so.6")] private static extern nint XGetImage(nint display, nuint drawable, int x, int y, uint width, uint height, nuint planes, int format);
    [DllImport("libX11.so.6")] private static extern int XDestroyImage(nint image);
    [DllImport("libX11.so.6")] private static extern int XFree(nint pointer);
    [DllImport("libX11.so.6")] private static extern byte XKeysymToKeycode(nint display, nuint keysym);
    [DllImport("libX11.so.6")] private static extern int XDisplayKeycodes(nint display, out int min, out int max);
    [DllImport("libX11.so.6")] private static extern nint XGetKeyboardMapping(nint display, byte first, int count, out int width);
    [DllImport("libX11.so.6")] private static extern int XChangeKeyboardMapping(nint display, int first, int width, nuint[] keysyms, int count);
    [DllImport("libX11.so.6")] private static extern int XSync(nint display, bool discard);
    [DllImport("libXrandr.so.2")] private static extern nint XRRGetMonitors(nint display, nuint window, bool active, out int count);
    [DllImport("libXrandr.so.2")] private static extern void XRRFreeMonitors(nint monitors);
    [DllImport("libXfixes.so.3")] private static extern nint XFixesGetCursorImage(nint display);
    [DllImport("libXtst.so.6")] private static extern bool XTestQueryExtension(nint display, out int eventBase, out int errorBase, out int major, out int minor);
    [DllImport("libXtst.so.6")] private static extern bool XTestFakeKeyEvent(nint display, uint keycode, bool press, nuint delay);
    [DllImport("libXtst.so.6")] private static extern bool XTestFakeButtonEvent(nint display, uint button, bool press, nuint delay);
    [DllImport("libXtst.so.6")] private static extern bool XTestFakeMotionEvent(nint display, int screen, int x, int y, nuint delay);
    [DllImport("libsystemd.so.0")] private static extern int sd_bus_open_system(out nint bus);
    [DllImport("libsystemd.so.0")] private static extern nint sd_bus_unref(nint bus);
    [DllImport("libc.so.6")] private static extern uint getuid();
    [DllImport("libc.so.6")] private static extern void free(nint memory);
    [DllImport("libsystemd.so.0")] private static extern int sd_uid_get_display(uint uid, out nint session);
    [DllImport("libsystemd.so.0")] private static extern int sd_session_get_type(string session, out nint type);
    [DllImport("libsystemd.so.0")] private static extern int sd_session_get_display(string session, out nint display);
    [DllImport("libsystemd.so.0")] private static extern int sd_bus_call_method(nint bus, string destination, string path, string iface, string member, nint error, out nint reply, string types, string session);
    [DllImport("libsystemd.so.0")] private static extern int sd_bus_message_read(nint message, string types, out nint value);
    [DllImport("libsystemd.so.0")] private static extern nint sd_bus_message_unref(nint message);
    [DllImport("libsystemd.so.0")] private static extern int sd_bus_get_property_trivial(nint bus, string destination, string path, string iface, string member, nint error, byte type, out int value);
}
