using System;
using System.Collections.Generic;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// 动态虚拟通道(MS-RDPEDYC)客户端侧的最小实现。
///
/// 只做三件事:应服务端的能力协商、答应它要建的通道、往通道里写数据 ——
/// 够用来走显示器布局(MS-RDPEDISP):远端分辨率跟着窗口走就靠它。
///
/// 报文长在静态通道 <c>drdynvc</c> 里,首字节是
/// <c>Cmd(4) | Sp(2) | cbChId(2)</c>,后面跟通道号(1/2/4 字节),再后面才是命令自己的内容。
/// 这里**没有**长度字段 —— 长度由承载它的 MCS Send Data 决定,少写一个长度前缀反而才对。
/// </summary>
public static class RdpDynamicChannel
{
    /// <summary>显示器布局通道名。服务端主动发起创建,客户端只能答应或拒绝。</summary>
    public const string DisplayControlChannelName = "Microsoft::Windows::RDS::DisplayControl";

    /// <summary>创建应答里表示「没这个通道」的状态码(和系统自带远程桌面一致)。</summary>
    public const uint StatusNotFound = 0xC0000225;

    /// <summary>建通道:服务端发请求、客户端回应答,两边用同一个命令码,靠谁发的区分。</summary>
    public const byte CmdCreate = 0x01;

    /// <summary>分片数据的首片(带总长),显示器布局的报文很短,用不到。</summary>
    public const byte CmdDataFirst = 0x02;

    /// <summary>整包数据。</summary>
    public const byte CmdData = 0x03;

    /// <summary>能力协商请求/应答。</summary>
    public const byte CmdCapability = 0x05;

    private const uint DisplayControlMonitorLayout = 0x00000002;

    /// <summary>显示器布局通道上服务端发来的能力集(CAPS)。</summary>
    private const uint DisplayControlCaps = 0x00000005;

    private const uint MonitorPrimary = 0x00000001;
    private const uint MonitorLayoutSize = 40;

    /// <summary>单台显示器边长下限(MS-RDPEDISP:客户端发送前先夹到 200..8192 的偶数)。</summary>
    public const int MinMonitorSize = 200;

    /// <summary>单台显示器边长上限。</summary>
    public const int MaxMonitorSize = 8192;

    /// <summary>一次布局里最多几台显示器(CS_MONITOR 与 DISPLAY_CONTROL_MONITOR_LAYOUT_PDU 都是 16)。</summary>
    public const int MaxMonitorCount = 16;

    /// <summary>
    /// 静态虚拟通道自己还有一层 8 字节头(CHANNEL_PDU_HEADER):长度 + 标志。
    /// 收发都得算上 —— 漏了的话服务端会把首字节当长度,解析全错位。
    /// 这一层的拆片/重组在 <see cref="RdpChannelChunker"/>,所有静态通道共用。
    /// </summary>
    public const int ChannelPduHeaderLength = RdpChannelChunker.HeaderLength;

    /// <summary>
    /// 解析出来的一条动态通道报文。<see cref="ChannelName"/> 只在创建请求里有。
    /// <see cref="TotalLength"/> 只在 DATA_FIRST 上有意义:整条数据被拆片时它给出总长,
    /// 后续 DATA 片要拼到它为止。
    /// </summary>
    public readonly record struct Pdu(
        byte Cmd, ushort ChannelId, byte[] Payload, string? ChannelName, int TotalLength = 0, byte Header = 0);

    /// <summary>应服务端能力协商:版本跟它保持一致(2 或 3),不认这一条它就不往下建通道。</summary>
    public static byte[] BuildCapabilityResponse(ushort version) =>
        new RdpWriter()
            .Byte(CmdCapability << 4)   // Cmd=5, Sp=0, cbChId=0
            .Byte(0)                    // 通道号占位(能力协商不用通道)
            .UInt16(version)
            .ToArray();

    /// <summary>建通道应答。<paramref name="status"/> 为 0 表示同意。</summary>
    public static byte[] BuildCreateResponse(ushort channelId, uint status)
    {
        var (cbChId, idBytes) = ChannelIdBytes(channelId);
        return new RdpWriter()
            .Byte((CmdCreate << 4) | cbChId)
            .Raw(idBytes)
            .UInt32(status)
            .ToArray();
    }

