using System;
using System.Buffers.Binary;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 多显示器扩展:并排虚拟显示器的切分(SplitMonitors)、MS-RDPBCGR CS_MONITOR 初始宣告
/// (TS_UD_CS_MONITOR + TS_MONITOR_DEF)与 MS-RDPEDISP 多显示器布局 PDU 的字节布局。
/// </summary>
public class RdpMultiMonitorTests
{
    // ---- 并排切分 ----

    [Fact]
    public void SplitMonitorsSplitsIntoTwoSideBySide()
    {
        var monitors = RdpDynamicChannel.SplitMonitors(1024, 768);

        Assert.Equal(2, monitors.Length);
        Assert.Equal(new RdpMonitor(0, 0, 512, 768, true), monitors[0]);
        Assert.Equal(new RdpMonitor(512, 0, 512, 768, false), monitors[1]);
    }

    [Fact]
    public void SplitMonitorsRoundsDownToEvenPerScreen()
    {
        var monitors = RdpDynamicChannel.SplitMonitors(1001, 769);

        Assert.Equal(500, monitors[0].Width);
        Assert.Equal(768, monitors[0].Height);
        Assert.Equal(500, monitors[1].Left);
        Assert.Equal(768, monitors[1].Height);
    }

    [Fact]
    public void SplitMonitorsClampsToMinimumMonitorSize()
    {
        // 窗格窄到 320 时每台 160 会被夹到 200,两台总宽 400。
        var monitors = RdpDynamicChannel.SplitMonitors(320, 240);

        Assert.Equal(200, monitors[0].Width);
        Assert.Equal(200, monitors[1].Width);
        Assert.Equal(0, monitors[0].Left);
        Assert.Equal(200, monitors[1].Left);
        Assert.Equal(240, monitors[0].Height);
    }

    [Fact]
    public void SplitMonitorsOnlyFirstIsPrimary()
    {
        var monitors = RdpDynamicChannel.SplitMonitors(1024, 768, 3);

        Assert.Equal(3, monitors.Length);
        Assert.Equal(340, monitors[0].Width); // 1024/3=341,偶数对齐到 340
        Assert.Equal(0, monitors[0].Left);
        Assert.Equal(340, monitors[1].Left);
        Assert.Equal(680, monitors[2].Left);
        Assert.True(monitors[0].Primary);
        Assert.False(monitors[1].Primary);
        Assert.False(monitors[2].Primary);
    }

    // ---- MS-RDPEDISP 单显示器布局(原有行为) ----

    [Fact]
    public void SingleMonitorLayoutMatchesWireLayout()
    {
        var pdu = RdpDynamicChannel.BuildMonitorLayout(1024, 768);

        Assert.Equal(56, pdu.Length);
        Assert.Equal(2u, ReadU32(pdu, 0));      // type = MONITOR_LAYOUT
        Assert.Equal(56u, ReadU32(pdu, 4));     // length:头部 8 + 固定 8 + 一台 40
        Assert.Equal(40u, ReadU32(pdu, 8));     // monitorLayoutSize
        Assert.Equal(1u, ReadU32(pdu, 12));     // numMonitors
        Assert.Equal(1u, ReadU32(pdu, 16));     // flags = MONITOR_PRIMARY
        Assert.Equal(0u, ReadU32(pdu, 20));     // left
        Assert.Equal(0u, ReadU32(pdu, 24));     // top
        Assert.Equal(1024u, ReadU32(pdu, 28));  // width
        Assert.Equal(768u, ReadU32(pdu, 32));   // height
        Assert.Equal(0u, ReadU32(pdu, 36));     // physicalWidth
        Assert.Equal(0u, ReadU32(pdu, 40));     // physicalHeight
        Assert.Equal(0u, ReadU32(pdu, 44));     // orientation
        Assert.Equal(100u, ReadU32(pdu, 48));   // desktopScaleFactor
        Assert.Equal(100u, ReadU32(pdu, 52));   // deviceScaleFactor
    }

