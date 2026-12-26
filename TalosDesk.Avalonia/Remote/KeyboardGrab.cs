using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using TalosDesk.Rdp;

namespace TalosDesk.Remote;

/// <summary>
/// 键盘托管:远程窗格持有键盘焦点时,装一个低层键盘钩子(WH_KEYBOARD_LL)把击键吞掉,
/// 只发给远端 —— Win+R、Alt+Tab 这类系统组合键在框架层面拦不住(壳比我们先看到),
/// 不吞就会出现「本机和远端一起反应」。
///
/// 【★ 远端优先:远程窗格里本应用快捷键一个都不直通】快捷键目录里那套(含用户改过的键位)
/// 在远程桌面上全部发给远端:钩子吞掉、本地不触发。远端里 Ctrl+C/Ctrl+V/Ctrl+T/Ctrl+W
/// 这些组合比本地动作常用得多,留在本地就等于远端一个字节都收不到
/// (用户主诉的「RDP 里 Ctrl+C/V 没用、只能右键粘贴」就是被直通吞掉的)。
/// 要用本地动作就点界面,或者把焦点移出远程窗格。
///
/// 【按协议处理修饰键】RDP 的按下及时转发;VNC 为字符烘进保留 Pending 延迟策略。
/// 鼠标组合与普通键都先补发 Pending,抬起按各侧账本配对;单按仍送到远端。
///
/// 【本地修饰键状态】物理修饰键按下被吞后框架看不到,窗口级快捷键与
/// 右键菜单改查 <see cref="HeldModifiers"/> 补上,不依赖注入平衡。
///
/// 【注入击键照样管】手机远控本机(同类远控产品)时,手机上的按键是
/// SendInput 注进本机会话的,带 LLKHF_INJECTED 标志。这类键绝不能放行:
/// 默认照常转发,框架只兜底实际收到的事件。排障放行可用 TALOS_KBD_SKIP_INJECTED=1。
///
/// 【余额随时对账】只有闸门成立(本程序前台 + 焦点在窗格本身)才记账;
/// 闸门拒绝的击键原样放行,并按物理状态清一遍账本(见 ResyncModifiers) ——
/// 不然用户在窗外按下的 Ctrl 会变成永久的幽灵修饰键,把普通字母误认成组合键。
/// </summary>
internal static class KeyboardGrab
{
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkMenu = 0x12;
    private const int VkLWin = 0x5B;
    private const int VkRWin = 0x5C;

    // 【★ 物理键盘的修饰键是左右区分的虚拟键】低层钩子收到的是
    // LShift=0xA0/RShift=0xA1/LCtrl=0xA2/RCtrl=0xA3/LAlt=0xA4/RAlt=0xA5,
    // 不是通用的 0x10/0x11/0x12(那是注入/UIA 才用的)。
    // 只认通用码的话,物理 Ctrl 会被当成普通键直接转发+吞掉 ——
    // 本地快捷键断修饰、远端收幽灵 Ctrl,这就是「组合键两边都反应」的根因。
    private const int VkLShift = 0xA0;
    private const int VkRShift = 0xA1;
    private const int VkLCtrl = 0xA2;
    private const int VkRCtrl = 0xA3;
    private const int VkLAlt = 0xA4;
    private const int VkRAlt = 0xA5;

    // 修饰键位掩码。
    private const byte ModCtrl = 1;
    private const byte ModAlt = 2;
    private const byte ModShift = 4;
    private const byte ModWin = 8;

    private const int WhKeyboardLl = 13;
    private const uint LlkhfExtended = 0x01;
    private const uint LlkhfInjected = 0x10;
    private const uint LlkhfUp = 0x80;

    /// <summary>委托实例必须留着强引用,被 GC 了钩子回调就是野指针。</summary>
    private static readonly LowLevelKeyboardProc _proc = OnHook;

    // 取证开关:TALOS_KBD_TRACE=1 逐键落日志;TALOS_KBD_SKIP_INJECTED=1 让注入击键
    // 退回「一律放行」的老口径(排障/自测专用,默认不跳过)。
    private static readonly bool _trace = Environment.GetEnvironmentVariable("TALOS_KBD_TRACE") == "1";
    private static readonly bool _skipInjected = Environment.GetEnvironmentVariable("TALOS_KBD_SKIP_INJECTED") == "1";

    private static IntPtr _hook;
    private static RemotePane? _target;
    private static IntPtr _targetHwnd;
    private static Window? _targetWindow;
    private static readonly GrabState _state = new();