    /// <summary>往一条已建好的动态通道写数据。本端报文都很短,不分片。</summary>
    public static byte[] BuildData(ushort channelId, byte[] payload)
    {
        var (cbChId, idBytes) = ChannelIdBytes(channelId);
        return new RdpWriter()
            .Byte((CmdData << 4) | cbChId)
            .Raw(idBytes)
            .Raw(payload)
            .ToArray();
    }

    /// <summary>
    /// 把总桌面并排切成 <paramref name="count"/> 台等宽显示器(多显示器扩展)。
    /// 每台宽高按 MS-RDPEDISP 夹成 200..8192 的偶数,主屏在最左。
    /// 窗格太窄时(如 320)每台兜底 200,总宽会大于传入值;调用方以返回布局的总尺寸为准。
    /// </summary>
    public static RdpMonitor[] SplitMonitors(int totalWidth, int totalHeight, int count = 2)
    {
        count = Math.Clamp(count, 1, MaxMonitorCount);
        var width = Math.Clamp((totalWidth / count) & ~1, MinMonitorSize, MaxMonitorSize);
        var height = Math.Clamp(totalHeight & ~1, MinMonitorSize, MaxMonitorSize);
        var monitors = new RdpMonitor[count];
        for (var i = 0; i < count; i++)
            monitors[i] = new RdpMonitor(i * width, 0, width, height, i == 0);
        return monitors;
    }

    /// <summary>
    /// MS-RDPEDISP 的显示器布局请求:告诉服务端「我要这么大一块桌面」(单显示器)。
    ///
    /// 头部是 <c>type + length</c> —— 和 RDP 其它 PDU 反着来,
    /// 写反了服务端会把长度当类型,默默丢掉(实测过:一点反应都没有)。
    ///
    /// 【服务端会不会执行,不取决于客户端回什么】
    /// MS-RDPEDISP 里服务端只会发两种报文:能力集(CAPS,0x00000005)给客户端看,
    /// 和布局请求(MONITOR_LAYOUT,0x00000002)给客户端发。
    /// **没有「能力集确认」这一种** —— 之前这里编过一个 type=0x00000006 的确认报文,
    /// 那是规范里不存在的,发出去只会让服务端按未知报文丢弃。
    ///
    /// 服务端收到布局请求后的行为,按 [MS-RDPEDISP] 1.3:
    ///   - 不用图形管线扩展(RDPEGFX):服务端走一次「Deactivate All + 新的 Demand Active」;
    ///   - 用了 RDPEGFX:服务端用「重启动画管线」的方式改尺寸
    ///     (RESET_GRAPHICS + 新 CREATE_SURFACE),**不会**发 Demand Active。
    /// 后一条正是画面缩放坏掉的根源 —— 客户端只在 Confirm Active 里换帧缓冲,
    /// GFX 模式下那条路根本不会走。
    /// </summary>
    public static byte[] BuildMonitorLayout(int width, int height) =>
        BuildMonitorLayout([new RdpMonitor(0, 0, width, height, true)]);

    /// <summary>多显示器布局请求:NumMonitors 台按 Left/Top/Width/Height 摆放。</summary>
    public static byte[] BuildMonitorLayout(IReadOnlyList<RdpMonitor> monitors)
    {
        if (monitors.Count == 0 || monitors.Count > MaxMonitorCount)
            throw new ArgumentOutOfRangeException(nameof(monitors), "显示器数量要在 1..16 之间");

        var writer = new RdpWriter()
            .UInt32(DisplayControlMonitorLayout) // type(必须在前)
            .UInt32(16u + MonitorLayoutSize * (uint)monitors.Count) // length:头部 8 + 固定 8 + 每台 40
            .UInt32(MonitorLayoutSize)
            .UInt32((uint)monitors.Count);

        foreach (var monitor in monitors)
        {
            // 服务端只认偶数边长,且 200..8192(FreeRDP 同样先夹一遍再发)。
            var width = Math.Clamp(monitor.Width & ~1, MinMonitorSize, MaxMonitorSize);
            var height = Math.Clamp(monitor.Height & ~1, MinMonitorSize, MaxMonitorSize);
            writer
                .UInt32(monitor.Primary ? MonitorPrimary : 0) // Flags:只有主显示器置 1
                .UInt32((uint)monitor.Left)                   // Left(有符号坐标按补码写)
                .UInt32((uint)monitor.Top)                    // Top
                .UInt32((uint)width)                          // Width
                .UInt32((uint)height)                         // Height
                .UInt32(0)                                    // PhysicalWidth(0 = 不声明)
                .UInt32(0)                                    // PhysicalHeight
                .UInt32(0)                                    // Orientation = 0°
                .UInt32(100)                                  // DesktopScaleFactor = 100%
                .UInt32(100);                                 // DeviceScaleFactor = 100%
        }

        return writer.ToArray();
    }

