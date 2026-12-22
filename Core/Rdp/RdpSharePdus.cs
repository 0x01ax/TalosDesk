namespace TalosDesk.Rdp;

/// <summary>
/// 能力协商完成后的会话 PDU(Slow-Path Output/Input 的客户端方向)。
/// Confirm Active 之后客户端必须连发三件套,服务端才认为会话建立完成:
///   ① Synchronize(告诉服务端我准备好了)
///   ② Control / Cooperate + Control / Request Control(申请桌面控制权)
///   ③ Font List(声明本端没有字体,服务端不再下发 Font Map)
/// 结构 = TS_SHARECONTROLHEADER(pduType = 0x0017 DATAPDU) + TS_SHAREDATAHEADER + 各自 PDUDATA,
/// 参照 MS-RDPBCGR 2.2.1.14 / 2.2.1.15 / 2.2.1.18。
/// </summary>
public static class RdpSharePdus
{
    public const int PduTypeData = 0x0017;

    /// <summary>
    /// PDUTYPE_DEACTIVATEALLPDU:服务端要改分辨率(或重新协商)时会先发它,
    /// 客户端不必回,等新的 Demand Active 再确认尺寸。
    /// </summary>
    public const int PduTypeDeactivateAll = 0x0016;

    /// <summary>PDUTYPE2_UPDATE:后面跟一个 updateType 的更新包(位图/调色板等)。</summary>
    public const byte PduType2Update = 0x02;

    /// <summary>PDUTYPE2_SET_ERROR_INFO:断开前服务端告知原因,负载是 4 字节 LE 的 ERRINFO 码。</summary>
    public const byte PduType2SetErrorInfo = 0x2F;

    /// <summary>PDUTYPE2_SHUTDOWN_REQUEST_NOTIFY:服务端要求客户端配合关机/重启。</summary>
    public const byte PduType2ShutdownRequest = 0x24;

    /// <summary>PDUTYPE2_SHUTDOWN_DENIED_NOTIFY:服务端拒绝客户端的关机请求。</summary>
    public const byte PduType2ShutdownDenied = 0x25;

    /// <summary>TS_SHAREDATAHEADER 的固定长度:shareId(4)+pad1+streamId+uncompressedLength(2)+pduType2+compressedType+compressedLength(2)。</summary>
    public const int ShareDataHeaderLength = 12;

    private const byte PduType2Synchronize = 0x1F;
    private const byte PduType2Control = 0x14;
    private const byte PduType2FontList = 0x27;
    private const byte PduType2RefreshRect = 0x21;

    /// <summary>CTRLACTION_COOPERATE / CTRLACTION_REQUEST_CONTROL。</summary>
    private const ushort ControlActionCooperate = 4;
    private const ushort ControlActionRequestControl = 1;

    /// <summary>SYNCMSGTYPE_SYNC。</summary>
    private const ushort SyncMessageSync = 1;

    /// <summary>Client Synchronize PDU:targetUser 填服务端给的 userId。</summary>
    public static byte[] BuildSynchronize(ushort clientChannel, uint shareId, ushort targetUser) =>
        Wrap(clientChannel, shareId, PduType2Synchronize,
            new RdpWriter().UInt16(SyncMessageSync).UInt16(targetUser).ToArray());

    /// <summary>Client Control PDU / Cooperate(表示愿意配合控制权交接)。</summary>
    public static byte[] BuildControlCooperate(ushort clientChannel, uint shareId) =>
        BuildControl(clientChannel, shareId, ControlActionCooperate);

    /// <summary>Client Control PDU / Request Control(申请桌面控制权)。</summary>
    public static byte[] BuildControlRequestControl(ushort clientChannel, uint shareId) =>
        BuildControl(clientChannel, shareId, ControlActionRequestControl);

    private static byte[] BuildControl(ushort clientChannel, uint shareId, ushort action) =>
        Wrap(clientChannel, shareId, PduType2Control,
            new RdpWriter()
                .UInt16(action)     // action
                .UInt16(0)          // grantId
                .UInt32(0)          // controlId(4 字节)
                .ToArray());

    /// <summary>Client Font List PDU:0 个字体,listFlags = 0x0003,entrySize = 0x0032。</summary>
    public static byte[] BuildFontList(ushort clientChannel, uint shareId) =>
        Wrap(clientChannel, shareId, PduType2FontList,
            new RdpWriter()
                .UInt16(0)          // numberFonts
                .UInt16(0)          // totalNumFonts
                .UInt16(0x0003)     // listFlags = FIRST | LAST
                .UInt16(0x0032)     // entrySize
                .ToArray());

