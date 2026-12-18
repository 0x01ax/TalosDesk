using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace TalosDesk.Remote;

/// <summary>
/// Linux 的 X11 键盘抓取:动态加载 libX11.so.6,在独立线程里用 XGrabKeyboard
/// 把键盘抓进本进程,逐个读出 KeyPress/KeyRelease 并换算成 keysym 交给
/// <see cref="KeyboardGrab"/> 的托管状态机 —— 对应 Windows 那边的 WH_KEYBOARD_LL。
///
/// 【为什么单独一个线程】Xlib 的连接不是线程安全的;Avalonia 自己另开了一条连接,
/// 这里所有 X11 调用(抓取/读事件/查物理键位/关闭)都只在事件线程里做,UI 线程只改
/// 一个 volatile 的「要不要抓」开关,事件线程在 4ms 轮询里落实抓取或释放。
///
/// 【闸门由 UI 线程定时评估】抓取只在「窗格可见 + 焦点在窗格 + 所在窗口是活动窗口」
/// 时成立;鼠标移出窗口不释放(键盘抓取只作用于本进程,焦点在窗格就够),
/// 用户切到别的应用(窗口失活)时释放,别把全系统键盘抢走。
///
/// 【Wayland 限制】Wayland 下只有 XWayland 的 X11 世界受 XGrabKeyboard 约束,
/// 合成器的系统快捷键(GNOME 概览/Super 等)仍可能被合成器先截走;纯 Wayland
/// 无 XWayland 时 XOpenDisplay 失败,调用方退回框架转发。
///
/// 【自动重复】尽量打开 XkbSetDetectableAutoRepeat:按住一键只有重复 KeyPress,
/// 不会混进伪 KeyRelease(否则修饰键会被误抬,普通键会反复抬起再按下)。
/// </summary>
internal static class LinuxKeyboardGrab
{
    /// <summary>托管记状态的八个修饰键 keysym(左右各四对),顺序即物理键位掩码位序。</summary>
    internal static readonly int[] ModifierKeysyms =
        [0xFFE1, 0xFFE2, 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC];

    private const int GrabModeAsync = 1;
    private const int KeyPress = 2;
    private const int KeyRelease = 3;

    // XEvent 在 64 位上是 24 个 long = 192 字节;多留余量。
    // XKeyEvent 布局:type@0, state@80, keycode@84。
    private const int XEventBufferSize = 256;
    private const int XKeyEventKeycodeOffset = 84;

    private static readonly string[] LibNames = ["libX11.so.6", "libX11.so"];

    private static readonly object InitLock = new();

    private static Thread? _thread;
    private static volatile bool _stop;
    private static volatile bool _alive;
    private static volatile bool _wantGrab;
    private static volatile bool _grabActive;
    private static volatile int _physModMask;
    private static volatile Action<int, bool>? _keyHandler;
    private static IntPtr _wantWindow;
    private static IntPtr _grabWindow;
    private static long _lastTick;
    private static string _status = "未初始化";

    /// <summary>键位事件回调(keysym, 是否抬起),在 UI 线程上调用。</summary>
    internal static Action<int, bool>? KeyHandler
    {
        get => _keyHandler;
        set => _keyHandler = value;
    }

    /// <summary>不可用时的原因(写进日志)。</summary>
    internal static string Status => _status;