    [Fact]
    public void SingleMonitorLayoutClampsEvenAndRange()
    {
        var odd = RdpDynamicChannel.BuildMonitorLayout(321, 239);
        Assert.Equal(320u, ReadU32(odd, 28));
        Assert.Equal(238u, ReadU32(odd, 32));

        var tiny = RdpDynamicChannel.BuildMonitorLayout(50, 50);
        Assert.Equal(200u, ReadU32(tiny, 28));
        Assert.Equal(200u, ReadU32(tiny, 32));

        var huge = RdpDynamicChannel.BuildMonitorLayout(99999, 99999);
        Assert.Equal(8192u, ReadU32(huge, 28));
        Assert.Equal(8192u, ReadU32(huge, 32));
    }

    // ---- MS-RDPEDISP 多显示器布局 ----

    [Fact]
    public void MultiMonitorLayoutWritesBothMonitors()
    {
        var pdu = RdpDynamicChannel.BuildMonitorLayout(RdpDynamicChannel.SplitMonitors(1024, 768));

        Assert.Equal(16 + 40 * 2, pdu.Length);
        Assert.Equal(2u, ReadU32(pdu, 0));       // type
        Assert.Equal(96u, ReadU32(pdu, 4));      // length:头部 8 + 固定 8 + 两台 80
        Assert.Equal(40u, ReadU32(pdu, 8));      // monitorLayoutSize
        Assert.Equal(2u, ReadU32(pdu, 12));      // numMonitors

        // 第一台(主屏)
        Assert.Equal(1u, ReadU32(pdu, 16));
        Assert.Equal(0u, ReadU32(pdu, 20));
        Assert.Equal(0u, ReadU32(pdu, 24));
        Assert.Equal(512u, ReadU32(pdu, 28));
        Assert.Equal(768u, ReadU32(pdu, 32));
        Assert.Equal(0u, ReadU32(pdu, 44));      // orientation
        Assert.Equal(100u, ReadU32(pdu, 48));
        Assert.Equal(100u, ReadU32(pdu, 52));

        // 第二台(非主屏,紧贴主屏右侧)
        Assert.Equal(0u, ReadU32(pdu, 56));      // flags
        Assert.Equal(512u, ReadU32(pdu, 60));    // left
        Assert.Equal(0u, ReadU32(pdu, 64));      // top
        Assert.Equal(512u, ReadU32(pdu, 68));    // width
        Assert.Equal(768u, ReadU32(pdu, 72));    // height
        Assert.Equal(100u, ReadU32(pdu, 88));    // desktopScaleFactor
        Assert.Equal(100u, ReadU32(pdu, 92));    // deviceScaleFactor
    }

    [Fact]
    public void MultiMonitorLayoutClampsEachMonitor()
    {
        var pdu = RdpDynamicChannel.BuildMonitorLayout(
        [
            new RdpMonitor(0, 0, 199, 9000, true),
            new RdpMonitor(300, 0, 333, 100, false),
        ]);

        Assert.Equal(200u, ReadU32(pdu, 28));  // 199 -> 200
        Assert.Equal(8192u, ReadU32(pdu, 32)); // 9000 -> 8192
        Assert.Equal(300u, ReadU32(pdu, 60));  // left 原样
        Assert.Equal(332u, ReadU32(pdu, 68));  // 333 -> 332
        Assert.Equal(200u, ReadU32(pdu, 72));  // 100 -> 200
    }