    // ---- Linux(X11) ----
    // X11 抓取可用时用 LinuxKeyboardGrab 读键;不可用(纯 Wayland 无 XWayland 等)
    // 时不登记 _target,保持框架层 KeyDown/KeyUp 转发兜底。
    private static bool _linuxX11;
    private static bool _linuxWarned;
    private static DispatcherTimer? _linuxGateTimer;

    /// <summary>上一次回调时闸门不成立:回到窗内后的第一键要先对账。</summary>
    private static bool _leftScope;

    // 钩子心跳:每次回调都刷新。低层钩子挂在 UI 线程消息循环上,UI 线程一旦被
    // 重活卡过超时阈值,Windows 会静默摘除钩子 —— 句柄还在、回调不再来。
    // 心跳只作为重装提示,空闲不证明钩子死亡,也不证明当前键已处理。
    private static long _lastHookTick;

    /// <summary>Windows 最近 500ms 是否有回调;Linux 查询抓取状态。不可用于 Windows 逐键归属。</summary>
    internal static bool HookAlive
    {
        get
        {
            if (OperatingSystem.IsLinux())
            {
                return _target is not null
                    && _linuxX11
                    && LinuxKeyboardGrab.HookAlive
                    && LinuxKeyboardGrab.GrabActive;
            }

            return _target is not null
                && Stopwatch.GetTimestamp() - _lastHookTick < Stopwatch.Frequency / 2;
        }
    }

    /// <summary>钩子当前登记的目标窗格;Windows 框架收到的事件仍须兜底。</summary>
    internal static bool IsAttached(RemotePane pane) => ReferenceEquals(_target, pane);

    /// <summary>
    /// 现在有没有远程窗格握着键盘焦点(钩子已接管)。
    /// 窗口级快捷键据此让路:焦点在远程桌面上时键归远端,本地动作不触发。
    /// </summary>
    internal static bool AnyAttached => _target is not null;

    /// <summary>
    /// 心跳断了就重装一次钩子(句柄可能已被 Windows 静默作废,非空但不再回调)。
    /// UI 线程调。装成功后刷心跳,避免连续击键反复重装;装失败不刷,
    /// 下一键继续走框架兜底,不会「吞了又不转发」。
    /// </summary>
    internal static void ReviveIfDead()
    {
        if (_target is null || HookAlive)
            return;
        if (OperatingSystem.IsLinux())
        {
            ReviveLinux();
            return;
        }
        Uninstall();
        Install();
        if (_hook != IntPtr.Zero)
            _lastHookTick = Stopwatch.GetTimestamp();
        AppLog.Write($"键盘托管钩子心跳中断,已重装 hook={_hook != IntPtr.Zero}");
    }

    private static void ReviveLinux()
    {
        if (!_linuxX11 || !LinuxKeyboardGrab.HookAlive)
        {
            if (!EnsureLinuxX11())
                return;
            AppLog.Write("键盘托管:X11 键盘抓取已重新连接");
        }

        // 抓取可能尚未成功(例如 AlreadyGrabbed 被别的客户端占着):按闸门再请求一次。
        UpdateLinuxGrab();
    }

    /// <summary>
    /// 接管期间用户物理按着的修饰键(挂起的 + 已转发远端的)。
    /// 物理按下被钩子吞掉后框架的修饰键状态是瞎的,右键菜单拿这个补。
    /// </summary>
    internal static KeyModifiers HeldModifiers
    {
        get
        {
            if (_target is null)
                return KeyModifiers.None;
            var mods = EffectiveMods(_state);
            var result = KeyModifiers.None;
            if ((mods & ModCtrl) != 0) result |= KeyModifiers.Control;
            if ((mods & ModAlt) != 0) result |= KeyModifiers.Alt;
            if ((mods & ModShift) != 0) result |= KeyModifiers.Shift;
            if ((mods & ModWin) != 0) result |= KeyModifiers.Meta;
            return result;
        }
    }

    /// <summary>UI 线程调一次:装钩子。非 Windows/Linux 直接返回(没有可拦的层)。</summary>
    public static void Install()
    {
        if (OperatingSystem.IsLinux())
        {
            if (_linuxX11)
                return;
            if (!EnsureLinuxX11())
            {
                WarnLinuxUnavailable();
                return;
            }

            AppLog.Write("键盘托管:X11 键盘抓取已就绪(焦点在远程窗格且窗口激活时接管键盘)");
            return;
        }

        if (!OperatingSystem.IsWindows())
            return;

        if (_hook != IntPtr.Zero)
            return;

        _hook = SetWindowsHookExW(WhKeyboardLl, _proc, IntPtr.Zero, 0);
        AppLog.Write(_hook != IntPtr.Zero
            ? Loc.T("键盘托管钩子已安装")
            : Loc.T($"键盘托管钩子安装失败 err={Marshal.GetLastWin32Error()}"));
    }