    /// <summary>事件线程还活着且最近 500ms 内有心跳。</summary>
    internal static bool HookAlive =>
        _alive
        && _thread is { IsAlive: true }
        && Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastTick) < Stopwatch.Frequency / 2;

    /// <summary>当前是否真的抓着键盘(XGrabKeyboard 成功且未释放)。</summary>
    internal static bool GrabActive => _grabActive;

    /// <summary>
    /// UI 线程:请求在指定 X11 窗口上抓取或释放。事件线程下一轮轮询落实。
    /// 传 IntPtr.Zero 视为释放。
    /// </summary>
    internal static void SetGrab(bool wanted, IntPtr window)
    {
        _wantWindow = window;
        _wantGrab = wanted && window != IntPtr.Zero;
    }

    /// <summary>
    /// 启动事件线程并打开 X11 连接。返回 true = 已就绪(还没抓取,等 SetGrab)。
    /// 失败时 <see cref="Status"/> 给出原因。UI 线程调。
    /// </summary>
    internal static bool Initialize()
    {
        if (!OperatingSystem.IsLinux())
        {
            _status = "非 Linux 系统";
            return false;
        }

        lock (InitLock)
        {
            if (_alive && _thread is { IsAlive: true })
                return true;

            CleanupThreadLocked();

            _stop = false;
            _wantGrab = false;
            _grabActive = false;
            _wantWindow = IntPtr.Zero;
            _grabWindow = IntPtr.Zero;
            _physModMask = 0;
            _alive = false;
            _status = "正在连接 X11";

            var ready = new ManualResetEventSlim(false);
            var thread = new Thread(() => ThreadMain(ready))
            {
                IsBackground = true,
                Name = "TalosDesk-X11Grab",
            };
            _thread = thread;
            thread.Start();

            ready.Wait(1500);
            return _alive && _thread is { IsAlive: true };
        }
    }

    /// <summary>停止事件线程并关闭 X11 连接。UI 线程调。</summary>
    internal static void Shutdown()
    {
        lock (InitLock)
        {
            CleanupThreadLocked();
        }
    }

    private static void CleanupThreadLocked()
    {
        _wantGrab = false;
        _stop = true;
        var thread = _thread;
        _thread = null;
        if (thread is not null && thread.IsAlive && !ReferenceEquals(thread, Thread.CurrentThread))
            thread.Join(1000);

        _alive = false;
        _grabActive = false;
        _wantWindow = IntPtr.Zero;
        _grabWindow = IntPtr.Zero;
        _physModMask = 0;
        _status = "已关闭";
    }

    private static void ThreadMain(ManualResetEventSlim ready)
    {
        X11Api? api = null;
        var display = IntPtr.Zero;
        var root = IntPtr.Zero;
        var eventBuf = IntPtr.Zero;
        var keymapBuf = IntPtr.Zero;

        try
        {
            if (!X11Api.TryLoad(out var loaded, out var error) || loaded is null)
            {
                _status = error;
                return;
            }

            display = loaded.OpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
            {
                _status = "XOpenDisplay 失败(没有 DISPLAY 或连不上 X11/XWayland)";
                return;
            }

            api = loaded;
            root = loaded.DefaultRootWindow(display);
            if (root == IntPtr.Zero)
            {
                _status = "XDefaultRootWindow 失败";
                return;
            }

            // 自动重复去伪 KeyRelease;缺这个导出不影响基本功能,只影响长按修饰键的观感。
            loaded.SetDetectableAutoRepeat?.Invoke(display, 1, IntPtr.Zero);

            var modKeycodes = new byte[ModifierKeysyms.Length];
            if (loaded.KeysymToKeycode is not null)
            {
                for (var i = 0; i < ModifierKeysyms.Length; i++)
                    modKeycodes[i] = loaded.KeysymToKeycode(display, (UIntPtr)(ulong)ModifierKeysyms[i]);
            }

            eventBuf = Marshal.AllocHGlobal(XEventBufferSize);
            keymapBuf = Marshal.AllocHGlobal(32);

            Interlocked.Exchange(ref _lastTick, Stopwatch.GetTimestamp());
            _status = "ok";
            _alive = true;
            ready.Set();

            while (!_stop)
            {
                var wantWindow = _wantWindow;
                var wantGrab = _wantGrab && wantWindow != IntPtr.Zero;
                var needRegrab = wantGrab && _grabActive && _grabWindow != wantWindow;
                if (needRegrab)
                {
                    loaded.UngrabKeyboard(display, UIntPtr.Zero);
                    _grabActive = false;
                    _grabWindow = IntPtr.Zero;
                }

                if (wantGrab != _grabActive)
                {
                    if (wantGrab)
                    {
                        // 抓在目标窗口上(不用根窗口):抓取与焦点同窗时不会给应用窗口
                        // 带来 FocusOut/FocusIn,也不会错过窗口里的键。
                        // owner_events=False / GrabModeAsync / GrabModeAsync / CurrentTime。
                        var rc = loaded.GrabKeyboard(display, wantWindow, 0, GrabModeAsync, GrabModeAsync, UIntPtr.Zero);
                        if (rc == 0)
                        {
                            _grabActive = true;
                            _grabWindow = wantWindow;
                            if (loaded.QueryKeymap is not null)
                                RefreshKeymap(loaded, display, keymapBuf, modKeycodes);
                        }
                    }
                    else
                    {
                        loaded.UngrabKeyboard(display, UIntPtr.Zero);
                        _grabActive = false;
                        _grabWindow = IntPtr.Zero;
                        _physModMask = 0;
                    }
                }

                var guard = 0;
                while (!_stop && guard++ < 256 && loaded.Pending(display) > 0)
                {
                    loaded.NextEvent(display, eventBuf);
                    var type = Marshal.ReadInt32(eventBuf, 0);
                    if (type is not (KeyPress or KeyRelease))
                        continue;

                    var keycode = (byte)Marshal.ReadInt32(eventBuf, XKeyEventKeycodeOffset);
                    var keysym = loaded.KeycodeToKeysym(display, keycode);
                    if (keysym == 0)
                        continue;

                    var handler = _keyHandler;
                    if (handler is null)
                        continue;

                    var up = type == KeyRelease;
                    Dispatcher.UIThread.Post(() => handler(keysym, up));
                }

                // 物理键位快照:给状态机对账(ResyncModifiers / Held)用,抓着或没抓着都能查。
                if (loaded.QueryKeymap is not null)
                    RefreshKeymap(loaded, display, keymapBuf, modKeycodes);

                Interlocked.Exchange(ref _lastTick, Stopwatch.GetTimestamp());
                Thread.Sleep(4);
            }
        }
        catch (Exception ex)
        {
            _status = "X11 抓取线程异常: " + ex.Message;
        }
        finally
        {
            if (display != IntPtr.Zero && api is not null)
            {
                try
                {
                    if (_grabActive)
                        api.UngrabKeyboard(display, UIntPtr.Zero);
                    api.CloseDisplay(display);
                }
                catch
                {
                    // 退出阶段不再抛出
                }
            }

            if (eventBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(eventBuf);
            if (keymapBuf != IntPtr.Zero)
                Marshal.FreeHGlobal(keymapBuf);

            _grabActive = false;
            _grabWindow = IntPtr.Zero;
            _alive = false;
            _physModMask = 0;
            ready.Set();
        }
    }

    private static void RefreshKeymap(X11Api api, IntPtr display, IntPtr keymapBuf, byte[] modKeycodes)
    {
        if (api.QueryKeymap is null || api.QueryKeymap(display, keymapBuf) == 0)
            return;

        var mask = 0;
        for (var i = 0; i < modKeycodes.Length; i++)
        {
            var kc = modKeycodes[i];
            if (kc == 0)
                continue;
            var b = Marshal.ReadByte(keymapBuf, kc >> 3);
            if ((b & (1 << (kc & 7))) != 0)
                mask |= 1 << i;
        }

        _physModMask = mask;
    }

    /// <summary>这个修饰键 keysym 此刻物理上是否按着(查最近一次 XQueryKeymap 快照)。</summary>
    internal static bool IsKeysymPhysicallyDown(int keysym)
    {
        // Meta(Win 键)按 Super 查;ISO_Level3_Shift(AltGr)按右 Alt 查。
        keysym = keysym switch
        {
            0xFFE7 => 0xFFEB,
            0xFFE8 => 0xFFEC,
            0xFE03 => 0xFFEA,
            _ => keysym,
        };
        var idx = Array.IndexOf(ModifierKeysyms, keysym);
        if (idx < 0)
            return false;
        return (_physModMask & (1 << idx)) != 0;
    }

    // ---- Xlib 动态加载 ----

    private static T? GetExport<T>(IntPtr lib, string name) where T : Delegate =>
        NativeLibrary.TryGetExport(lib, name, out var address)
            ? Marshal.GetDelegateForFunctionPointer<T>(address)
            : null;

    private sealed class X11Api
    {
        public required XOpenDisplayFn OpenDisplay { get; init; }
        public required XCloseDisplayFn CloseDisplay { get; init; }
        public required XDefaultRootWindowFn DefaultRootWindow { get; init; }
        public required XGrabKeyboardFn GrabKeyboard { get; init; }
        public required XUngrabKeyboardFn UngrabKeyboard { get; init; }
        public required XPendingFn Pending { get; init; }
        public required XNextEventFn NextEvent { get; init; }
        public XkbKeycodeToKeysymFn? KeycodeToKeysymXkb { get; init; }
        public XKeycodeToKeysymFn? KeycodeToKeysymLegacy { get; init; }
        public XkbSetDetectableAutoRepeatFn? SetDetectableAutoRepeat { get; init; }
        public XKeysymToKeycodeFn? KeysymToKeycode { get; init; }
        public XQueryKeymapFn? QueryKeymap { get; init; }

        public int KeycodeToKeysym(IntPtr display, byte keycode)
        {
            if (KeycodeToKeysymXkb is not null)
                return (int)(ulong)KeycodeToKeysymXkb(display, keycode, 0, 0);
            return KeycodeToKeysymLegacy is not null
                ? (int)(ulong)KeycodeToKeysymLegacy(display, keycode, 0)
                : 0;
        }

        public static bool TryLoad(out X11Api? api, out string error)
        {
            api = null;
            error = "";

            var lib = IntPtr.Zero;
            foreach (var name in LibNames)
            {
                if (NativeLibrary.TryLoad(name, out lib))
                    break;
                lib = IntPtr.Zero;
            }

            if (lib == IntPtr.Zero)
            {
                error = "找不到 libX11.so.6";
                return false;
            }

            var open = GetExport<XOpenDisplayFn>(lib, "XOpenDisplay");
            var close = GetExport<XCloseDisplayFn>(lib, "XCloseDisplay");
            var root = GetExport<XDefaultRootWindowFn>(lib, "XDefaultRootWindow");
            var grab = GetExport<XGrabKeyboardFn>(lib, "XGrabKeyboard");
            var ungrab = GetExport<XUngrabKeyboardFn>(lib, "XUngrabKeyboard");
            var pending = GetExport<XPendingFn>(lib, "XPending");
            var nextEvent = GetExport<XNextEventFn>(lib, "XNextEvent");

            if (open is null || close is null || root is null
                || grab is null || ungrab is null || pending is null || nextEvent is null)
            {
                error = "libX11 缺少所需的 X11 导出函数";
                return false;
            }

            var xkb = GetExport<XkbKeycodeToKeysymFn>(lib, "XkbKeycodeToKeysym");
            var legacy = GetExport<XKeycodeToKeysymFn>(lib, "XKeycodeToKeysym");
            if (xkb is null && legacy is null)
            {
                error = "libX11 缺少键码转换函数(XkbKeycodeToKeysym/XKeycodeToKeysym)";
                return false;
            }

            api = new X11Api
            {
                OpenDisplay = open,
                CloseDisplay = close,
                DefaultRootWindow = root,
                GrabKeyboard = grab,
                UngrabKeyboard = ungrab,
                Pending = pending,
                NextEvent = nextEvent,
                KeycodeToKeysymXkb = xkb,
                KeycodeToKeysymLegacy = legacy,
                SetDetectableAutoRepeat = GetExport<XkbSetDetectableAutoRepeatFn>(lib, "XkbSetDetectableAutoRepeat"),
                KeysymToKeycode = GetExport<XKeysymToKeycodeFn>(lib, "XKeysymToKeycode"),
                QueryKeymap = GetExport<XQueryKeymapFn>(lib, "XQueryKeymap"),
            };
            return true;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr XOpenDisplayFn(IntPtr displayName);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XCloseDisplayFn(IntPtr display);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr XDefaultRootWindowFn(IntPtr display);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XGrabKeyboardFn(IntPtr display, IntPtr grabWindow, int ownerEvents,
        int pointerMode, int keyboardMode, UIntPtr time);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XUngrabKeyboardFn(IntPtr display, UIntPtr time);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XPendingFn(IntPtr display);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XNextEventFn(IntPtr display, IntPtr eventReturn);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XkbSetDetectableAutoRepeatFn(IntPtr display, int detectable, IntPtr supported);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr XkbKeycodeToKeysymFn(IntPtr display, byte keycode, int group, int level);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate UIntPtr XKeycodeToKeysymFn(IntPtr display, byte keycode, int index);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate byte XKeysymToKeycodeFn(IntPtr display, UIntPtr keysym);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int XQueryKeymapFn(IntPtr display, IntPtr keys);
}