    [Fact]
    public void MultiMonitorLayoutRejectsBadCount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RdpDynamicChannel.BuildMonitorLayout(Array.Empty<RdpMonitor>()));

        var tooMany = new RdpMonitor[RdpDynamicChannel.MaxMonitorCount + 1];
        for (var i = 0; i < tooMany.Length; i++)
            tooMany[i] = new RdpMonitor(i * 200, 0, 200, 200, i == 0);
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RdpDynamicChannel.BuildMonitorLayout(tooMany));
    }

    // ---- MS-RDPBCGR CS_MONITOR ----

    [Fact]
    public void ClientMonitorDataUsesInclusiveEdges()
    {
        var data = RdpMcs.BuildClientMonitorData(RdpDynamicChannel.SplitMonitors(1024, 768));

        Assert.Equal(4 + 4 + 20 * 2, data.Length);
        Assert.Equal(0u, ReadU32(data, 0));    // flags 保留位必须为 0
        Assert.Equal(2u, ReadU32(data, 4));    // monitorCount

        // 主屏:0,0 .. 511,767(右下角包含) + flags=1
        Assert.Equal(0u, ReadU32(data, 8));
        Assert.Equal(0u, ReadU32(data, 12));
        Assert.Equal(511u, ReadU32(data, 16));
        Assert.Equal(767u, ReadU32(data, 20));
        Assert.Equal(1u, ReadU32(data, 24));

        // 副屏:512,0 .. 1023,767 + flags=0
        Assert.Equal(512u, ReadU32(data, 28));
        Assert.Equal(0u, ReadU32(data, 32));
        Assert.Equal(1023u, ReadU32(data, 36));
        Assert.Equal(767u, ReadU32(data, 40));
        Assert.Equal(0u, ReadU32(data, 44));
    }

    [Fact]
    public void ClientMonitorDataRejectsBadCount()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RdpMcs.BuildClientMonitorData(Array.Empty<RdpMonitor>()));

        var max = new RdpMonitor[RdpDynamicChannel.MaxMonitorCount];
        for (var i = 0; i < max.Length; i++)
            max[i] = new RdpMonitor(i * 200, 0, 200, 200, i == 0);
        Assert.Equal(8 + 20 * RdpDynamicChannel.MaxMonitorCount,
            RdpMcs.BuildClientMonitorData(max).Length);

        var tooMany = new RdpMonitor[RdpDynamicChannel.MaxMonitorCount + 1];
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            RdpMcs.BuildClientMonitorData(tooMany));
    }

    [Fact]
    public void ConnectInitialCarriesCsMonitorOnlyWhenGiven()
    {
        var plain = RdpMcs.BuildConnectInitial(1024, 768);
        var monitors = RdpDynamicChannel.SplitMonitors(1024, 768);
        var withMon = RdpMcs.BuildConnectInitial(1024, 768, monitors: monitors);

        // CS_MONITOR 块:key 0xC005(LE 05 C0)+ length 52(LE 34 00 = 4 头 + 48 载荷)。
        byte[] header = [0x05, 0xC0, 0x34, 0x00];
        Assert.False(Contains(plain, header));
        Assert.True(Contains(withMon, header));
        Assert.Equal(plain.Length + 52, withMon.Length);
        Assert.True(Contains(withMon, RdpMcs.BuildClientMonitorData(monitors)));
    }

    [Fact]
    public void ConnectInitialCarriesMonitorAndMultitransportTogether()
    {
        var monitors = RdpDynamicChannel.SplitMonitors(1024, 768);
        var plain = RdpMcs.BuildConnectInitial(1024, 768);
        var both = RdpMcs.BuildConnectInitial(1024, 768, multitransport: true, monitors: monitors);

        // 多出来的块:CS_MONITOR 52 + CS_MCS_MSGCHANNEL 8 + CS_MULTITRANSPORT 8。
        Assert.Equal(plain.Length + 52 + 8 + 8, both.Length);

        byte[] monitorHeader = [0x05, 0xC0, 0x34, 0x00];
        byte[] messageChannelHeader = [0x06, 0xC0, 0x08, 0x00, 0x00, 0x00, 0x00, 0x00];
        byte[] multitransportHeader = [0x0A, 0xC0, 0x08, 0x00, 0x01, 0x02, 0x00, 0x00];
        var monitorIndex = IndexOf(both, monitorHeader);
        var messageChannelIndex = IndexOf(both, messageChannelHeader);
        var multitransportIndex = IndexOf(both, multitransportHeader);
        Assert.True(monitorIndex >= 0);
        Assert.True(messageChannelIndex > monitorIndex);
        Assert.True(multitransportIndex > messageChannelIndex);
    }

    // ---- helpers ----

    private static uint ReadU32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    private static bool Contains(byte[] haystack, byte[] needle) => IndexOf(haystack, needle) >= 0;

    private static int IndexOf(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var match = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] == needle[j])
                    continue;
                match = false;
                break;
            }
            if (match)
                return i;
        }
        return -1;
    }
}