    public static void Uninstall()
    {
        if (OperatingSystem.IsLinux())
        {
            if (_target is { } pane)
                Detach(pane);
            StopLinuxGateTimer();
            LinuxKeyboardGrab.SetGrab(false, IntPtr.Zero);
            LinuxKeyboardGrab.KeyHandler = null;
            LinuxKeyboardGrab.Shutdown();
            _linuxX11 = false;
            _target = null;
            _targetHwnd = IntPtr.Zero;
            _leftScope = true;
            _state.Pending.Clear();
            _state.UsedLocal.Clear();
            return;
        }

        if (_hook == IntPtr.Zero)
            return;

        UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
    }

    internal static void Attach(RemotePane pane)
    {
        // 已断开的窗格没有会话可转发键盘:不接管,挂了只会把本地击键吞掉。
        if (!pane.IsAlive || !pane.CanControl)
            return;

        if (ReferenceEquals(_target, pane))
            return;
        if (_target is { } previous)
            Detach(previous);

        if (OperatingSystem.IsLinux())
        {
            AttachLinux(pane);
            return;
        }

        // 非 Windows 没有低层钩子可装:不登记 _target,框架层照常转发键盘事件。
        if (!OperatingSystem.IsWindows())
            return;

        // 钩子可能被 Windows 按超时静默摘过(句柄失效):接管前发现没了就重装。
        if (_hook == IntPtr.Zero)
            Install();

        _target = pane;
        _lastHookTick = Stopwatch.GetTimestamp();
        _targetHwnd = TopLevel.GetTopLevel(pane)?.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        _leftScope = true;
        _state.IsForwarded = pane.IsKeyForwarded;
        _state.Send = pane.ForwardKey;
        _state.DelayModifiers = pane.DelayKeyboardModifiers;
        _state.TryBake = pane.TryBakeKey;
        _state.SyncShift = pane.SyncShiftWithPhysical;
        ObserveWindow(pane);
        SeedHeldModifiers();
        AppLog.Write($"键盘托管接管: {pane.Title}");
    }

    internal static void Detach(RemotePane pane)
    {
        if (!ReferenceEquals(_target, pane))
            return;
        if (OperatingSystem.IsLinux())
        {
            StopLinuxGateTimer();
            LinuxKeyboardGrab.SetGrab(false, IntPtr.Zero);
        }

        if (_targetWindow is { } window)
            window.Deactivated -= OnWindowDeactivated;
        _targetWindow = null;
        pane.ReleaseAllInput();
        _target = null;
        _targetHwnd = IntPtr.Zero;
        _leftScope = true;
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        AppLog.Write($"键盘托管释放: {pane.Title}");
    }

    private static void ObserveWindow(RemotePane pane)
    {
        _targetWindow = TopLevel.GetTopLevel(pane) as Window;
        if (_targetWindow is { } window)
            window.Deactivated += OnWindowDeactivated;
    }

    private static void OnWindowDeactivated(object? sender, EventArgs e)
    {
        // 顶层失活未必触发逻辑 LostFocus,所有按住状态都需要及时归零。
        _target?.ReleaseAllInput();
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        _leftScope = true;
    }

    // ---- Linux(X11)接管 ----

    private static bool EnsureLinuxX11()
    {
        if (_linuxX11 && LinuxKeyboardGrab.HookAlive)
            return true;
        if (_linuxX11)
            LinuxKeyboardGrab.Shutdown();

        if (!LinuxKeyboardGrab.Initialize())
        {
            _linuxX11 = false;
            return false;
        }

        LinuxKeyboardGrab.KeyHandler = OnLinuxKey;
        _linuxX11 = true;
        return true;
    }

    private static void WarnLinuxUnavailable()
    {
        if (_linuxWarned)
            return;
        _linuxWarned = true;
        AppLog.Write($"键盘托管:X11 抓取不可用({LinuxKeyboardGrab.Status}),远程桌面键盘走框架转发");
    }

    private static void WarnLinuxNoWindow()
    {
        if (_linuxWarned)
            return;
        _linuxWarned = true;
        AppLog.Write("键盘托管:当前窗口没有 X11 句柄(非 X11/XWayland 会话),远程桌面键盘走框架转发");
    }