    /// <summary>
    /// Client Refresh Rect PDU:请求服务端重画指定矩形(右下角坐标含在内)。
    /// 会话建立后服务端不会主动全屏重绘,靠这条把桌面"拉"下来。
    /// </summary>
    public static byte[] BuildRefreshRect(ushort clientChannel, uint shareId,
        ushort left, ushort top, ushort right, ushort bottom) =>
        Wrap(clientChannel, shareId, PduType2RefreshRect,
            new RdpWriter()
                .Byte(1)            // numberOfAreas
                .Raw(new byte[3])   // pad3Octets
                .UInt16(left).UInt16(top).UInt16(right).UInt16(bottom)
                .ToArray());

    /// <summary>
    /// 从 MCS 载荷里读 TS_SHARECONTROLHEADER。TLS 下服务端通常不带 4 字节安全头,
    /// 但换台机器就可能带上,所以两种形态都探一遍(判据是 pduType 里的 TS_PROTOCOL_VERSION 位)。
    /// pduType2 只在 Data PDU(pduType = 0x0017)时有效。
    /// </summary>
    public static bool TryReadHeader(byte[] rdp, out ushort pduType, out ushort pduSource, out byte pduType2, out int offset)
    {
        pduType = 0;
        pduSource = 0;
        pduType2 = 0;
        offset = 0;

        foreach (var skip in new[] { 0, 4 })
        {
            if (skip + 6 > rdp.Length)
                continue;

            int totalLength = rdp[skip] | (rdp[skip + 1] << 8);
            int type = rdp[skip + 2] | (rdp[skip + 3] << 8);
            if ((type & 0x0010) == 0)              // TS_PROTOCOL_VERSION
                continue;
            if (totalLength < 6 || skip + totalLength > rdp.Length)
                continue;

            pduType = (ushort)type;
            pduSource = (ushort)(rdp[skip + 4] | (rdp[skip + 5] << 8));
            offset = skip + 6;
            if ((type & 0x000F) == 0x0007 && offset + 12 <= rdp.Length)
                pduType2 = rdp[offset + 8];        // pduType2 在 uncompressedLength 之后
            return true;
        }

        return false;
    }

    /// <summary>
    /// 从一条慢路径帧里读 Set Error Info 的 errorInfo 码(4 字节小端)。
    /// 只认 DATAPDU + pduType2=0x2F 且共享数据头后的载荷够 4 字节的。
    /// </summary>
    internal static bool TryReadErrorInfo(byte[] rdp, out uint errorInfo)
    {
        errorInfo = 0;
        if (!TryReadHeader(rdp, out var pduType, out _, out var pduType2, out var offset))
            return false;
        if (pduType != PduTypeData || pduType2 != PduType2SetErrorInfo)
            return false;

        var at = offset + ShareDataHeaderLength;
        if (at + 4 > rdp.Length)
            return false;

        errorInfo = (uint)(rdp[at] | (rdp[at + 1] << 8) | (rdp[at + 2] << 16) | (rdp[at + 3] << 24));
        return true;
    }

    /// <summary>
    /// 套上 TS_SHARECONTROLHEADER + TS_SHAREDATAHEADER。
    /// 共享数据头的字段顺序是:shareId → pad1 → streamId → uncompressedLength →
    /// pduType2 → compressedType → compressedLength（官方抓包里 pduType2 在压缩字段之前）。
    /// </summary>
    internal static byte[] Wrap(ushort clientChannel, uint shareId, byte pduType2, byte[] pduData)
    {
        var body = new RdpWriter()
            .UInt32(shareId)
            .Byte(0)                     // pad1
            .Byte(1)                     // streamId = STREAM_LOW
            .UInt16(pduData.Length + 4)  // uncompressedLength(实测系统自带远程桌面写「数据长 + 4」)
            .Byte(pduType2)
            .Byte(0)                     // compressedType = 不压缩
            .UInt16(0)                   // compressedLength
            .Raw(pduData)
            .ToArray();

        return new RdpWriter()
            .UInt16(6 + body.Length)     // totalLength
            .UInt16(PduTypeData)
            .UInt16(clientChannel)
            .Raw(body)
            .ToArray();
    }
}
