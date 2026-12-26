using System.Collections.Generic;
using System.Reflection;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Raw;
using TalosDesk.Rdp;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 键盘托管状态机:远程窗格聚焦时低层钩子吞键只发远端。
/// 钩子本身碰不了(要真键盘),这里直接喂事件序列钉语义。
/// </summary>
public class KeyboardGrabTests
{
    private const int VkTab = 0x09;
    private const int VkShift = 0x10;
    private const int VkControl = 0x11;
    private const int VkR = 0x52;
    private const int VkT = 0x54;
    private const int VkA = 0x41;
    private const int VkC = 0x43;
    private const int VkD = 0x44;
    private const int VkF = 0x46;
    private const int VkL = 0x4C;
    private const int VkV = 0x56;
    private const int VkLWin = 0x5B;

    // 物理键盘的修饰键是左右区分的码(低层钩子实际收到的),不是通用码。
    private const int VkLCtrlPhysical = 0xA2;
    private const int VkLAltPhysical = 0xA4;
    private const int VkRShiftPhysical = 0xA1;

    private const int KsShiftL = 0xFFE1;
    private const int KsCtrlL = 0xFFE3;
    private const int KsCtrlR = 0xFFE4;
    private const int KsWinL = 0xFFEB;

    /// <summary>搭一个带转发日志的状态机;IsForwarded 由日志反推,和窗格 _downKeys 同语义。</summary>
    private static (GrabState State, List<(bool Down, int Keysym)> Log) NewState()
    {
        var state = new GrabState();
        var log = new List<(bool, int)>();
        var forwarded = new HashSet<int>();
        state.IsForwarded = keysym => forwarded.Contains(keysym);
        state.Send = (down, keysym) =>
        {
            log.Add((down, keysym));
            if (down)
                forwarded.Add(keysym);
            else
                forwarded.Remove(keysym);
        };
        return (state, log);
    }