    /// <summary>取顶层窗口的 X11 XID;Avalonia 跑在 Wayland 原生后端时拿不到,返回 0。</summary>
    private static IntPtr LinuxWindowXid(RemotePane? pane)
    {
        if (pane is null)
            return IntPtr.Zero;
        var top = TopLevel.GetTopLevel(pane);
        var handle = top?.TryGetPlatformHandle();
        if (handle is null
            || !string.Equals(handle.HandleDescriptor, "XID", StringComparison.OrdinalIgnoreCase))
        {
            return IntPtr.Zero;
        }

        return handle.Handle;
    }

    private static void AttachLinux(RemotePane pane)
    {
        // X11 抓取不可用:不登记 _target,保持框架层按实际事件转发。
        if (!EnsureLinuxX11())
        {
            WarnLinuxUnavailable();
            return;
        }

        // 抓取要落在应用窗口的 XID 上;拿不到(如 Wayland 原生后端)也不接管。
        if (LinuxWindowXid(pane) == IntPtr.Zero)
        {
            WarnLinuxNoWindow();
            return;
        }

        _target = pane;
        _targetHwnd = IntPtr.Zero;
        _leftScope = true;
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        _state.IsForwarded = pane.IsKeyForwarded;
        _state.Send = pane.ForwardKey;
        _state.DelayModifiers = pane.DelayKeyboardModifiers;
        _state.TryBake = pane.TryBakeKey;
        _state.SyncShift = pane.SyncShiftWithPhysical;
        ObserveWindow(pane);
        SeedHeldModifiers();
        StartLinuxGateTimer();
        AppLog.Write($"键盘托管接管(X11): {pane.Title}");
    }

    /// <summary>闸门是否成立:窗格可见 + 焦点在窗格本身 + 所在窗口是活动窗口。</summary>
    private static bool InLinuxGate()
    {
        if (_target is null || (!_target.IsAlive || !_target.CanControl) || !_target.IsEffectivelyVisible)
            return false;
        var top = TopLevel.GetTopLevel(_target);
        if (top is not Window { IsActive: true })
            return false;
        if (top.FocusManager?.GetFocusedElement() is not { } focused || !ReferenceEquals(focused, _target))
            return false;
        return true;
    }

    private static void StartLinuxGateTimer()
    {
        if (_linuxGateTimer is null)
        {
            _linuxGateTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
            _linuxGateTimer.Tick += (_, _) => UpdateLinuxGrab();
        }

        _linuxGateTimer.Start();
        UpdateLinuxGrab();
    }

    private static void StopLinuxGateTimer() => _linuxGateTimer?.Stop();

    private static void UpdateLinuxGrab()
    {
        if (!OperatingSystem.IsLinux() || !_linuxX11)
            return;

        var xid = LinuxWindowXid(_target);
        var want = _target is not null && xid != IntPtr.Zero && InLinuxGate();
        LinuxKeyboardGrab.SetGrab(want, xid);

        // 闸门不成立时抓取已释放:把账本和物理键盘对齐,免得回来时带着幽灵修饰键。
        if (!want && _target is not null)
            ResyncModifiers();
    }

    private static void OnLinuxKey(int keysym, bool up)
    {
        if (_target is null || !LinuxKeyboardGrab.GrabActive)
            return;

        ProcessKeysym(_state, keysym, up);

        if (_trace)
            AppLog.Write($"kbd(x11) ks=0x{keysym:X} up={up} mods={ModsMask(_state.Pending)} fwd={_state.IsForwarded(keysym)}");
    }

    /// <summary>
    /// X11 事件路径的状态机:与 Windows 钩子同口径的修饰键延迟转发,但入参已经是 keysym。
    /// 返回 true = 已处理(抓取着的时候本地本来就收不到,返回值只用于单测/追踪)。
    /// </summary>
    internal static bool ProcessKeysym(GrabState s, int keysym, bool up)
    {
        if (keysym == 0)
            return false;

        var modKeysym = NormalizeModifierKeysym(keysym);
        if (modKeysym != 0)
        {
            if (up)
            {
                var wasPending = s.Pending.Remove(modKeysym);
                if (s.IsForwarded(modKeysym))
                {
                    s.Send(false, modKeysym);
                    s.UsedLocal.Remove(modKeysym);
                    return true;
                }

                if (s.UsedLocal.Remove(modKeysym))
                    return true;

                if (wasPending)
                {
                    // 单按修饰键:补发按下+抬起,远端开始菜单等照样能开。
                    s.Send(true, modKeysym);
                    s.Send(false, modKeysym);
                    return true;
                }

                return false;
            }

            return PressModifier(s, modKeysym);
        }

        if (up)
        {
            if (!s.IsForwarded(keysym))
                return false;
            s.Send(false, keysym);
            return true;
        }

        if (keysym is not (0xFF0D or 0xFF8D or 0xFF1B))
            s.SyncShift(s);
        FlushPending(s);
        s.Send(true, keysym);
        return true;
    }

