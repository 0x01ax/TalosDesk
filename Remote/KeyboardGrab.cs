using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace TalosDesk.Remote;

/// <summary>
/// 键盘托管:远程窗格持有键盘焦点时,装一个低层键盘钩子(WH_KEYBOARD_LL)把击键吞掉,
/// 只发给远端 —— Win+R、Alt+Tab 这类系统组合键在 WPF 层面拦不住(壳比我们先看到),
/// 不吞就会出现「本机和远端一起反应」。
///
/// 【★ 远端优先:远程窗格里本应用快捷键一个都不直通】快捷键目录里那套(含用户改过的键位)
/// 在远程桌面上全部发给远端:钩子吞掉、本地不触发。远端里 Ctrl+C/Ctrl+V/Ctrl+T/Ctrl+W
/// 这些组合比本地动作常用得多,留在本地就等于远端一个字节都收不到
/// (用户主诉的「RDP 里 Ctrl+C/V 没用、只能右键粘贴」就是被直通吞掉的)。
/// 要用本地动作就点界面,或者把焦点移出远程窗格。
///
/// 【修饰键延迟转发】修饰键按下时本地直接吞掉、只记进 Pending(壳看不到 Win 按下,
/// 就不可能弹开始菜单),等第一个非修饰键落下才决定去向:
/// 直通组合 → 修饰键记为「本地用过」,整组不发给远端;
/// 非直通 → 把 Pending 里的修饰键补发下去再发本键。
/// 修饰键抬起时:已转发 → 发抬起;只被本地快捷键用过 → 丢弃;
/// 谁都没用过(单按 Win)→ 补发按下+抬起,远端开始菜单照样能开。
///
/// 【本地修饰键状态】物理修饰键按下被吞后 WPF 看不到,窗口级快捷键与
/// Shift+右键菜单改查 <see cref="HeldModifiers"/> 补上,不依赖注入平衡。
///
/// 【注入击键照样管】手机远控本机(同类远控产品)时,手机上的按键是
/// SendInput 注进本机会话的,带 LLKHF_INJECTED 标志。这类键绝不能放行:
/// 钩子放行、WPF 又按「钩子活着 + 闸门成立」认定这一键已被钩子处理 ——
/// 两头都不转发,远程桌面的键盘就整体失灵。系统自带远程桌面没这毛病,因为 RDP 的键由
/// 内核输入栈注入,不带这个标志。排障要退回老口径就 TALOS_KBD_SKIP_INJECTED=1。
///
/// 【余额随时对账】只有闸门成立(本程序前台 + 鼠标在窗口内 + 焦点在窗格上)才记账;
/// 闸门拒绝的击键原样放行,并按物理状态清一遍账本(见 ResyncModifiers) ——
/// 不然用户在窗外按下的 Ctrl 会变成永久的幽灵修饰键,把普通字母误认成直通快捷键。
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

    // 修饰键位掩码,和直通集合里的口径一致。
    private const byte ModCtrl = 1;
    private const byte ModAlt = 2;
    private const byte ModShift = 4;
    private const byte ModWin = 8;

    /// <summary>委托实例必须留着强引用,被 GC 了钩子回调就是野指针。</summary>
    private static readonly HOOKPROC _proc = OnHook;

    // 取证开关:TALOS_KBD_TRACE=1 逐键落日志;TALOS_KBD_SKIP_INJECTED=1 让注入击键
    // 退回「一律放行」的老口径(排障/自测专用,默认不跳过)。
    private static readonly bool _trace = Environment.GetEnvironmentVariable("TALOS_KBD_TRACE") == "1";
    private static readonly bool _skipInjected = Environment.GetEnvironmentVariable("TALOS_KBD_SKIP_INJECTED") == "1";

    private static HHOOK _hook;
    private static RemotePane? _target;
    private static HWND _targetHwnd;
    private static readonly GrabState _state = new();

    /// <summary>上一次回调时闸门不成立:回到窗内后的第一键要先对账。</summary>
    private static bool _leftScope;
    private static HashSet<(int Vk, byte Mods)> _passthrough = [];

    // 钩子心跳:每次回调都刷新。低层钩子挂在 UI 线程消息循环上,UI 线程一旦被
    // 重活(整幅重缩)卡过超时阈值,Windows 会静默摘除钩子 —— 句柄还在、回调不再来。
    // 超过 500ms 没心跳就认定钩子已死,RemotePane 据此走 WPF 兜底,不再「只吞不转发」。
    private static long _lastHookTick;

    /// <summary>钩子是否还活着(最近 500ms 内有过回调)。接管但钩子已死时返回 false。</summary>
    internal static bool HookAlive =>
        _target is not null
        && Stopwatch.GetTimestamp() - _lastHookTick < Stopwatch.Frequency / 2;

    /// <summary>钩子是否正接管这个窗格:接管时 WPF 层的 KeyDown/KeyUp 不再转发,只走钩子。</summary>
    internal static bool IsAttached(RemotePane pane) => ReferenceEquals(_target, pane);

    /// <summary>
    /// 现在有没有远程窗格握着键盘焦点(钩子已接管)。
    /// 窗口级快捷键据此让路:焦点在远程桌面上时键归远端,本地动作不触发。
    /// </summary>
    internal static bool AnyAttached => _target is not null;

    /// <summary>
    /// 心跳断了就重装一次钩子(句柄可能已被 Windows 静默作废,非空但不再回调)。
    /// UI 线程调。装成功后刷心跳,避免连续击键反复重装;装失败不刷,
    /// 下一键继续走 WPF 兜底,不会「吞了又不转发」。
    /// </summary>
    internal static void ReviveIfDead()
    {
        if (_target is null || HookAlive)
            return;
        Uninstall();
        Install();
        if (!_hook.IsNull)
            _lastHookTick = Stopwatch.GetTimestamp();
        AppLog.Write($"键盘托管钩子心跳中断,已重装 hook={!_hook.IsNull}");
    }

    /// <summary>
    /// 接管期间用户物理按着的修饰键(挂起的 + 已转发远端的)。
    /// 物理按下被钩子吞掉后 WPF 的 Keyboard.Modifiers 是瞎的,
    /// 窗口级快捷键/Shift+右键菜单拿这个补。
    /// </summary>
    internal static ModifierKeys HeldModifiers
    {
        get
        {
            if (_target is null)
                return ModifierKeys.None;
            var mods = EffectiveMods(_state);
            var result = ModifierKeys.None;
            if ((mods & ModCtrl) != 0) result |= ModifierKeys.Control;
            if ((mods & ModAlt) != 0) result |= ModifierKeys.Alt;
            if ((mods & ModShift) != 0) result |= ModifierKeys.Shift;
            if ((mods & ModWin) != 0) result |= ModifierKeys.Windows;
            return result;
        }
    }

    /// <summary>UI 线程调一次:装钩子 + 按当前快捷键配置建直通集合。</summary>
    public static void Install()
    {
        if (_hook.IsNull)
        {
            _hook = PInvoke.SetWindowsHookEx(WINDOWS_HOOK_ID.WH_KEYBOARD_LL, _proc, default(HINSTANCE), 0);
            AppLog.Write(_hook.IsNull
                ? $"键盘托管钩子安装失败 err={Marshal.GetLastWin32Error()}"
                : "键盘托管钩子已安装");
        }

        RefreshPassthrough();
    }

    public static void Uninstall()
    {
        if (!_hook.IsNull)
        {
            PInvoke.UnhookWindowsHookEx(_hook);
            _hook = default;
        }
    }

    internal static void Attach(RemotePane pane)
    {
        // 已断开的窗格没有会话可转发键盘:不接管,挂了只会把本地击键吞掉。
        if (!pane.IsAlive)
            return;

        // 钩子可能被 Windows 按超时静默摘过(句柄失效):接管前发现没了就重装。
        if (_hook.IsNull)
            Install();

        _target = pane;
        _lastHookTick = Stopwatch.GetTimestamp();
        var source = System.Windows.PresentationSource.FromVisual(pane) as HwndSource;
        _targetHwnd = source is null ? default : new HWND(source.Handle);
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        _leftScope = true;
        _state.IsForwarded = pane.IsKeyForwarded;
        _state.Send = pane.ForwardKey;
        _state.TryBake = pane.TryBakeKey;
        _state.SyncShift = pane.SyncShiftWithPhysical;
        SeedHeldModifiers();
        AppLog.Write($"键盘托管接管: {pane.Title}");
    }

    internal static void Detach(RemotePane pane)
    {
        if (!ReferenceEquals(_target, pane))
            return;
        _target = null;
        _targetHwnd = default;
        _leftScope = true;
        _state.Pending.Clear();
        _state.UsedLocal.Clear();
        AppLog.Write($"键盘托管释放: {pane.Title}");
    }

    /// <summary>快捷键被改过之后重建直通集合(设置页保存/恢复默认都会通知)。</summary>
    internal static void RefreshPassthrough() => _passthrough = BuildRemotePassthrough();

    /// <summary>
    /// 远程窗格的直通集合:**一律空** —— 焦点在远程桌面上时所有键都归远端。
    /// 钩子活着且闸门成立时这些键到不了本地;钩子失效走 WPF 兜底时
    /// <see cref="IsPassthrough(Key, ModifierKeys)"/> 也一律判否,照样发给远端。
    /// </summary>
    internal static HashSet<(int Vk, byte Mods)> BuildRemotePassthrough() => [];

    /// <summary>这个 (虚拟键, 修饰掩码) 是不是本应用快捷键(直通本地、不发远端)。
    /// 钩子失效走 WPF 兜底时靠它区分:直通键留给本地,其余才转发远端。</summary>
    internal static bool IsPassthrough(int vk, byte mods) => _passthrough.Contains((vk, mods));

    /// <summary>WPF 口径的直通判断(钩子失效走兜底时用):按键 + 当前修饰键折成
    /// 和直通集合一致的 (vk, mods) 再比对。钩子死着时物理修饰键没被吞,
    /// Keyboard.Modifiers 是准的,不用再补 HeldModifiers。</summary>
    internal static bool IsPassthrough(Key key, ModifierKeys modifiers)
    {
        var vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0)
            return false;
        byte mods = 0;
        if ((modifiers & ModifierKeys.Control) != 0) mods |= ModCtrl;
        if ((modifiers & ModifierKeys.Alt) != 0) mods |= ModAlt;
        if ((modifiers & ModifierKeys.Shift) != 0) mods |= ModShift;
        if ((modifiers & ModifierKeys.Windows) != 0) mods |= ModWin;
        return _passthrough.Contains((vk, mods));
    }

    /// <summary>把「Ctrl+T」这类键位文本翻成 (虚拟键, 修饰掩码) 集合。</summary>
    internal static HashSet<(int Vk, byte Mods)> BuildPassthrough(IEnumerable<string> gestures)
    {
        var set = new HashSet<(int Vk, byte Mods)>();
        foreach (var text in gestures)
        {
            var gesture = AppPreferences.ParseGesture(text);
            if (gesture is null)
                continue;
            var vk = KeyInterop.VirtualKeyFromKey(gesture.Key);
            if (vk == 0)
                continue;

            byte mods = 0;
            if ((gesture.Modifiers & ModifierKeys.Control) != 0) mods |= ModCtrl;
            if ((gesture.Modifiers & ModifierKeys.Alt) != 0) mods |= ModAlt;
            if ((gesture.Modifiers & ModifierKeys.Shift) != 0) mods |= ModShift;
            if ((gesture.Modifiers & ModifierKeys.Windows) != 0) mods |= ModWin;
            set.Add((vk, mods));
        }

        return set;
    }

    /// <summary>接管焦点那一刻物理上按着的修饰键,直接记进 Pending 当已按下。</summary>
    private static void SeedHeldModifiers()
    {
        // 用左右区分的虚拟键查:左右 Shift/Ctrl/Alt 的 keysym 不同,查通用码会认错边。
        foreach (var vk in new[] { VkLShift, VkRShift, VkLCtrl, VkRCtrl, VkLAlt, VkRAlt, VkLWin, VkRWin })
        {
            if ((PInvoke.GetAsyncKeyState(vk) & 0x8000) == 0)
                continue;
            var keysym = KeysymFromHook(vk, 0, extended: false);
            if (!_state.Pending.Contains(keysym))
                _state.Pending.Add(keysym);
        }
    }

    private static LRESULT OnHook(int nCode, WPARAM wParam, LPARAM lParam)
    {
        if (nCode < 0 || _target is null)
            return PInvoke.CallNextHookEx(_hook, nCode, wParam, lParam);

        // 回调来了就是活着 —— 心跳在闸门前刷:鼠标移出窗口时钩子只放行不吞,
        // 若只在吞键时刷,静止 500ms 就会被误判成钩子已死。
        _lastHookTick = Stopwatch.GetTimestamp();

        var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);

        var injected = (info.flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_INJECTED) != 0;

        // 【注入击键也归托管】手机远控软件注进来的键一旦放行就两头落空:
        // 钩子不转发,WPF 那边看「钩子活着 + 闸门成立」又认定已被钩子处理,
        // 于是既不进远端也不给本地 —— 手机远控本机时远程窗格键盘整体失灵。
        // 默认对注入键一视同仁,只有在排障时开 TALOS_KBD_SKIP_INJECTED=1 才放行。
        if (injected && _skipInjected)
        {
            if (_trace)
                AppLog.Write($"kbd 注入跳过 vk={info.vkCode}");
            return PInvoke.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // VK_PACKET(0xE7)的 Unicode 注入换不出 keysym(ProcessKey 会放行),
        // 落到本地 WM_CHAR,由 RemotePane.OnTextInput 按字符发给远端 ——
        // 中文/表情没有键位,只能走这条。

        // 托管闸门:只有「本程序在前台 且 鼠标在窗口内」才吞键。WPF 的逻辑焦点
        // 在窗口失活后仍挂在远程窗格上,不闸的话切到别的应用打字会被全系统吞掉。
        if (!InGrabScope())
        {
            // 闸门外的击键原样放行,但要把账本和物理键盘对一遍:
            // 用户可能就在刚才这段时间里按下又松开了 Ctrl/Alt/Win。
            _leftScope = true;
            ResyncModifiers();
            return PInvoke.CallNextHookEx(_hook, nCode, wParam, lParam);
        }

        // 回到窗内后的第一键:先对一次账再处理。窗外那次修饰键抬起在回调里查物理状态
        // 可能还没生效(读到按着),靠这一步以进入窗内时的真实状态补上。
        if (_leftScope)
        {
            _leftScope = false;
            ResyncModifiers();
        }

        var swallow = ProcessKey(
            _state,
            (int)info.vkCode,
            (int)info.scanCode,
            (info.flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_EXTENDED) != 0,
            (info.flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_UP) != 0,
            _passthrough);

        if (_trace)
            AppLog.Write($"kbd vk={info.vkCode} inj={injected} up={(info.flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_UP) != 0} swallow={swallow} mods={ModsMask(_state.Pending)} fwd={_state.IsForwarded(KeysymFromHook((int)info.vkCode, (int)info.scanCode, (info.flags & KBDLLHOOKSTRUCT_FLAGS.LLKHF_EXTENDED) != 0))}");

        return swallow ? new LRESULT(1) : PInvoke.CallNextHookEx(_hook, nCode, wParam, lParam);
    }

    /// <summary>
    /// 闸门的两个条件:前台窗口是托管窗格所在的窗;光标落在该窗口矩形内。
    /// 用户把鼠标移出程序去别处打字时两者必有一个不成立,击键原样放行。
    ///
    /// 【拿不准就不吞】窗口句柄还没取到、窗格本身不可见(在别的标签页里)时一律判否:
    /// 宁可让 WPF 兜底转发,也不能「不知道在哪就全系统吞键」。
    /// </summary>
    private static bool InGrabScope()
    {
        if (_target is null || !_target.IsAlive || _targetHwnd == default)
            return false;
        if (!_target.IsVisible)
            return false;
        // 键盘焦点已经不在窗格上(弹窗、侧栏输入框、菜单抢走了焦点)时一律不吞:
        // LostKeyboardFocus 还没送到就先到的击键不能当远端的。
        if (!_target.IsKeyboardFocusWithin)
            return false;
        if (PInvoke.GetForegroundWindow() != _targetHwnd)
            return false;
        if (!PInvoke.GetCursorPos(out var pt))
            return false;
        if (!PInvoke.GetWindowRect(_targetHwnd, out var rc))
            return false;
        return pt.X >= rc.left && pt.X < rc.right && pt.Y >= rc.top && pt.Y < rc.bottom;
    }

    /// <summary>闸门当前是否成立(前台窗口 + 光标在窗内)。不成立时钩子放行击键,
    /// WPF 层看到键就得自己转发,不能按「钩子已吞」处理。</summary>
    internal static bool InScope() => _target is not null && InGrabScope();

    /// <summary>托管会记状态的修饰键 keysym(左右各四对)。</summary>
    private static readonly int[] ModifierKeysyms =
        [0xFFE1, 0xFFE2, 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC];

    /// <summary>这个 keysym 是不是托管记状态的修饰键。</summary>
    private static bool IsGrabModifier(int keysym) => Array.IndexOf(ModifierKeysyms, keysym) >= 0;

    /// <summary>这个修饰键此刻物理上还按着吗(按左右区分的虚拟键查)。</summary>
    private static bool PhysicalDown(int keysym)
    {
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
        return vk != 0 && (PInvoke.GetAsyncKeyState(vk) & 0x8000) != 0;
    }

    /// <summary>
    /// 把托管账本和物理键盘对齐。
    ///
    /// 【为什么必须对】闸门不成立(程序不在前台/鼠标在窗外)时钩子只放行、不记账 ——
    /// 用户在这段时间里按下又松开 Ctrl/Alt/Win,状态里就留下幽灵修饰键:
    /// 回到窗内敲普通字母时,直通判定会把它算成 Ctrl+T/Ctrl+W(本地新开或关掉标签),
    /// 或者把一直「按着」的 Ctrl 补发给远端(远端输入全变成组合键)。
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
    internal static bool ProcessKey(GrabState s, int vk, int scan, bool extended, bool up,
        ISet<(int Vk, byte Mods)> passthrough)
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
                    return true; // 只陪本地快捷键走过:远端不收,本地也没见过按下

                if (wasPending)
                {
                    // 单按修饰键(典型:单按 Win):补发按下+抬起,远端开始菜单能开。
                    s.Send(true, modKeysym);
                    s.Send(false, modKeysym);
                    return true;
                }

                return false; // 没头没尾的抬起(接管前按下的不在 Pending 里):放行
            }

            if (!s.Pending.Contains(modKeysym))
                s.Pending.Add(modKeysym);
            // 本地吞掉:壳看不到 Win 按下就不可能弹开始菜单;
            // WPF 那边缺的修饰键状态由 HeldModifiers 补。
            return true;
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
                return false; // 按下时是直通/未识别,抬起也放行
            s.Send(false, keysym);
            return true;
        }

        if (passthrough.Contains((vk, EffectiveMods(s))))
        {
            // 本应用快捷键:留给本地,远端不收。按着的修饰键记为「本地用过」,
            // 抬起时才不会把单按 Win 的补发逻辑误触到它身上。
            foreach (var pending in s.Pending)
                s.UsedLocal.Add(pending);
            return false;
        }

        // 字符烘进(VNC):大小写烧进 keysym,远端不收 Shift/CapsLock。
        if (s.TryBake(s, vk, scan, extended, false))
            return true;

        // 非直通:先把按着的修饰键补发下去,再发本键。
        // 补发前先对齐 Shift:烘进把可打印键的 Shift 扣下了,方向键选择还得靠远端 Shift 按着。
        s.SyncShift(s);
        foreach (var pending in s.Pending.ToArray())
        {
            s.Send(true, pending);
            s.UsedLocal.Remove(pending);
        }
        s.Pending.Clear();
        s.Send(true, keysym);
        return true;
    }

    /// <summary>Pending 里的修饰键 keysym 折成掩码,和直通集合比对用。</summary>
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
    /// 直通比对的完整掩码:Pending 之外还要算上「已补发给远端、物理上还按着」的
    /// 修饰键 —— 不然按住 Ctrl 先敲了远端 Ctrl+R(Pending 被清),再敲 Ctrl+T
    /// 就认不出直通,本地新标签变成了远端 Ctrl+T。
    /// </summary>
    private static byte EffectiveMods(GrabState s)
    {
        var mods = ModsMask(s.Pending);
        foreach (var keysym in new[] { 0xFFE1, 0xFFE2, 0xFFE3, 0xFFE4, 0xFFE9, 0xFFEA, 0xFFEB, 0xFFEC })
        {
            if (s.IsForwarded(keysym))
                mods |= ModsMask([keysym]);
        }

        return mods;
    }

    /// <summary>
    /// 钩子给的是虚拟键码,WPF 的 KeyMap 吃的是 Key:中间用 KeyInterop 桥接。
    /// 物理修饰键直接是左右区分的码(0xA0-0xA5),一步到位;
    /// 注入/UIA 给的通用码(0x10/0x11/0x12)才靠扫描码/扩展位分左右 ——
    /// 不区分的话远端永远只收到「左 Ctrl」,一些快捷键认右Ctrl 的就废了。
    /// </summary>
    internal static int KeysymFromHook(int vk, int scan, bool extended) => vk switch
    {
        VkLShift => KeyMap.ToKeysym(Key.LeftShift),
        VkRShift => KeyMap.ToKeysym(Key.RightShift),
        VkLCtrl => KeyMap.ToKeysym(Key.LeftCtrl),
        VkRCtrl => KeyMap.ToKeysym(Key.RightCtrl),
        VkLAlt => KeyMap.ToKeysym(Key.LeftAlt),
        VkRAlt => KeyMap.ToKeysym(Key.RightAlt),
        VkShift => KeyMap.ToKeysym(scan == 0x36 ? Key.RightShift : Key.LeftShift),
        VkControl => KeyMap.ToKeysym(extended ? Key.RightCtrl : Key.LeftCtrl),
        VkMenu => KeyMap.ToKeysym(extended ? Key.RightAlt : Key.LeftAlt),
        _ => KeyMap.ToKeysym(KeyInterop.KeyFromVirtualKey(vk)),
    };
}

/// <summary>托管状态机的小容器:Pending 是「按下但还没决定去向」的修饰键 keysym。</summary>
internal sealed class GrabState
{
    public List<int> Pending { get; } = [];

    /// <summary>只陪本地直通快捷键走过的修饰键:抬起时丢弃,不发给远端也不算单按。</summary>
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
