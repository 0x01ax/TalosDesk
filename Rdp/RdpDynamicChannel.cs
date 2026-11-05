using System;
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

    /// <summary>创建应答里表示「没这个通道」的状态码(和 mstsc 一致)。</summary>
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
    private const uint MonitorPrimary = 0x00000001;
    private const uint MonitorLayoutSize = 40;

    /// <summary>
    /// 静态虚拟通道自己还有一层 8 字节头(CHANNEL_PDU_HEADER):长度 + 标志。
    /// 收发都得算上 —— 漏了的话服务端会把首字节当长度,解析全错位。
    /// </summary>
    public const int ChannelPduHeaderLength = 8;

    /// <summary>标志 = FIRST | LAST(0x1|0x2):整包一条,不分片。</summary>
    private const uint ChannelFlagFirstLast = 0x00000003;

    public static byte[] WrapChannelData(byte[] payload) =>
        new RdpWriter()
            .UInt32((uint)payload.Length)
            .UInt32(ChannelFlagFirstLast)
            .Raw(payload)
            .ToArray();

    public static bool TryUnwrapChannelData(byte[] data, out byte[] payload)
    {
        payload = [];
        if (data.Length <= ChannelPduHeaderLength)
            return false;

        var declared = (uint)(data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24));
        var available = (uint)(data.Length - ChannelPduHeaderLength);
        if (declared == 0 || declared > available)
            return false;

        payload = data[ChannelPduHeaderLength..(ChannelPduHeaderLength + (int)declared)];
        return true;
    }

    /// <summary>解析出来的一条动态通道报文。<see cref="ChannelName"/> 只在创建请求里有。</summary>
    public readonly record struct Pdu(byte Cmd, ushort ChannelId, byte[] Payload, string? ChannelName);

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
    /// MS-RDPEDISP 的显示器布局请求:告诉服务端「我要这么大一块桌面」。
    /// 服务端收到后自己走一次 Deactivate/Reactivate,客户端在 Confirm Active 里确认新尺寸。
    ///
    /// 头部是 <c>type + length</c> —— 和 RDP 其它 PDU 反着来,
    /// 写反了服务端会把长度当类型,默默丢掉(实测过:一点反应都没有)。
    /// </summary>
    public static byte[] BuildMonitorLayout(int width, int height)
    {
        // 服务端只认偶数边长,且 200..8192(FreeRDP 同样先夹一遍再发)。
        width = Math.Clamp(width & ~1, 200, 8192);
        height = Math.Clamp(height & ~1, 200, 8192);

        var monitor = new RdpWriter()
            .UInt32(MonitorPrimary)      // Flags:这是主显示器
            .UInt32(0)                   // Left
            .UInt32(0)                   // Top
            .UInt32((uint)width)         // Width
            .UInt32((uint)height)        // Height
            .UInt32(0)                   // PhysicalWidth(0 = 不声明)
            .UInt32(0)                   // PhysicalHeight
            .UInt32(0)                   // Orientation = 0°
            .UInt32(100)                 // DesktopScaleFactor = 100%
            .UInt32(100)                 // DeviceScaleFactor = 100%
            .ToArray();

        return new RdpWriter()
            .UInt32(DisplayControlMonitorLayout) // type(必须在前)
            .UInt32(8 + 8 + MonitorLayoutSize)   // length:头部 8 + 固定 8 + 一个监视器
            .UInt32(MonitorLayoutSize)
            .UInt32(1)                           // NumMonitors
            .Raw(monitor)
            .ToArray();
    }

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

            pdu = new Pdu(cmd, (ushort)channel, [], Encoding.ASCII.GetString(data, offset, end - offset));
            return true;
        }

        // 分片数据的长度字段占 Sp+1 字节,先跳过;显示器布局的报文都很短,走不到这里。
        if (cmd == CmdDataFirst)
            offset += sp + 1;

        pdu = new Pdu(cmd, (ushort)channel, data[offset..], null);
        return true;
    }

    /// <summary>通道号占几字节:cbChId 0=1 字节、1=2 字节、2=4 字节(小端)。</summary>
    private static (byte CbChId, byte[] Bytes) ChannelIdBytes(ushort channelId) =>
        channelId <= 0xFF
            ? ((byte)0, [(byte)channelId])
            : ((byte)1, [(byte)channelId, (byte)(channelId >> 8)]);
}