    /// <summary>转成托管记状态的修饰键 keysym;不是修饰键返回 0。</summary>
    private static int NormalizeModifierKeysym(int keysym) => keysym switch
    {
        0xFFE7 => 0xFFEB, // Meta_L 按 Super_L
        0xFFE8 => 0xFFEC, // Meta_R 按 Super_R
        0xFE03 => 0xFFEA, // ISO_Level3_Shift(AltGr)按右 Alt
        _ when IsGrabModifier(keysym) => keysym,
        _ => 0,
    };

    /// <summary>远端窗格的基础转发入口查询键位物理状态(Linux 靠 X11 键位快照)。</summary>
    internal static bool IsPhysicalKeyDown(int vk)
    {
        if (!OperatingSystem.IsLinux())
            return false;
        var keysym = KeyMap.FromVirtualKey(vk);
        return keysym != 0 && LinuxKeyboardGrab.IsKeysymPhysicallyDown(keysym);
    }

    /// <summary>接管焦点那一刻物理上按着的修饰键,直接记进 Pending 当已按下。</summary>
    private static void SeedHeldModifiers()
    {
        if (OperatingSystem.IsLinux())
        {
            foreach (var keysym in ModifierKeysyms)
            {
                if (!LinuxKeyboardGrab.IsKeysymPhysicallyDown(keysym))
                    continue;
                if (!_state.IsForwarded(keysym) && !_state.Pending.Contains(keysym))
                    _state.Pending.Add(keysym);
            }

            return;
        }

        if (!OperatingSystem.IsWindows())
            return;

        // 用左右区分的虚拟键查:左右 Shift/Ctrl/Alt 的 keysym 不同,查通用码会认错边。
        foreach (var vk in new[] { VkLShift, VkRShift, VkLCtrl, VkRCtrl, VkLAlt, VkRAlt, VkLWin, VkRWin })
        {
            if ((GetAsyncKeyState(vk) & 0x8000) == 0)
                continue;
            var keysym = KeysymFromHook(vk, 0, extended: false);
            if (!_state.IsForwarded(keysym) && !_state.Pending.Contains(keysym))
                _state.Pending.Add(keysym);
        }
    }

    private static IntPtr OnHook(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode < 0 || _target is null)
            return CallNextHookEx(_hook, nCode, wParam, lParam);

        // 所有回调都刷新心跳,不把闸门拒绝误当成钩子没有回调。
        _lastHookTick = Stopwatch.GetTimestamp();

        var info = Marshal.PtrToStructure<KbdLlHookStruct>(lParam);
        var vk = (int)info.vkCode;
        var scan = (int)info.scanCode;
        var extended = (info.flags & LlkhfExtended) != 0;
        var up = (info.flags & LlkhfUp) != 0;
        var injected = (info.flags & LlkhfInjected) != 0;