    [Fact]
    public void WinKeyComboSwallowedAndForwardedOnly()
    {
        // Win+R:本地壳不能再弹「运行」也不能弹开始菜单(Win 按下就吞),
        // 远端收到完整 Win 按下/R/R 抬起/Win 抬起。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: false));
        Assert.Empty(log);                                   // 修饰键先挂着,不转发

        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false));
        Assert.Equal([(true, KsWinL), (true, 0x72)], log);   // 补发 Win 再发 R

        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: true));
        Assert.Equal([(true, KsWinL), (true, 0x72), (false, 0x72), (false, KsWinL)], log);
    }

    [Fact]
    public void LoneWinTapForwardedToRemote()
    {
        // 【用户诉求】单按 Win:远端要能开开始菜单 —— 抬起时补发按下+抬起;
        // 本地从头到尾没见过 Win,不会弹本地开始菜单。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: false));
        Assert.Empty(log);
        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: true));
        Assert.Equal([(true, KsWinL), (false, KsWinL)], log);
    }

    [Fact]
    public void LoneCtrlTapAlsoForwarded()
    {
        var (state, log) = NewState();

        KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false);
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true));
        Assert.Equal([(true, KsCtrlL), (false, KsCtrlL)], log);
    }

    [Fact]
    public void PlainKeyForwardedOnBothEdges()
    {
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true));
        Assert.Equal([(true, 0x61), (false, 0x61)], log);
    }

    [Fact]
    public void UpOfNeverForwardedKeyPassesThrough()
    {
        // 按下时焦点不在远程(没转发),抬起时才接管 —— 不能给远端发一个没头了的抬起。
        var (state, log) = NewState();
        Assert.False(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true));
        Assert.Empty(log);
    }

    [Fact]
    public void KeysymFromHookSplitsLeftRightModifiers()
    {
        Assert.Equal(KsCtrlR, KeyboardGrab.KeysymFromHook(VkControl, 0x1D, extended: true));
        Assert.Equal(KsCtrlL, KeyboardGrab.KeysymFromHook(VkControl, 0x1D, extended: false));
        Assert.Equal(0xFFE2, KeyboardGrab.KeysymFromHook(VkShift, 0x36, extended: false));
        Assert.Equal(KsShiftL, KeyboardGrab.KeysymFromHook(VkShift, 0x2A, extended: false));
        Assert.Equal(0xFFEA, KeyboardGrab.KeysymFromHook(0x12, 0x38, extended: true));
        Assert.Equal(0x61, KeyboardGrab.KeysymFromHook(VkA, 0x1E, extended: false));
        Assert.Equal(0xFFBE, KeyboardGrab.KeysymFromHook(0x70, 0x3B, extended: false));
        // 物理键码一步到位分左右,不看扫描码/扩展位。
        Assert.Equal(KsCtrlL, KeyboardGrab.KeysymFromHook(0xA2, 0x1D, extended: false));
        Assert.Equal(KsCtrlR, KeyboardGrab.KeysymFromHook(0xA3, 0x1D, extended: false));
        Assert.Equal(KsShiftL, KeyboardGrab.KeysymFromHook(0xA0, 0x2A, extended: false));
        Assert.Equal(0xFFE2, KeyboardGrab.KeysymFromHook(0xA1, 0x36, extended: false));
        Assert.Equal(0xFFE9, KeyboardGrab.KeysymFromHook(0xA4, 0x38, extended: false));
        Assert.Equal(0xFFEA, KeyboardGrab.KeysymFromHook(0xA5, 0x38, extended: true));
    }

    [Fact]
    public void PhysicalCtrlIsModifierNotPlainKey()
    {
        // 【根因回归】物理 Ctrl 的虚拟键是 0xA2 不是 0x11:必须当修饰键挂着,
        // 不能当普通键直接转发+吞掉(那会让本地快捷键断修饰、远端收幽灵 Ctrl)。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false));
        Assert.Empty(log);

        Assert.True(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false));
        Assert.Equal([(true, KsCtrlL), (true, 0x74)], log);
    }

    [Fact]
    public void PhysicalCtrlRemoteComboStillForwarded()
    {
        // 物理 Ctrl+R:补发 Ctrl 再发 R,两边抬起都吞。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true));
        Assert.Equal([(true, KsCtrlL), (true, 0x72), (false, 0x72), (false, KsCtrlL)], log);
    }

    [Fact]
    public void PhysicalAltTabSwallowedAndForwarded()
    {
        // 物理 Alt(0xA4)+Tab:整组只发远端,本地壳不能切窗口。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLAltPhysical, 0x38, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkTab, 0x0F, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkTab, 0x0F, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLAltPhysical, 0x38, false, up: true));
        Assert.Equal([(true, 0xFFE9), (true, 0xFF09), (false, 0xFF09), (false, 0xFFE9)], log);
    }

    [Fact]
    public void PhysicalRightShiftMapsToRightKeysym()
    {
        var (state, log) = NewState();

        KeyboardGrab.ProcessKey(state, VkRShiftPhysical, 0x36, false, up: false);
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false));
        Assert.Equal([(true, 0xFFE2), (true, 0x61)], log);
    }

    [Fact]
    public void CtrlCCtrlVReachRemote()
    {
        // 物理 Ctrl(0xA2)+C/V:整组发给远端,Ctrl 先补发、两边抬起都吞。
        var (state, log) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkC, 0x2E, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkC, 0x2E, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true));

        Assert.Equal([(true, KsCtrlL), (true, 0x63), (false, 0x63), (false, KsCtrlL)], log);
    }

    [Fact]
    public void BakedKeySwallowsShiftAndRemoteNeverSeesIt()
    {
        // 【用户诉求】Shift+字母出不来大写:VNC 烘进把 'A' 烧进 keysym,
        // 远端一个 Shift 事件都收不到(那边 IME 吞一个 Shift 就翻一次中英文)。
        var (state, log) = NewState();
        state.TryBake = (s, vk, scan, ext, up) =>
        {
            if (vk != VkA)
                return false;
            if (up)
            {
                s.Send(false, 0x41);
                return true;
            }

            foreach (var mod in new[] { KsShiftL, 0xFFE2 })
                if (s.Pending.Remove(mod))
                    s.UsedLocal.Add(mod);
            s.Send(true, 0x41);
            return true;
        };

        Assert.True(KeyboardGrab.ProcessKey(state, VkShift, 0x2A, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false));
        Assert.Equal([(true, 0x41)], log);                 // 只有烘进字符,没有 Shift

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkShift, 0x2A, false, up: true));
        Assert.Equal([(true, 0x41), (false, 0x41)], log);  // Shift 抬起被丢弃,不算单按
    }

    [Fact]
    public void ShiftResyncedBeforeNonPrintableAfterBake()
    {
        // 烘进扣下了 Shift,但 Shift 还物理按着:敲方向键前必须补回远端 Shift,
        // 不然 Shift+方向键的选择丢。
        var (state, log) = NewState();
        state.TryBake = (_, vk, _, _, up) => vk == VkA && !up;
        state.SyncShift = s => s.Send(true, KsShiftL);

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, 0x25, 0x4B, false, up: false));
        Assert.Equal([(true, KsShiftL), (true, 0xFF51)], log);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ImmediateModifiersReachRemoteBeforeAnyMainKey(bool x11)
    {
        var (state, log) = NewState();
        state.DelayModifiers = false;
        foreach (var (vk, ks) in new[] { (0xA2, KsCtrlL), (0xA4, 0xFFE9), (0xA0, KsShiftL), (VkLWin, KsWinL) })
        {
            Assert.True(x11 ? KeyboardGrab.ProcessKeysym(state, ks, false)
                : KeyboardGrab.ProcessKey(state, vk, 0, false, false));
            Assert.NotEmpty(log);
            Assert.Equal((true, ks), log[^1]);
            Assert.Empty(state.Pending);
            Assert.True(x11 ? KeyboardGrab.ProcessKeysym(state, ks, true)
                : KeyboardGrab.ProcessKey(state, vk, 0, false, true));
            Assert.Equal((false, ks), log[^1]);
        }
        Assert.Equal(8, log.Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ModifierRepeatDoesNotReenterPendingButPlainRepeatSurvives(bool x11)
    {
        var (state, log) = NewState();
        bool Key(int vk, int ks, bool up) => x11 ? KeyboardGrab.ProcessKeysym(state, ks, up)
            : KeyboardGrab.ProcessKey(state, vk, 0, false, up);
        Key(VkLCtrlPhysical, KsCtrlL, false);
        Key(VkC, 0x63, false);
        Key(VkLCtrlPhysical, KsCtrlL, false);
        Assert.Empty(state.Pending);
        Key(VkC, 0x63, false);
        Key(VkC, 0x63, true);
        Key(VkLCtrlPhysical, KsCtrlL, true);
        Assert.Equal([(true, KsCtrlL), (true, 0x63), (true, 0x63), (false, 0x63), (false, KsCtrlL)], log);
    }

    [Fact]
    public void BothShiftSidesSyncWithoutDuplicateDownOrPrematureUp()
    {
        var (state, log) = NewState();
        state.SyncShift = s => KeyboardGrab.SyncShift(s, _ => false);
        KeyboardGrab.ProcessKey(state, 0xA0, 0x2A, false, false);
        KeyboardGrab.ProcessKey(state, 0xA1, 0x36, false, false);
        KeyboardGrab.ProcessKey(state, 0x25, 0x4B, true, false);
        KeyboardGrab.ProcessKey(state, 0xA0, 0x2A, false, true);
        Assert.True(state.IsForwarded(0xFFE2));
        KeyboardGrab.ProcessKey(state, 0x25, 0x4B, true, true);
        KeyboardGrab.ProcessKey(state, 0xA1, 0x36, false, true);
        Assert.Equal([(true, KsShiftL), (true, 0xFFE2), (true, 0xFF51),
            (false, KsShiftL), (false, 0xFF51), (false, 0xFFE2)], log);
    }

    [Fact]
    public void UsedLocalShiftIsHeldUntilItsOwnUp()
    {
        var (state, log) = NewState();
        state.UsedLocal.Add(0xFFE2);
        KeyboardGrab.SyncShift(state, _ => false);
        KeyboardGrab.SyncShift(state, _ => false);
        KeyboardGrab.ProcessKey(state, 0xA1, 0x36, false, true);
        Assert.Equal([(true, 0xFFE2), (false, 0xFFE2)], log);
        Assert.Empty(state.UsedLocal);
    }

    [Fact]
    public void NumPadEnterKeepsPhysicalIdentityAndSkipsBakedShiftSync()
    {
        Assert.Equal(0xFF0D, KeyboardGrab.KeysymFromHook(0x0D, 0x1C, false));
        Assert.Equal(0xFF8D, KeyboardGrab.KeysymFromHook(0x0D, 0x1C, true));
        Assert.Equal(0xFF8D, KeyMap.ToKeysym(new KeyEventArgs { Key = Key.Enter, PhysicalKey = PhysicalKey.NumPadEnter }));
        Assert.True(RdpKeymap.TryMap(0xFF8D, out var scan, out var extended));
        Assert.Equal((ushort)0x1C, scan);
        Assert.True(extended);
        var (state, log) = NewState();
        state.UsedLocal.Add(KsShiftL);
        state.SyncShift = _ => throw new InvalidOperationException("提交键不得补入烘进残留 Shift");
        KeyboardGrab.ProcessKey(state, 0x0D, 0x1C, true, false);
        KeyboardGrab.ProcessKey(state, 0x0D, 0x1C, true, true);
        Assert.Equal([(true, 0xFF8D), (false, 0xFF8D)], log);
    }

    [Fact]
    public void FrameworkFallbackUsesPendingModifiersEvenWithFreshHookHeartbeat()
    {
        WithPane((pane, session, state) =>
        {
            state.DelayModifiers = true;
            state.Pending.Add(KsCtrlL);
            Invoke(pane, "OnKeyDown", null!, new KeyEventArgs { Key = Key.C });
            Invoke(pane, "OnKeyDown", null!, new KeyEventArgs { Key = Key.C });
            Invoke(pane, "OnKeyUp", null!, new KeyEventArgs { Key = Key.C });
            Invoke(pane, "OnKeyUp", null!, new KeyEventArgs { Key = Key.LeftCtrl });
            Assert.Equal(["D:FFE3", "D:63", "D:63", "U:63", "U:FFE3"], session.Log);
        });
    }

    [Theory]
    [InlineData(KsCtrlL)]
    [InlineData(0xFFE9)]
    [InlineData(KsShiftL)]
    public void PointerPressFlushesPendingModifiersBeforeSendingMouse(int modifier)
    {
        WithPane((pane, session, state) =>
        {
            state.Pending.Add(modifier);
            Invoke(pane, "Press", 1, new Point(1, 1));
            Invoke(pane, "Release", 1, new Point(1, 1));
            Assert.Equal([$"D:{modifier:X}", "P:1", "P:0"], session.Log);
            Assert.Empty(state.Pending);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReleaseClearsAllLocalInputEvenWithoutSessionOrAfterSendFailure(bool hasSession)
    {
        WithPane((pane, session, _) =>
        {
            var keys = (HashSet<int>)PaneField("_downKeys").GetValue(pane)!;
            keys.UnionWith([KsCtrlL, 0x61]);
            var baked = (Dictionary<int, int>)PaneField("_bakedDown").GetValue(pane)!;
            baked.Add(VkA, 0x41);
            PaneField("_buttons").SetValue(pane, 1);
            if (hasSession)
                session.ThrowOnKey = true;
            else
                PaneField("_session").SetValue(pane, null);
            pane.ReleaseAllInput();
            Assert.Empty(keys);
            Assert.Empty(baked);
            Assert.Equal(0, PaneField("_buttons").GetValue(pane));
            if (hasSession)
                Assert.Equal(["U:FFE3", "U:61", "P:0"], session.Log);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClosedAndDisposedPaneReleaseBeforeDisposingAndIgnoreOldKeyUp(bool disconnect)
    {
        WithPane((pane, session, state) =>
        {
            pane.ForwardKey(true, KsCtrlL);
            state.Pending.Add(0xFFE9);
            if (disconnect)
                Invoke(pane, "OnSessionClosed", session, 0);
            else
                pane.Dispose();
            Assert.Equal(["D:FFE3", "U:FFE3", "Dispose"], session.Log);
            Assert.Empty(state.Pending);
            var next = new InputSession();
            PaneField("_session").SetValue(pane, next);
            pane.ForwardKey(false, KsCtrlL);
            Assert.Empty(next.Log);
        });
    }

    [Fact]
    public void UnicodeFallbackDoesNotDependOnHookAndPlainTextIsNotDuplicated()
    {
        WithPane((pane, session, _) =>
        {
            Invoke(pane, "OnKeyDown", null!, new KeyEventArgs { Key = Key.A });
            Invoke(pane, "OnTextInput", null!, new TextInputEventArgs { Text = "a" });
            Invoke(pane, "OnKeyUp", null!, new KeyEventArgs { Key = Key.A });
            GrabField("_target").SetValue(null, null);
            Invoke(pane, "OnKeyDown", null!, new KeyEventArgs { Key = Key.None });
            Invoke(pane, "OnTextInput", null!, new TextInputEventArgs { Text = "中é" });
            Assert.Equal(["D:61", "U:61", "T:中é"], session.Log);
        });
    }

    [Fact]
    public void FrameworkKeyUpKeepsPreviouslyBakedIdentity()
    {
        WithPane((pane, session, state) =>
        {
            state.TryBake = (s, vk, _, _, up) =>
            {
                if (vk != VkA)
                    return false;
                s.Send(!up, 0x41);
                return true;
            };
            KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, false);
            Invoke(pane, "OnKeyUp", null!, new KeyEventArgs { Key = Key.A });
            Assert.Equal(["D:41", "U:41"], session.Log);
        });
    }

    [Fact]
    public void ReconnectReleasesOldInputBeforeOpeningReplacement()
    {
        WithPane((pane, session, state) =>
        {
            pane.ForwardKey(true, KsCtrlL);
            state.Pending.Add(KsShiftL);
            pane.Reconnect(); // _open 是纯抛错委托,不会建立连接。
            Assert.Equal(["D:FFE3", "U:FFE3", "Dispose"], session.Log);
            Assert.Empty(state.Pending);
            Assert.False(KeyboardGrab.IsAttached(pane));
        });
    }

    [Fact]
    public void TopLevelDeactivationClearsInputEvenWhenLogicalFocusRemains()
    {
        WithPane((pane, session, state) =>
        {
            pane.ForwardKey(true, 0x61);
            state.Pending.Add(KsCtrlL);
            state.UsedLocal.Add(KsShiftL);
            Assert.True((KeyboardGrab.HeldModifiers & KeyModifiers.Shift) != 0);
            typeof(KeyboardGrab).GetMethod("OnWindowDeactivated", BindingFlags.Static | BindingFlags.NonPublic)!
                .Invoke(null, [null, EventArgs.Empty]);
            Assert.Equal(["D:61", "U:61"], session.Log);
            Assert.Empty(state.Pending);
            Assert.Empty(state.UsedLocal);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void WheelFlushesCtrlAndKeepsManagedShiftHorizontalGesture(bool shift)
    {
        WithPane((pane, session, state) =>
        {
            var mod = shift ? KsShiftL : KsCtrlL;
            state.Pending.Add(mod);
            var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
            var args = new PointerWheelEventArgs(pane, pointer, pane, new Point(1, 1), 0,
                new PointerPointProperties(), KeyModifiers.None, new Vector(0, 1));
            Invoke(pane, "OnPointerWheelChanged", null!, args);
            Assert.Equal([$"D:{mod:X}", shift ? "H:120" : "W:120"], session.Log);
        });
    }

    [Fact]
    public void LocalShiftRightMenuAndMiddlePanNeverSendRemoteMouse()
    {
        WithPane((pane, session, state) =>
        {
            state.Pending.Add(KsShiftL);
            var pointer = new Avalonia.Input.Pointer(1, PointerType.Mouse, true);
            var right = new PointerPressedEventArgs(pane, pointer, pane, new Point(1, 1), 0,
                new PointerPointProperties(RawInputModifiers.RightMouseButton, PointerUpdateKind.RightButtonPressed),
                KeyModifiers.None, 1);
            Invoke(pane, "OnPointerPressed", null!, right);
            var middle = new PointerPressedEventArgs(pane, pointer, pane, new Point(1, 1), 0,
                new PointerPointProperties(RawInputModifiers.MiddleMouseButton, PointerUpdateKind.MiddleButtonPressed),
                KeyModifiers.None, 1);
            Invoke(pane, "OnPointerPressed", null!, middle);
            Assert.Empty(session.Log);
        });
    }

    private static FieldInfo PaneField(string name) => typeof(RemotePane).GetField(name,
        BindingFlags.Instance | BindingFlags.NonPublic)!;
    private static FieldInfo GrabField(string name) => typeof(KeyboardGrab).GetField(name,
        BindingFlags.Static | BindingFlags.NonPublic)!;
    private static void Invoke(RemotePane pane, string name, params object[] args) => typeof(RemotePane)
        .GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)!.Invoke(pane, args);

    private static void WithPane(Action<RemotePane, InputSession, GrabState> action) => AvaloniaUi.Run(() =>
    {
        using var pane = new RemotePane("输入回归", "", (_, _) => throw new InvalidOperationException("禁止建立网络连接"));
        var session = new InputSession();
        PaneField("_session").SetValue(pane, session);
        PaneField("_started").SetValue(pane, true);
        PaneField("_width").SetValue(pane, 4);
        PaneField("_height").SetValue(pane, 4);
        PaneField("_appliedScaleX").SetValue(pane, 1d);
        PaneField("_appliedScaleY").SetValue(pane, 1d);
        var state = (GrabState)GrabField("_state").GetValue(null)!;
        var oldTarget = GrabField("_target").GetValue(null);
        var oldTick = GrabField("_lastHookTick").GetValue(null);
        var oldSend = state.Send;
        var oldForwarded = state.IsForwarded;
        var oldSync = state.SyncShift;
        var oldBake = state.TryBake;
        var oldDelay = state.DelayModifiers;
        var oldPending = state.Pending.ToArray();
        var oldLocal = state.UsedLocal.ToArray();
        try
        {
            state.Pending.Clear();
            state.UsedLocal.Clear();
            state.Send = pane.ForwardKey;
            state.IsForwarded = pane.IsKeyForwarded;
            state.SyncShift = _ => { };
            state.TryBake = (_, _, _, _, _) => false;
            state.DelayModifiers = false;
            GrabField("_target").SetValue(null, pane);
            // 不安装真实 OS 钩子,只制造近期心跳验证兜底事件不能依此丢弃。
            GrabField("_lastHookTick").SetValue(null, System.Diagnostics.Stopwatch.GetTimestamp());
            action(pane, session, state);
        }
        finally
        {
            pane.ReleaseAllInput();
            GrabField("_target").SetValue(null, oldTarget);
            GrabField("_lastHookTick").SetValue(null, oldTick);
            state.Send = oldSend;
            state.IsForwarded = oldForwarded;
            state.SyncShift = oldSync;
            state.TryBake = oldBake;
            state.DelayModifiers = oldDelay;
            state.Pending.Clear();
            state.Pending.AddRange(oldPending);
            state.UsedLocal.Clear();
            state.UsedLocal.UnionWith(oldLocal);
        }
    });

    private sealed class InputSession : IRemoteSession
    {
        public List<string> Log { get; } = [];
        public bool ThrowOnKey { get; set; }
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 4;
        public int Height => 4;
        public void Dispose() => Log.Add("Dispose");
        public void RequestFullUpdate() { }
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym)
        {
            Log.Add($"{(down ? 'D' : 'U')}:{keysym:X}");
            if (ThrowOnKey)
                throw new InvalidOperationException("模拟会话发送失败");
        }
        public void SendPointer(int x, int y, int buttons) => Log.Add($"P:{buttons}");
        public void SendWheel(int x, int y, int buttons, int delta) => Log.Add($"W:{delta}");
        public void SendHWheel(int x, int y, int buttons, int delta) => Log.Add($"H:{delta}");
        public void SendText(string text) => Log.Add($"T:{text}");
    }

    [Fact]
    public void ModsMaskFoldsPendingModifiers()
    {
        Assert.Equal((byte)(1 | 4 | 2), KeyboardGrab.ModsMask([KsCtrlR, KsShiftL, 0xFFE9]));
        Assert.Equal((byte)8, KeyboardGrab.ModsMask([0xFFEB]));
        Assert.Equal((byte)0, KeyboardGrab.ModsMask([0x61]));
    }
}
