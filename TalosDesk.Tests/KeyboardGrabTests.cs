using System.Collections.Generic;
using System.Windows.Input;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 键盘托管状态机:远程窗格聚焦时低层钩子吞键只发远端,本应用快捷键直通本地。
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
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: false, passthrough));
        Assert.Empty(log);                                   // 修饰键先挂着,不转发

        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false, passthrough));
        Assert.Equal([(true, KsWinL), (true, 0x72)], log);   // 补发 Win 再发 R

        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: true, passthrough));
        Assert.Equal([(true, KsWinL), (true, 0x72), (false, 0x72), (false, KsWinL)], log);
    }

    [Fact]
    public void LoneWinTapForwardedToRemote()
    {
        // 【用户诉求】单按 Win:远端要能开开始菜单 —— 抬起时补发按下+抬起;
        // 本地从头到尾没见过 Win,不会弹本地开始菜单。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: false, passthrough));
        Assert.Empty(log);
        Assert.True(KeyboardGrab.ProcessKey(state, VkLWin, 0x5B, false, up: true, passthrough));
        Assert.Equal([(true, KsWinL), (false, KsWinL)], log);
    }

    [Fact]
    public void LoneCtrlTapAlsoForwarded()
    {
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false, passthrough);
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true, passthrough));
        Assert.Equal([(true, KsCtrlL), (false, KsCtrlL)], log);
    }

    [Fact]
    public void AppShortcutStaysLocalAndRemoteStaysClean()
    {
        // Ctrl+T 是本地新建标签:钩子放行 T,远端一个字节都不收(连幽灵 Ctrl 都没有)。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkControl, 0x1D, false, up: false, passthrough));
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false, passthrough));
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: true, passthrough));
        // 只陪本地快捷键走过的 Ctrl:抬起丢弃,不算单按、不发给远端。
        Assert.True(KeyboardGrab.ProcessKey(state, VkControl, 0x1D, false, up: true, passthrough));
        Assert.Empty(log);
    }

    [Fact]
    public void ModifierHeldAcrossPassthroughStillFlushedForNextRemoteKey()
    {
        // Ctrl 按住:先敲了直通的 T(本地),再敲 R —— R 是远端的,Ctrl 必须跟着补发,
        // 不能因为中间路过一次直通就把按着的修饰键忘掉。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        KeyboardGrab.ProcessKey(state, VkControl, 0x1D, false, up: false, passthrough);
        KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false, passthrough);
        Assert.Empty(log);

        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false, passthrough));
        Assert.Equal([(true, KsCtrlL), (true, 0x72)], log);
    }

    [Fact]
    public void PassthroughStillRecognizedAfterModifierFlushedToRemote()
    {
        // 按住 Ctrl 先敲远端 Ctrl+R(Ctrl 已补发、Pending 被清),再敲 Ctrl+T
        // 仍要认得出直通:本地新标签,远端不收 T。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        KeyboardGrab.ProcessKey(state, VkControl, 0x1D, false, up: false, passthrough);
        KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false, passthrough);
        KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: true, passthrough);

        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false, passthrough));
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: true, passthrough));
        Assert.Equal([(true, KsCtrlL), (true, 0x72), (false, 0x72)], log);
    }

    [Fact]
    public void PlainKeyForwardedOnBothEdges()
    {
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true, passthrough));
        Assert.Equal([(true, 0x61), (false, 0x61)], log);
    }

    [Fact]
    public void UpOfNeverForwardedKeyPassesThrough()
    {
        // 按下时焦点不在远程(没转发),抬起时才接管 —— 不能给远端发一个没头了的抬起。
        var (state, log) = NewState();
        Assert.False(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true, KeyboardGrab.BuildPassthrough([])));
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
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false, passthrough));
        Assert.Empty(log);

        // Ctrl+T 直通:本地新标签,远端一个字节不收。
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false, passthrough));
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true, passthrough));
        Assert.Empty(log);
    }

    [Fact]
    public void PhysicalCtrlRemoteComboStillForwarded()
    {
        // 物理 Ctrl+R(非直通):补发 Ctrl 再发 R,两边抬起都吞。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkR, 0x13, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true, passthrough));
        Assert.Equal([(true, KsCtrlL), (true, 0x72), (false, 0x72), (false, KsCtrlL)], log);
    }

    [Fact]
    public void PhysicalAltTabSwallowedAndForwarded()
    {
        // 物理 Alt(0xA4)+Tab:整组只发远端,本地壳不能切窗口。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLAltPhysical, 0x38, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkTab, 0x0F, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkTab, 0x0F, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLAltPhysical, 0x38, false, up: true, passthrough));
        Assert.Equal([(true, 0xFFE9), (true, 0xFF09), (false, 0xFF09), (false, 0xFFE9)], log);
    }

    [Fact]
    public void PhysicalRightShiftMapsToRightKeysym()
    {
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        KeyboardGrab.ProcessKey(state, VkRShiftPhysical, 0x36, false, up: false, passthrough);
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false, passthrough));
        Assert.Equal([(true, 0xFFE2), (true, 0x61)], log);
    }

    [Fact]
    public void BuildPassthroughTurnsGestureTextIntoVkAndMask()
    {
        var set = KeyboardGrab.BuildPassthrough(["Ctrl+Shift+Tab", "Alt+Shift+D", "Ctrl+,"]);
        Assert.Contains((VkTab, (byte)(1 | 4)), set);
        Assert.Contains((VkD, (byte)(2 | 4)), set);
        Assert.Contains((0xBC, (byte)1), set);
        Assert.DoesNotContain((VkT, (byte)1), set);
    }

    [Fact]
    public void RemotePaneForwardsEveryAppShortcut()
    {
        // 【用户主诉回归 + 远端优先】焦点在远程桌面上时本应用快捷键一个都不直通:
        // Ctrl+C/V/L/F 与 Ctrl+T/W/K 这些组合全部发给远端(远端优先,本地动作不触发)。
        KeyboardGrab.RefreshPassthrough();

        Assert.Empty(KeyboardGrab.BuildRemotePassthrough());
        Assert.False(KeyboardGrab.IsPassthrough(VkC, 1));   // term.copy   Ctrl+C
        Assert.False(KeyboardGrab.IsPassthrough(VkV, 1));   // term.paste  Ctrl+V
        Assert.False(KeyboardGrab.IsPassthrough(VkL, 1));   // term.clear  Ctrl+L
        Assert.False(KeyboardGrab.IsPassthrough(VkF, 1));   // pane.search Ctrl+F
        Assert.False(KeyboardGrab.IsPassthrough(VkT, 1));   // tab.new     Ctrl+T
        // 钩子失效走 WPF 兜底时也是同一份空集合。
        Assert.False(KeyboardGrab.IsPassthrough(Key.C, ModifierKeys.Control));
    }

    [Fact]
    public void CtrlCCtrlVReachRemoteWhenNotPassthrough()
    {
        // 物理 Ctrl(0xA2)+C/V:不在直通集合里就得整组发给远端,Ctrl 先补发、两边抬起都吞。
        var (state, log) = NewState();
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkC, 0x2E, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkC, 0x2E, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLCtrlPhysical, 0x1D, false, up: true, passthrough));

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
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkShift, 0x2A, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false, passthrough));
        Assert.Equal([(true, 0x41)], log);                 // 只有烘进字符,没有 Shift

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: true, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, VkShift, 0x2A, false, up: true, passthrough));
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
        var passthrough = KeyboardGrab.BuildPassthrough([]);

        Assert.True(KeyboardGrab.ProcessKey(state, VkA, 0x1E, false, up: false, passthrough));
        Assert.True(KeyboardGrab.ProcessKey(state, 0x25, 0x4B, false, up: false, passthrough));
        Assert.Equal([(true, KsShiftL), (true, 0xFF51)], log);
    }

    [Fact]
    public void BakeRunsAfterPassthroughSoLocalShortcutsWin()
    {
        // 直通快捷键优先于烘进:Ctrl+T 还是本地新标签,烘进不能截胡。
        var (state, log) = NewState();
        var baked = false;
        state.TryBake = (_, vk, _, _, _) => { baked = vk == VkT; return baked; };
        var passthrough = KeyboardGrab.BuildPassthrough(["Ctrl+T"]);

        KeyboardGrab.ProcessKey(state, VkControl, 0x1D, false, up: false, passthrough);
        Assert.False(KeyboardGrab.ProcessKey(state, VkT, 0x14, false, up: false, passthrough));
        Assert.False(baked);
        Assert.Empty(log);
    }
}
