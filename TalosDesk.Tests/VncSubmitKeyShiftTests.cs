using System.Collections.Generic;
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 提交类键(回车 / Esc)的 Shift 补发:Avalonia 壳的 <see cref="KeyboardGrab.ProcessKey"/> 状态机。
///
/// 输密码最容易踩这条:按 Shift → 敲大写字母被烘进消费(Shift 从 Pending 挪进 UsedLocal)
/// → Shift 还没松干净就按回车。旧实现在这里查物理键盘(GetAsyncKeyState),钩子吞键后读到的
/// 状态不可靠,于是给远端补了一个 Shift —— 远端收到 Shift+回车,锁屏密码框不提交。
/// 现在提交类键跳过对齐,只认 Pending 里新鲜按下的 Shift。
/// </summary>
public class VncSubmitKeyShiftTests
{
    private const int VkReturn = 0x0D;
    private const int VkEscape = 0x1B;
    private const int VkTab = 0x09;
    private const int VkLShiftPhysical = 0xA0;
    private const int VkW = 0x57;

    private const int KsReturn = 0xFF0D;
    private const int KsEscape = 0xFF1B;
    private const int KsTab = 0xFF09;
    private const int KsShiftL = 0xFFE1;

    /// <summary>
    /// 搭一个带转发日志的状态机;IsForwarded 由日志反推,与窗格 _downKeys 同语义。
    /// SyncShift 的调用次数单独记账 —— 「跳过对齐」这条改动要能直接钉住。
    /// </summary>
    private static (GrabState State, List<(bool Down, int Keysym)> Log, List<int> SyncCalls) NewState(
        Func<GrabState, int, int, bool, bool, bool>? bake = null)
    {
        var state = new GrabState();
        var log = new List<(bool, int)>();
        var forwarded = new HashSet<int>();
        var syncCalls = new List<int>();

        state.IsForwarded = keysym => forwarded.Contains(keysym);
        state.Send = (down, keysym) =>
        {
            log.Add((down, keysym));
            if (down)
                forwarded.Add(keysym);
            else
                forwarded.Remove(keysym);
        };
        state.SyncShift = _ => syncCalls.Add(0);
        state.TryBake = bake ?? ((_, _, _, _, _) => false);

        return (state, log, syncCalls);
    }

    [Fact]
    public void EnterAfterBakedPasswordDoesNotCarryShift()
    {
        // Shift 按下 → 敲 W 被烘进消费(Shift 从 Pending 挪进 UsedLocal)→ 回车。
        // 远端只该收到干净的回车:烘进留下的残留不代表用户想按组合键。
        var (state, log, syncCalls) = NewState((s, vk, _, _, up) =>
        {
            if (vk != VkW)
                return false;
            if (!up)
            {
                s.Pending.Remove(KsShiftL);
                s.UsedLocal.Add(KsShiftL);
            }
            return true;
        });

        Assert.True(KeyboardGrab.ProcessKey(state, VkLShiftPhysical, 0x2A, false, up: false));
        Assert.Empty(log);                                   // 修饰键先挂着,不转发

        Assert.True(KeyboardGrab.ProcessKey(state, VkW, 0x11, false, up: false));
        Assert.Empty(log);                                   // 烘进自己发字符,远端不收 Shift

        Assert.True(KeyboardGrab.ProcessKey(state, VkReturn, 0x1C, false, up: false));
        Assert.Equal([(true, KsReturn)], log);
        Assert.Empty(syncCalls);                             // 提交键不查物理态
    }

    [Fact]
    public void FreshShiftBeforeEnterStillForwarded()
    {
        // 明确想要 Shift+回车(远程编辑器换行):Pending 里挂着新鲜按下的 Shift,照旧补发。
        var (state, log, _) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkLShiftPhysical, 0x2A, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkReturn, 0x1C, false, up: false));

        Assert.Equal([(true, KsShiftL), (true, KsReturn)], log);
    }

    [Fact]
    public void EscapeSkipsShiftSyncToo()
    {
        // Esc 与回车同属提交类键:远端 Shift+Esc 没有意义,不该被补发的 Shift 污染。
        var (state, log, syncCalls) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkEscape, 0x01, false, up: false));
        Assert.Equal([(true, KsEscape)], log);
        Assert.Empty(syncCalls);
    }

    [Fact]
    public void NonSubmitKeysKeepShiftSync()
    {
        // Shift+方向键选择靠 SyncShift 对齐远端 Shift:非提交键不能一起跳过。
        var (state, log, syncCalls) = NewState();

        Assert.True(KeyboardGrab.ProcessKey(state, VkTab, 0x0F, false, up: false));
        Assert.Equal([(true, KsTab)], log);
        Assert.Single(syncCalls);
    }

    [Fact]
    public void EnterAfterBakedShiftReleasedStaysClean()
    {
        // 烘进消费完 Shift 后用户把它松开:UsedLocal 清掉,回车依然干净。
        var (state, log, _) = NewState((s, vk, _, _, up) =>
        {
            if (vk != VkW)
                return false;
            if (!up)
            {
                s.Pending.Remove(KsShiftL);
                s.UsedLocal.Add(KsShiftL);
            }
            return true;
        });

        Assert.True(KeyboardGrab.ProcessKey(state, VkLShiftPhysical, 0x2A, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkW, 0x11, false, up: false));
        Assert.True(KeyboardGrab.ProcessKey(state, VkLShiftPhysical, 0x2A, false, up: true));
        Assert.True(KeyboardGrab.ProcessKey(state, VkReturn, 0x1C, false, up: false));

        Assert.Equal([(true, KsReturn)], log);
    }
}
