using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// GFX 探针的报文形状。这条能力协商是手拼的,错一个字节服务端就静默 ——
/// 所以拿 golden 把布局钉住:改字段顺序、改长度口径,这里必须红。
///
/// 口径(MS-RDPEGFX):
///   RDPGFX_HEADER  = cmdId(2) | flags(2) | length(4),length 含头
///   CAPS_ADVERTISE = header | capsSetCount(2) | [version(4) | capsDataLength(4) | flags(4)]*
/// </summary>
public class RdpGfxProbeTests
{
    [Fact]
    public void CapsAdvertiseHasTheSpecLayout()
    {
        var pdu = RdpGfxProbe.BuildCapsAdvertise();

        // 8 字节头 + 2 字节套数 + 两套各 12 字节
        Assert.Equal(34, pdu.Length);

        Assert.Equal(0x12, pdu[0]);          // cmdId = CAPS_ADVERTISE(小端低字节)
        Assert.Equal(0x00, pdu[1]);
        Assert.Equal(0x00, pdu[2]);          // flags 必须为 0
        Assert.Equal(0x00, pdu[3]);
        Assert.Equal(34u, BitConverter.ToUInt32(pdu, 4));   // length 含这 8 字节头

        Assert.Equal(2, BitConverter.ToUInt16(pdu, 8));     // capsSetCount

        // 第一套:8.0
        Assert.Equal(0x00080004u, BitConverter.ToUInt32(pdu, 10));
        Assert.Equal(4u, BitConverter.ToUInt32(pdu, 14));   // capsDataLength
        Assert.Equal(0u, BitConverter.ToUInt32(pdu, 18));   // 不用 thin client

        // 第二套:10.3,flags=0x20 即「明说禁用 AVC(AVC_DISABLED)」
        //
        // 【为什么不是 0】规范 2.2.3.6:10.3 档上不置 AVC_DISABLED,
        // 客户端就等于正式承诺「我能解 H.264」。我们 AVC420 之外不支持,
        // 承诺了做不到的事,服务端真发过来时那几块矩形就会空着。
        // 所以默认报 0x20,明确告诉服务端「别发 H.264」。
        Assert.Equal(0x000A0301u, BitConverter.ToUInt32(pdu, 22));
        Assert.Equal(4u, BitConverter.ToUInt32(pdu, 26));
        Assert.Equal(0x20u, BitConverter.ToUInt32(pdu, 30));
    }

    [Fact]
    public void AvcSwitchAdvertisesThe420CapableSets()
    {
        // 单变量对照的钉子:请求 H.264 必须把 10.3 换成 ≤10.2 的档 ——
        // 10.3 的 flags 里 0x10 是保留位,置上去服务端会直接断链(实测)。
        //
        // 【flags 必须是 AVC420_ENABLED|SMALL_CACHE,不能只有 AVC420】
        // 规范 2.2.3.2:8.1 档的 flags SHOULD 只取 THINCLIENT / SMALL_CACHE /
        // SMALL_CACHE|AVC420_ENABLED / SMALL_CACHE|AVC420_ENABLED|THINCLIENT 四种之一,
        // 「其它组合 SHOULD NOT」。只报光秃秃的 0x10 属于其它组合 ——
        // 实测服务端干脆不开 GFX 通道,现象看起来像「报 AVC 就退回位图」,
        // 真正的锅其实是非法 flags 组合。
        try
        {
            RdpGfxProbe.AdvertiseAvc = true;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(34, pdu.Length);
            Assert.Equal(2, BitConverter.ToUInt16(pdu, 8));
            Assert.Equal(0x00080105u, BitConverter.ToUInt32(pdu, 10));   // 8.1
            Assert.Equal(0x12u, BitConverter.ToUInt32(pdu, 18));         // AVC420_ENABLED | SMALL_CACHE
            Assert.Equal(0x000A0200u, BitConverter.ToUInt32(pdu, 22));   // 10.2,不是 10.3
            Assert.Equal(0x12u, BitConverter.ToUInt32(pdu, 30));
        }
        finally
        {
            RdpGfxProbe.AdvertiseAvc = false;
            RdpGfxProbe.AvcFlags = 0x12;
        }
    }

    [Fact]
    public void AvcFlagsZeroKeepsTheSameVersionsWithNoAvcBit()
    {
        // 对照组:版本档位不变、只把 flags 置 0 —— 服务端反应不同就能分清是谁导致的。
        try
        {
            RdpGfxProbe.AdvertiseAvc = true;
            RdpGfxProbe.AvcFlags = 0;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(0x00080105u, BitConverter.ToUInt32(pdu, 10));
            Assert.Equal(0u, BitConverter.ToUInt32(pdu, 18));
            Assert.Equal(0x000A0200u, BitConverter.ToUInt32(pdu, 22));
            Assert.Equal(0u, BitConverter.ToUInt32(pdu, 30));
        }
        finally
        {
            RdpGfxProbe.AdvertiseAvc = false;
            RdpGfxProbe.AvcFlags = 0x12;
        }
    }