    /// <summary>
    /// 解析服务端发来的显示器布局能力集(CAPS)。
    /// 认不出来就返回 false —— 那种情况不该硬发一条确认出去。
    /// </summary>
    public static bool TryParseDisplayControlCaps(byte[] payload, out uint maxNumMonitors, out uint areaA, out uint areaB)
    {
        maxNumMonitors = 0;
        areaA = 0;
        areaB = 0;

        // 最短要有:type(4) + length(4) + 三个 UINT32(12) = 20 字节。
        if (payload.Length < 20)
            return false;

        var type = ReadUInt32(payload, 0);
        if (type != DisplayControlCaps)
            return false;

        maxNumMonitors = ReadUInt32(payload, 8);
        areaA = ReadUInt32(payload, 12);
        areaB = ReadUInt32(payload, 16);
        return true;
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        (uint)(data[offset] | (data[offset + 1] << 8) | (data[offset + 2] << 16) | (data[offset + 3] << 24));

    /// <summary>能力请求/应答里带的协议版本;读不出来就按 2 处理。</summary>
    public static ushort ReadVersion(byte[] payload) =>
        payload.Length >= 2 ? (ushort)(payload[0] | (payload[1] << 8)) : (ushort)2;

    public static bool TryParse(byte[] data, out Pdu pdu)
    {
        pdu = default;
        if (data.Length < 2)
            return false;

        var header = data[0];
        var cmd = (byte)(header >> 4);
        var sp = (header >> 2) & 0x03;
        var cbChId = header & 0x03;

        var idBytes = cbChId switch { 0 => 1, 1 => 2, 2 => 4, _ => 0 };
        if (idBytes == 0 || data.Length < 1 + idBytes)
            return false;

        var channel = 0u;
        for (var i = 0; i < idBytes; i++)
            channel |= (uint)data[1 + i] << (8 * i);

        var offset = 1 + idBytes;

        if (cmd == CmdCreate)
        {
            // 建通道请求:通道号后面是通道名,ASCII + 结尾 0。
            var end = Array.IndexOf(data, (byte)0, offset);
            if (end < 0)
                return false;

            pdu = new Pdu(cmd, (ushort)channel, [], Encoding.ASCII.GetString(data, offset, end - offset), 0, header);
            return true;
        }

        // 分片数据的首片带一个总长字段,长度字段本身按 Sp 取 1、2 或 4 字节。
        // 注意是 1/2/4,不是 1/2/3 —— 写成 sp+1 时 Sp=2 会少读 1 字节,
        // 那 1 字节(通常是 0x00)就混进载荷开头,GFX 的信封从而认不出,
        // 后续整条链全错位(实测总长 116859 的大报文就是这样跑飞的)。
        var totalLength = 0;
        if (cmd == CmdDataFirst)
        {
            var lengthBytes = sp switch { 0 => 1, 1 => 2, _ => 4 };
            if (data.Length < offset + lengthBytes)
                return false;

            for (var i = 0; i < lengthBytes; i++)
                totalLength |= data[offset + i] << (8 * i);

            offset += lengthBytes;
        }

        pdu = new Pdu(cmd, (ushort)channel, data[offset..], null, totalLength, header);
        return true;
    }

    /// <summary>通道号占几字节:cbChId 0=1 字节、1=2 字节、2=4 字节(小端)。</summary>
    private static (byte CbChId, byte[] Bytes) ChannelIdBytes(ushort channelId) =>
        channelId <= 0xFF
            ? ((byte)0, [(byte)channelId])
            : ((byte)1, [(byte)channelId, (byte)(channelId >> 8)]);
}

/// <summary>
/// 一台显示器在虚拟桌面里的矩形。Left/Top 相对主显示器左上角(主屏恒为 0,0),
/// 与 CS_MONITOR 的 TS_MONITOR_DEF 及 MS-RDPEDISP 的布局条目共用。
/// </summary>
public readonly record struct RdpMonitor(int Left, int Top, int Width, int Height, bool Primary = false);
