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
        // 钉住「有 MF」时的默认布局:不依赖跑测试的机器装没装 Media Foundation。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => true;
            RdpGfxProbe.RequestAvc444Override = () => true;   // 默认请求 AVC444v2(H.264 优先)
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

            // 第二套:10.4,flags=0x40 即 AVC_THINCLIENT —— 优先 H.264(AVC444v2)。
            //
            // 【★ 1.1.91 改版】默认从 AVC_DISABLED(0x20) 改回 AVC_THINCLIENT(0x40):
            // 1.1.90 的 CA_PROGRESSIVE 路径仍会留半透明残影水印,且流畅度不如 H.264;
            // 1.1.90 已修掉 MF 会话重复交旧帧(之前 H.264 残留水印的来源),
            // 所以默认恢复优先 H.264。其他编码(CA_PROGRESSIVE/ClearCodec/Planar/裸位图)
            // 仍由渲染器照常解,做服务端自选或解码后端缺失时的兜底。
            // 需要走位图兜底对照时用环境变量 TALOS_GFX_NO_AVC=1(RequestAvc444Override=false)。
            //
            // 规范依据(MS-RDPEGFX):
            //   2.2.3.7 RDPGFX_CAPSET_VERSION104 的 flags 含 SMALL_CACHE/AVC_DISABLED/AVC_THINCLIENT。
            //   2.2.3.6 AVC_THINCLIENT 置上时 MUST NOT 同时置 AVC_DISABLED。
            Assert.Equal(0x000A0400u, BitConverter.ToUInt32(pdu, 22));
            Assert.Equal(4u, BitConverter.ToUInt32(pdu, 26));
            Assert.Equal(0x40u, BitConverter.ToUInt32(pdu, 30));
        }
        finally
        {
            RdpGfxProbe.AvcAvailableOverride = null;
            RdpGfxProbe.RequestAvc444Override = null;
        }
    }

    [Fact]
    public void AvcDisableSwitchFallsBackToBitmapCaps()
    {
        // A/B 对照开关 TALOS_GFX_NO_AVC=1(这里经 RequestAvc444Override 模拟):
        // 10.4 档置 AVC_DISABLED(0x20) 让服务端走 CA_PROGRESSIVE 位图兜底。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => true;
            RdpGfxProbe.RequestAvc444Override = () => false;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(34, pdu.Length);
            Assert.Equal(2, BitConverter.ToUInt16(pdu, 8));
            Assert.Equal(0x000A0400u, BitConverter.ToUInt32(pdu, 22));
            Assert.Equal(0x20u, BitConverter.ToUInt32(pdu, 30));
        }
        finally
        {
            RdpGfxProbe.RequestAvc444Override = null;
            RdpGfxProbe.AvcAvailableOverride = null;
        }
    }

    [Fact]
    public void CapsAdvertiseDisablesAvcWhenMediaFoundationMissing()
    {
        // 没有 MF 的机器(Server 未装功能、N/KN 无媒体版)不能承诺解 H.264:
        // 10.4 档必须置 AVC_DISABLED(0x20) 而不是 AVC_THINCLIENT(0x40),
        // 否则服务端发来 AVC 帧只能整块丢掉,画面大面积缺块。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => false;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(34, pdu.Length);
            Assert.Equal(2, BitConverter.ToUInt16(pdu, 8));
            Assert.Equal(0x000A0400u, BitConverter.ToUInt32(pdu, 22));   // 仍是 10.4 档
            Assert.Equal(0x20u, BitConverter.ToUInt32(pdu, 30));          // AVC_DISABLED
        }
        finally
        {
            RdpGfxProbe.AvcAvailableOverride = null;
        }
    }

    [Fact]
    public void AvcSwitchFallsBackToBitmapCapsWhenMediaFoundationMissing()
    {
        // AdvertiseAvc 是探针实验开关,但组件缺席时承诺 AVC420 同样是空头支票 ——
        // 必须回落到默认的「8.0 + 10.4(AVC_DISABLED)」两档。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => false;
            RdpGfxProbe.AdvertiseAvc = true;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(34, pdu.Length);
            Assert.Equal(2, BitConverter.ToUInt16(pdu, 8));
            Assert.Equal(0x00080004u, BitConverter.ToUInt32(pdu, 10));
            Assert.Equal(0x20u, BitConverter.ToUInt32(pdu, 30));
        }
        finally
        {
            RdpGfxProbe.AdvertiseAvc = false;
            RdpGfxProbe.AvcAvailableOverride = null;
        }
    }

    [Fact]
    public void AvcSwitchAdvertisesThe420CapableSets()
    {
        // 单变量对照的钉子:请求 H.264 的「AVC420_ENABLED(0x10)」只出现在 8.1 档。
        // 10.2 档的 flags 只定义了 SMALL_CACHE(0x02)和 AVC_DISABLED(0x20),
        // 0x10 在那档不是合法位,报上去服务端会直接停发(实测 0 帧,连 CAPS_CONFIRM 都不回)。
        //
        // 【flags 必须是 AVC420_ENABLED|SMALL_CACHE,不能只有 AVC420】
        // 规范 2.2.3.2:8.1 档的 flags SHOULD 只取 THINCLIENT / SMALL_CACHE /
        // SMALL_CACHE|AVC420_ENABLED / SMALL_CACHE|AVC420_ENABLED|THINCLIENT 四种之一,
        // 「其它组合 SHOULD NOT」。只报光秃秃的 0x10 属于其它组合 ——
        // 实测服务端干脆不开 GFX 通道,现象看起来像「报 AVC 就退回位图」,
        // 真正的锅其实是非法 flags 组合。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => true;
            RdpGfxProbe.AdvertiseAvc = true;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            // 只报一档 8.1:8 字节头 + 2 字节套数 + 一套 12 字节 = 22 字节
            Assert.Equal(22, pdu.Length);
            Assert.Equal(1, BitConverter.ToUInt16(pdu, 8));
            Assert.Equal(0x00080105u, BitConverter.ToUInt32(pdu, 10));   // 8.1
            Assert.Equal(4u, BitConverter.ToUInt32(pdu, 14));           // capsDataLength
            Assert.Equal(0x12u, BitConverter.ToUInt32(pdu, 18));         // AVC420_ENABLED | SMALL_CACHE
        }
        finally
        {
            RdpGfxProbe.AdvertiseAvc = false;
            RdpGfxProbe.AvcFlags = 0x12;
            RdpGfxProbe.AvcAvailableOverride = null;
        }
    }

    [Fact]
    public void AvcFlagsZeroKeepsTheSameVersionsWithNoAvcBit()
    {
        // 对照组:版本档位不变、只把 flags 置 0 —— 服务端反应不同就能分清是谁导致的。
        try
        {
            RdpGfxProbe.AvcAvailableOverride = () => true;
            RdpGfxProbe.AdvertiseAvc = true;
            RdpGfxProbe.AvcFlags = 0;
            var pdu = RdpGfxProbe.BuildCapsAdvertise();

            Assert.Equal(22, pdu.Length);
            Assert.Equal(0x00080105u, BitConverter.ToUInt32(pdu, 10));
            Assert.Equal(0u, BitConverter.ToUInt32(pdu, 18));
        }
        finally
        {
            RdpGfxProbe.AdvertiseAvc = false;
            RdpGfxProbe.AvcFlags = 0x12;
            RdpGfxProbe.AvcAvailableOverride = null;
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
    public void CapsConfirmWithThinClientMeansServerPrefersYuv444()
    {
        // 0x40 = RDPGFX_CAPS_FLAG_AVC_THINCLIENT(10.3+):
        // 「服务端也偏好 YUV444 模式的 H.264」。这个位 MUST NOT 与 AVC_DISABLED 同置。
        var text = RdpGfxProbe.Describe(Confirm(0x000A0400u, 0x40u));

        Assert.Contains("10.4", text);
        Assert.Contains("H.264 可用", text);
        Assert.Contains("YUV444", text);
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