    [Fact]
    public void CapsConfirmWithoutAvcDisabledMeansH264Available()
    {
        var text = RdpGfxProbe.Describe(Confirm(0x000A0301u, 0u));

        Assert.Contains("10.3", text);
        Assert.Contains("H.264 可用", text);
    }

    [Fact]
    public void CapsConfirmWithAvcDisabledMeansBitmapOnly()
    {
        var text = RdpGfxProbe.Describe(Confirm(0x000A0301u, 0x20u));

        Assert.Contains("H.264 被禁用", text);
    }

    [Fact]
    public void LowVersionIsNotInterpretedAsAvcDisabled()
    {
        // 8.0 里的 0x20 不是 AVC_DISABLED,不能照着 10.3 的口径解释。
        var text = RdpGfxProbe.Describe(Confirm(0x00080004u, 0x20u));

        Assert.Contains("没有 AVC444 概念", text);
        Assert.DoesNotContain("H.264 被禁用", text);
    }

    [Fact]
    public void UnknownCommandIsWalkedAsACommandSequence()
    {
        // 没有信封时整块当 GFX 报文,顺着 length 走。
        var text = RdpGfxProbe.Describe([0x01, 0x00, 0x00, 0x00, 0x08, 0x00, 0x00, 0x00]);

        Assert.Contains("0x0001/8", text);
    }

    [Fact]
    public void OneMessageCanCarrySeveralCommands()
    {
        // 实测过:服务端会把两条命令装进同一个 RDP_SEGMENTED_DATA,只看头一条会漏掉后面。
        var text = RdpGfxProbe.Describe([.. Command(0x0009, 8), .. Command(0x000B, 8)]);

        Assert.Contains("0x0009/8", text);
        Assert.Contains("0x000B/8", text);
        Assert.Contains("→", text);
    }

    [Fact]
    public void WireToSurfaceReportsCodecId()
    {
        // 两种 WIRE_TO_SURFACE 都是 surfaceId(2) 紧跟 codecId(2) —— codecId 在头后面第 2 个字段,
        // 也就是命令起点 +10。这一位决定服务端是发位图还是发 H.264。
        var pdu = Command(0x0001, 20);
        pdu[10] = 0x0E;
        pdu[11] = 0x00;

        Assert.Contains("codec=AVC444", RdpGfxProbe.Describe(pdu));
    }

    [Fact]
    public void CodecContextIdIsNotMistakenForCodecId()
    {
        // PDU_2 在 codecId 后面才是 codecContextId,把两位搞反就会读出上下文号。
        var pdu = Command(0x0002, 20);
        pdu[10] = 0x09;      // codecId = CA_PROGRESSIVE
        pdu[11] = 0x00;
        pdu[12] = 0x07;      // codecContextId = 7

        var text = RdpGfxProbe.Describe(pdu);

        Assert.Contains("codec=CA_PROGRESSIVE", text);
    }

    [Fact]
    public void TruncatedCommandIsReportedNotWalkedPastTheEnd()
    {
        // 长度写得比实际长:不能读出界,得把剩下的字节数报出来。
        var pdu = Command(0x0009, 8);
        BitConverter.GetBytes(64u).CopyTo(pdu, 4);

        Assert.Contains("越界", RdpGfxProbe.Describe(pdu));
    }

    /// <summary>拼一条只有头的 GFX 命令:cmdId(2) | flags(2) | length(4)。</summary>
    private static byte[] Command(ushort cmdId, int length)
    {
        var pdu = new byte[length];
        pdu[0] = (byte)(cmdId & 0xFF);
        pdu[1] = (byte)(cmdId >> 8);
        BitConverter.GetBytes((uint)length).CopyTo(pdu, 4);
        return pdu;
    }

    /// <summary>拼一条 CAPS_CONFIRM:header(8) + version(4) + dataLength(4) + flags(4)。</summary>
    private static byte[] Confirm(uint version, uint flags)
    {
        var pdu = new byte[20];
        pdu[0] = 0x13;                        // cmdId = CAPS_CONFIRM
        BitConverter.GetBytes(20u).CopyTo(pdu, 4);
        BitConverter.GetBytes(version).CopyTo(pdu, 8);
        BitConverter.GetBytes(4u).CopyTo(pdu, 12);
        BitConverter.GetBytes(flags).CopyTo(pdu, 16);
        return pdu;
    }
}