        // 注入键默认同样托管;排障开关放行后由框架按实际事件兜底。
        if (injected && _skipInjected)
        {
            if (_trace)
                AppLog.Write($"kbd 注入跳过 vk={vk}");
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // VK_PACKET(0xE7)的 Unicode 注入换不出 keysym(ProcessKey 会放行),
        // 由 RemotePane 的 TextInput 按字符发给远端 —— 中文/表情没有键位,只能走这条。

        // 托管闸门:只有「本程序在前台 且 焦点在窗格上」才吞键。
        // 框架的逻辑焦点在窗口失活后仍挂在远程窗格上,不闸的话切到别的应用打字会被全系统吞掉。
        if (!InGrabScope())
        {
            // 闸门外的击键原样放行,但要把账本和物理键盘对一遍:
            // 用户可能就在刚才这段时间里按下又松开了 Ctrl/Alt/Win。
            _leftScope = true;
            ResyncModifiers();
            return CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // 回到窗内后的第一键:先对一次账再处理。窗外那次修饰键抬起在回调里查物理状态
        // 可能还没生效(读到按着),靠这一步以进入窗内时的真实状态补上。
        if (_leftScope)
        {
            _leftScope = false;
            ResyncModifiers();
        }

        var swallow = ProcessKey(_state, vk, scan, extended, up);

        if (_trace)
            AppLog.Write($"kbd vk={vk} inj={injected} up={up} swallow={swallow} mods={ModsMask(_state.Pending)} fwd={_state.IsForwarded(KeysymFromHook(vk, scan, extended))}");

        return swallow ? new IntPtr(1) : CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 闸门条件:前台窗口是托管窗格所在的窗,键盘焦点在可见且在线的窗格本身。
    /// 失活或焦点移到其他控件时击键原样放行,鼠标位置不决定键盘归属。
    ///
    /// 【焦点必须在窗格本身】窗格里的遮罩按钮(「重新连接」)或右键菜单拿到焦点时,
    /// 焦点仍在窗格之内 —— 只看 IsKeyboardFocusWithin 会把回车/空格也吞给远端,
    /// 本地的那个按钮就永远按不下去。宁可让框架自己转发。
    ///
    /// 【拿不准就不吞】窗口句柄还没取到、窗格本身不可见(在别的标签页里)时一律判否:
    /// 宁可让框架兜底转发,也不能「不知道在哪就全系统吞键」。
    /// </summary>
    private static bool InGrabScope()
    {
        if (_target is null || (!_target.IsAlive || !_target.CanControl))
            return false;
        if (OperatingSystem.IsLinux())
            return LinuxKeyboardGrab.GrabActive && InLinuxGate();
        if (_targetHwnd == IntPtr.Zero)
            return false;
        if (!_target.IsEffectivelyVisible)
            return false;
        var top = TopLevel.GetTopLevel(_target);
        if (top?.FocusManager?.GetFocusedElement() is not { } focused || !ReferenceEquals(focused, _target))
            return false;
        if (GetForegroundWindow() != _targetHwnd)
            return false;
        // 键盘归属由前台窗口和焦点决定,鼠标移出窗口不会转移键盘焦点。
        return true;
    }

    /// <summary>闸门当前是否成立(前台窗口 + 焦点在可见在线窗格)。不成立时钩子放行击键,
    /// 框架层看到键就得自己转发,不能按「钩子已吞」处理。</summary>
    internal static bool InScope() => _target is not null && InGrabScope();

    /// <summary>托管会记状态的修饰键 keysym(左右各四对)。</summary>
    private static readonly int[] ModifierKeysyms =
        [0xFFE1, 0xFFE2, 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC];

    /// <summary>这个 keysym 是不是托管记状态的修饰键。</summary>
    private static bool IsGrabModifier(int keysym) => Array.IndexOf(ModifierKeysyms, keysym) >= 0;

    /// <summary>这个修饰键此刻物理上还按着吗(按左右区分的虚拟键查;Linux 查 X11 键位快照)。</summary>
    private static bool PhysicalDown(int keysym)
    {
        if (OperatingSystem.IsLinux())
            return LinuxKeyboardGrab.IsKeysymPhysicallyDown(keysym);
        if (!OperatingSystem.IsWindows())
            return false;

        var vk = keysym switch
        {
            0xFFE1 => VkLShift,
            0xFFE2 => VkRShift,
            0xFFE3 => VkLCtrl,
            0xFFE4 => VkRCtrl,
            0xFFE9 => VkLAlt,
            0xFFEA => VkRAlt,
            0xFFEB => VkLWin,
            0xFFEC => VkRWin,
            _ => 0,
        };
        return vk != 0 && (GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>
    /// 把托管账本和物理键盘对齐。
    ///
    /// 【为什么必须对】闸门不成立(程序不在前台/焦点不在窗格)时钩子只放行、不记账 ——
    /// 用户在这段时间里按下又松开 Ctrl/Alt/Win,状态里就留下幽灵修饰键:
    /// 回到窗内敲普通字母时,会把一直「按着」的 Ctrl 补发给远端(远端输入全变成组合键)。
    /// 这就是「键盘错乱接管」的来源。每次闸门拒绝都按物理状态清一遍。
    /// </summary>
    private static void ResyncModifiers()
    {
        var s = _state;
        s.Pending.RemoveAll(k => !IsGrabModifier(k) || !PhysicalDown(k));
        if (s.UsedLocal.Count > 0)
            s.UsedLocal.RemoveWhere(k => !IsGrabModifier(k) || !PhysicalDown(k));

        // 已经补发到远端、物理上却松开了的修饰键:给远端补一个抬起,别让它一直按着。
        foreach (var keysym in ModifierKeysyms)
        {
            if (!s.IsForwarded(keysym) || PhysicalDown(keysym))
                continue;
            s.Send(false, keysym);
            s.UsedLocal.Remove(keysym);
        }
    }

    /// <summary>
    /// 状态机本体(纯逻辑,单测直接喂事件序列)。返回 true = 吞掉,本地不再看到这个键。
    /// </summary>
    internal static bool ProcessKey(GrabState s, int vk, int scan, bool extended, bool up)
    {
        if (vk is VkShift or VkControl or VkMenu or VkLWin or VkRWin
            or VkLShift or VkRShift or VkLCtrl or VkRCtrl or VkLAlt or VkRAlt)
        {
            var modKeysym = KeysymFromHook(vk, scan, extended);
            if (up)
            {
                var wasPending = s.Pending.Remove(modKeysym);
                if (s.IsForwarded(modKeysym))
                {
                    s.Send(false, modKeysym);
                    s.UsedLocal.Remove(modKeysym);
                    return true;
                }

                if (s.UsedLocal.Remove(modKeysym))
                    return true; // 只陪本地动作走过:远端不收,本地也没见过按下

                if (wasPending)
                {
                    // 单按修饰键(典型:单按 Win):补发按下+抬起,远端开始菜单能开。
                    s.Send(true, modKeysym);
                    s.Send(false, modKeysym);
                    return true;
                }

                return false; // 没头没尾的抬起(接管前按下的不在 Pending 里):放行
            }

            return PressModifier(s, modKeysym);
        }

        var keysym = KeysymFromHook(vk, scan, extended);
        if (keysym == 0)
            return false;

        if (up)
        {
            // 烘进过的键:抬起按当初烘的 keysym 发,不能按 vk 现算(Shift+A 烘的是 'A')。
            if (s.TryBake(s, vk, scan, extended, true))
                return true;
            if (!s.IsForwarded(keysym))
                return false; // 按下时未识别,抬起也放行
            s.Send(false, keysym);
            return true;
        }

        // 字符烘进(VNC):大小写烧进 keysym,远端不收 Shift/CapsLock。
        if (s.TryBake(s, vk, scan, extended, false))
            return true;

        // 先把按着的修饰键补发下去,再发本键。
        // 补发前先对齐 Shift:烘进把可打印键的 Shift 扣下了,方向键选择还得靠远端 Shift 按着。
        //
        // 提交类键(回车 / Esc)跳过对齐:远端对 Shift+回车不提交,补发 Shift 只会把「回车提交」
        // 变成被吞的组合键 —— 输完密码直接回车时 Shift 往往还没松干净。Pending 里没有 Shift
        // (烘进已消费)时远端就不该有 Shift;物理态查询在钩子吞键后不可靠,不能拿它当依据。
        // 先按住 Shift 再按回车(Pending 里有)照旧补发,远程编辑器换行不受影响。
        if (keysym is not (0xFF0D or 0xFF8D or 0xFF1B))
            s.SyncShift(s);

        FlushPending(s);
        s.Send(true, keysym);
        return true;
    }

    private static bool PressModifier(GrabState s, int keysym)
    {
        // 修饰键没有自动重复语义,已转发或已消费的 down 不得重新挂起。
        if (s.IsForwarded(keysym) || s.UsedLocal.Contains(keysym))
            return true;
        if (s.DelayModifiers)
        {
            if (!s.Pending.Contains(keysym))
                s.Pending.Add(keysym);
        }
        else
        {
            s.Pending.Remove(keysym);
            s.Send(true, keysym);
        }
        return true;
    }

    internal static void FlushPending(GrabState s)
    {
        foreach (var pending in s.Pending)
        {
            if (!s.IsForwarded(pending))
                s.Send(true, pending);
            s.UsedLocal.Remove(pending);
        }
        s.Pending.Clear();
    }

    /// <summary>鼠标组合也需要先发修饰键,不能等下一次普通键才补发。</summary>
    internal static void PreparePointer(RemotePane pane)
    {
        if (!IsAttached(pane) || !pane.IsAlive)
            return;
        _state.SyncShift(_state);
        FlushPending(_state);
    }

    /// <summary>到达框架的 Windows 事件未被钩子吞掉,须经同一账本兜底。</summary>
    internal static bool ForwardFrameworkKey(RemotePane pane, int keysym, bool up)
    {
        if (!IsAttached(pane))
            return false;
        if ((OperatingSystem.IsWindows() || up && !pane.IsKeyForwarded(keysym))
            && KeyMap.ToVirtualKey(keysym) is var vk && vk != 0
            && RdpKeymap.TryMap(keysym, out var scan, out var extended))
            return ProcessKey(_state, vk, scan, extended, up);
        return ProcessKeysym(_state, keysym, up);
    }

    /// <summary>逐侧同步 Shift,避免双侧同时按下时误释放另一侧。</summary>
    internal static void SyncShift(GrabState s, Func<int, bool> physicalDown)
    {
        foreach (var mod in new[] { 0xFFE1, 0xFFE2 })
            if (!s.IsForwarded(mod)
                && (s.Pending.Contains(mod) || s.UsedLocal.Contains(mod) || physicalDown(mod)))
                s.Send(true, mod);
    }

    /// <summary>Pending 里的修饰键 keysym 折成掩码。</summary>
    internal static byte ModsMask(IEnumerable<int> pendingKeysyms)
    {
        byte mods = 0;
        foreach (var keysym in pendingKeysyms)
        {
            mods |= keysym switch
            {
                0xFFE3 or 0xFFE4 => ModCtrl,
                0xFFE9 or 0xFFEA => ModAlt,
                0xFFE1 or 0xFFE2 => ModShift,
                0xFFEB or 0xFFEC => ModWin,
                _ => 0,
            };
        }

        return mods;
    }

    /// <summary>
    /// 完整的修饰键掩码:Pending 之外还要算上「已补发给远端、物理上还按着」的
    /// 修饰键 —— 按住 Ctrl 先敲了远端 Ctrl+R(Pending 被清)时状态不能丢。
    /// </summary>
    private static byte EffectiveMods(GrabState s)
    {
        var mods = (byte)(ModsMask(s.Pending) | ModsMask(s.UsedLocal));
        foreach (var keysym in ModifierKeysyms)
        {
            if (s.IsForwarded(keysym))
                mods |= ModsMask([keysym]);
        }

        return mods;
    }

    /// <summary>
    /// 钩子给的是虚拟键码,直接走 <see cref="KeyMap.FromVirtualKey"/>。
    /// 物理修饰键本来就是左右区分的码(0xA0-0xA5),一步到位;
    /// 注入/UIA 给的通用码(0x10/0x11/0x12)才靠扫描码/扩展位分左右 ——
    /// 不区分的话远端永远只收到「左 Ctrl」,一些快捷键认右Ctrl 的就废了。
    /// </summary>
    internal static int KeysymFromHook(int vk, int scan, bool extended) => vk switch
    {
        VkShift => KeyMap.FromVirtualKey(scan == 0x36 ? VkRShift : VkLShift),
        VkControl => KeyMap.FromVirtualKey(extended ? VkRCtrl : VkLCtrl),
        VkMenu => KeyMap.FromVirtualKey(extended ? VkRAlt : VkLAlt),
        0x0D when extended => 0xFF8D, // E0 1C:小键盘 Enter,不能折成主键盘 Return。
        _ => KeyMap.FromVirtualKey(vk),
    };

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct KbdLlHookStruct
    {
        public uint vkCode;
        public uint scanCode;
        public uint flags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

}

/// <summary>托管状态机的小容器:Pending 是「按下但还没决定去向」的修饰键 keysym。</summary>
internal sealed class GrabState
{
    /// <summary>VNC 延迟 Shift 以便字符烘进;RDP 修饰键及时送达远端。</summary>
    public bool DelayModifiers { get; set; } = true;

    public List<int> Pending { get; } = [];

    /// <summary>只陪本地动作走过的修饰键:抬起时丢弃,不发给远端也不算单按。</summary>
    public HashSet<int> UsedLocal { get; } = [];

    /// <summary>这个 keysym 当前在远端是按下状态吗(窗格的 _downKeys)。</summary>
    public Func<int, bool> IsForwarded { get; set; } = _ => false;

    /// <summary>转发出口:窗格的 ForwardKey(down, keysym)。</summary>
    public Action<bool, int> Send { get; set; } = (_, _) => { };

    /// <summary>
    /// 字符烘进策略(VNC 窗格提供):返回 true = 这一击已由烘进处理完,
    /// 状态机不再走「补发修饰键 + 发原 keysym」的老路。策略自己负责发送,
    /// 包括扣下/补回远端 Shift。抬起也走这里(按 vk 查当初烘的 keysym)。
    /// </summary>
    public Func<GrabState, int, int, bool, bool, bool> TryBake { get; set; } = (_, _, _, _, _) => false;

    /// <summary>发非打印键前把远端 Shift 对齐物理状态(Shift+方向键选择靠它)。</summary>
    public Action<GrabState> SyncShift { get; set; } = _ => { };
}
