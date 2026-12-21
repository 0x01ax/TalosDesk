using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// FastPath 更新解析/分片重组/压缩保护,以及能力集里 Sound/Input 两个能力集的字节摆法。
/// 分片不拼回去就会拿半帧去上位图解码;压缩位非 0 的载荷直接当位图解会花屏 ——
/// 这里把「该拼的拼、该丢的丢」钉成行为。
/// </summary>
public class RdpFastPathTests
{
    // ---- ParseUpdates ----

    [Fact]
    public void ParseUpdatesSplitsHeaderSizeAndPayload()
    {
        var payload = new byte[]
        {
            0x03, 0x02, 0x00, 0xAA, 0xBB,                 // Synchronize,SINGLE,2 字节
            0x01, 0x01, 0x00, 0x55,                       // Bitmap,SINGLE,1 字节
        };

        var updates = RdpFastPath.ParseUpdates(payload);

        Assert.Equal(2, updates.Count);
        Assert.Equal(RdpFastPath.UpdateTypeSynchronize, updates[0].UpdateCode);
        Assert.Equal(RdpFastPath.FragmentSingle, updates[0].Fragment);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, updates[0].Data);
        Assert.False(updates[0].Compressed);

        Assert.Equal(RdpFastPath.UpdateTypeBitmap, updates[1].UpdateCode);
        Assert.Equal(new byte[] { 0x55 }, updates[1].Data);
    }

    [Fact]
    public void CompressedUpdateCarriesFlagsByteAndIsMarkedCompressed()
    {
        // updateHeader 高 2 位 = 0x2 → 后面多一个 compressionFlags 字节,size 在它之后。
        var payload = new byte[] { 0x81, 0x20, 0x01, 0x00, 0x7E };

        var update = Assert.Single(RdpFastPath.ParseUpdates(payload));

        Assert.Equal(RdpFastPath.UpdateTypeBitmap, update.UpdateCode);
        Assert.Equal(RdpFastPath.FragmentSingle, update.Fragment);
        Assert.True(update.Compressed);
        Assert.Equal(new byte[] { 0x7E }, update.Data);
    }

    [Fact]
    public void ParseUpdatesStopsOnTruncatedTail()
    {
        // 第二条声明 10 字节,实际只剩 2 字节:不能切个半截出去
        var payload = new byte[] { 0x01, 0x01, 0x00, 0xAA, 0x01, 0x0A, 0x00, 0xBB, 0xCC };

        var updates = RdpFastPath.ParseUpdates(payload);

        Assert.Single(updates);
        Assert.Equal(new byte[] { 0xAA }, updates[0].Data);
    }

    // ---- RdpFastPathReassembler ----

    [Fact]
    public void SingleUpdatePassesThroughUnchanged()
    {
        var reassembler = new RdpFastPathReassembler();
        var single = new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentSingle, [1, 2, 3]);

        var result = reassembler.Push([single]);

        var only = Assert.Single(result);
        Assert.Equal(single.Data, only.Data);
        Assert.Equal(RdpFastPath.UpdateTypeBitmap, only.UpdateCode);
        Assert.Equal(RdpFastPath.FragmentSingle, only.Fragment);
        Assert.False(reassembler.HasPending);
    }

    [Fact]
    public void FirstNextLastFragmentsGlueIntoOneUpdate()
    {
        var reassembler = new RdpFastPathReassembler();

        Assert.Empty(reassembler.Push(
        [
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1, 2]),
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentNext, [3, 4]),
        ]));
        Assert.True(reassembler.HasPending);

        var result = reassembler.Push(
        [
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentLast, [5]),
        ]);

        var only = Assert.Single(result);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 5 }, only.Data);
        Assert.Equal(RdpFastPath.UpdateTypeBitmap, only.UpdateCode);
        Assert.Equal(RdpFastPath.FragmentSingle, only.Fragment);
        Assert.False(reassembler.HasPending);
        Assert.Equal(0, reassembler.DroppedFragments);
        Assert.Equal(0, reassembler.DroppedCompressed);
    }

    [Fact]
    public void FragmentsSplitAcrossPdusAreReassembled()
    {
        // 同一 PDU 里 FIRST/LAST,跨 PDU 才拼完:FIRST 单独一帧,PUSH 不吐东西
        var reassembler = new RdpFastPathReassembler();

        Assert.Empty(reassembler.Push(
            RdpFastPath.ParseUpdates([0x21, 0x02, 0x00, 0x10, 0x11])));

        var result = reassembler.Push(
            RdpFastPath.ParseUpdates([0x11, 0x02, 0x00, 0x20, 0x21]));

        var only = Assert.Single(result);
        Assert.Equal(new byte[] { 0x10, 0x11, 0x20, 0x21 }, only.Data);
    }

    [Fact]
    public void OrphanNextOrLastIsDroppedAndCounted()
    {
        var reassembler = new RdpFastPathReassembler();

        Assert.Empty(reassembler.Push(
        [
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentNext, [1]),
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentLast, [2]),
        ]));

        Assert.Equal(2, reassembler.DroppedFragments);
        Assert.False(reassembler.HasPending);
    }

    [Fact]
    public void FragmentOfAnotherUpdateTypeIsDropped()
    {
        var reassembler = new RdpFastPathReassembler();

        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1])]);
        // 代码对不上:不能把指针数据拼到位图后面
        Assert.Empty(reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeLargePointer, RdpFastPath.FragmentNext, [2])]));
        Assert.Equal(1, reassembler.DroppedFragments);

        // 原来的半截还在,接着来的同代码末片仍能收尾
        var result = reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentLast, [3])]);
        Assert.Equal(new byte[] { 1, 3 }, Assert.Single(result).Data);
    }

    [Fact]
    public void CompressedUpdateIsDroppedAndDiscardsPendingFragments()
    {
        var reassembler = new RdpFastPathReassembler();

        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1, 2])]);
        Assert.True(reassembler.HasPending);

        var result = reassembler.Push(
        [
            new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentSingle, [9, 9], Compressed: true),
        ]);

        Assert.Empty(result);
        Assert.Equal(1, reassembler.DroppedCompressed);
        Assert.Equal(1, reassembler.DroppedFragments);
        Assert.False(reassembler.HasPending);
    }

    [Fact]
    public void NewFirstFragmentDiscardsTheUnfinishedOne()
    {
        var reassembler = new RdpFastPathReassembler();

        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1, 2])]);
        // 上一轮丢了末片(服务端被打断),新开一轮时旧的不能混进来
        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [3])]);
        Assert.Equal(1, reassembler.DroppedFragments);

        var result = reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentLast, [4])]);
        Assert.Equal(new byte[] { 3, 4 }, Assert.Single(result).Data);
    }

    [Fact]
    public void SingleUpdateWhilePendingDropsThePendingFragments()
    {
        var reassembler = new RdpFastPathReassembler();

        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1])]);
        var result = reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentSingle, [7])]);

        Assert.Equal(new byte[] { 7 }, Assert.Single(result).Data);
        Assert.Equal(1, reassembler.DroppedFragments);
        Assert.False(reassembler.HasPending);
    }

    [Fact]
    public void ResetThrowsAwayHalfAssembledUpdate()
    {
        var reassembler = new RdpFastPathReassembler();
        reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentFirst, [1])]);

        reassembler.Reset();

        Assert.False(reassembler.HasPending);
        Assert.Empty(reassembler.Push([new FastPathUpdate(RdpFastPath.UpdateTypeBitmap, RdpFastPath.FragmentLast, [2])]));
    }

    // ---- 能力集:Sound / Input ----

    [Fact]
    public void CapabilitySetsStayInOrderAndSoundIsOffByDefault()
    {
        var sets = ParseSets(RdpCapabilities.BuildCapabilitySets(1024, 768));

        Assert.Equal(
            new ushort[] { 1, 2, 3, 13, 8, 9, 14, 5, 7, 12 },
            sets.Select(s => s.Type).ToArray());

        var sound = sets.Single(s => s.Type == 12);
        // Sound(8 字节):type + length + soundFlags + pad2OctetsA,默认全 0
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, sound.Body);
    }

    [Fact]
    public void SoundCapabilityAdvertisesBeepsFlagWhenEnabled()
    {
        var enabled = ParseSets(RdpCapabilities.BuildCapabilitySets(1024, 768, soundEnabled: true));
        var sound = enabled.Single(s => s.Type == 12);

        Assert.Equal(4, sound.Body.Length);
        // soundFlags = SOUND_BEEPS_FLAG(0x0001)
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, sound.Body);

        var disabled = ParseSets(RdpCapabilities.BuildCapabilitySets(1024, 768, soundEnabled: false));
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, disabled.Single(s => s.Type == 12).Body);
    }

    [Fact]
    public void ConfirmActiveCarriesSoundCapabilityMatchingTheFlag()
    {
        var off = RdpCapabilities.BuildConfirmActive(1, 2, 3, 1024, 768, 4, soundEnabled: false);
        var on = RdpCapabilities.BuildConfirmActive(1, 2, 3, 1024, 768, 4, soundEnabled: true);

        // 只改 soundFlags,长度与其它能力集不变
        Assert.Equal(off.Length, on.Length);
        var offSets = ParseConfirmCapabilitySets(off);
        var onSets = ParseConfirmCapabilitySets(on);
        Assert.Equal(10, offSets.Count);
        Assert.Equal(10, onSets.Count);
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, offSets.Single(s => s.Type == 12).Body);
        Assert.Equal(new byte[] { 0x01, 0x00, 0, 0 }, onSets.Single(s => s.Type == 12).Body);
        Assert.Equal(offSets.Where(s => s.Type != 12).Select(s => s.Body),
            onSets.Where(s => s.Type != 12).Select(s => s.Body));
    }

    [Fact]
    public void InputCapabilityKeepsFastPathInputFlag()
    {
        var input = ParseSets(RdpCapabilities.BuildCapabilitySets(1024, 768)).Single(s => s.Type == 13);

        // 88 字节:头 4 以外的正文 84 字节
        Assert.Equal(84, input.Body.Length);
        // inputFlags 紧跟头之后,0x037D 含 FASTPATH_INPUT(0x0008)
        var flags = (ushort)(input.Body[0] | (input.Body[1] << 8));
        Assert.Equal(RdpDiagnostics.InputFlagsOverride ?? 0x037D, flags);
        Assert.True((flags & 0x0008) != 0);
    }

    // ---- 辅助 ----

    private static List<(ushort Type, byte[] Body)> ParseSets(byte[] caps)
    {
        var sets = new List<(ushort, byte[])>();
        var pos = 0;
        while (pos + 4 <= caps.Length)
        {
            var type = (ushort)(caps[pos] | (caps[pos + 1] << 8));
            var length = caps[pos + 2] | (caps[pos + 3] << 8);
            Assert.True(length >= 4, $"能力集 type={type} 长度 {length}");
            sets.Add((type, caps[(pos + 4)..(pos + length)]));
            pos += length;
        }
        Assert.Equal(caps.Length, pos);
        return sets;
    }

    private static List<(ushort Type, byte[] Body)> ParseConfirmCapabilitySets(byte[] pdu)
    {
        // Confirm Active:shareControlHeader(6) + shareId(4) + originatorId(2)
        // + lengthSourceDescriptor(2) + lengthCombinedCapabilities(2) + sourceDescriptor
        // + numberCapabilities(2) + pad2Octets(2) + 能力集
        var pos = 6 + 4 + 2;
        var sdLen = pdu[pos] | (pdu[pos + 1] << 8);
        var combined = pdu[pos + 2] | (pdu[pos + 3] << 8);
        pos += 4 + sdLen;
        var count = pdu[pos] | (pdu[pos + 1] << 8);
        pos += 4;
        var end = pos + combined - 4;
        Assert.True(end <= pdu.Length);

        var sets = new List<(ushort, byte[])>();
        while (pos + 4 <= end)
        {
            var type = (ushort)(pdu[pos] | (pdu[pos + 1] << 8));
            var length = pdu[pos + 2] | (pdu[pos + 3] << 8);
            Assert.True(length >= 4);
            sets.Add((type, pdu[(pos + 4)..(pos + length)]));
            pos += length;
        }
        Assert.Equal(count, sets.Count);
        return sets;
    }
}
