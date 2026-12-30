using System.Collections.Generic;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// 能力协商(Capability Exchange)。服务端发 Demand Active(0x0011),客户端必须回
/// Confirm Active(0x0013),不回服务端就直接断链。
/// 参照 MS-RDPBCGR 2.2.1.13.1(Demand Active)、2.2.1.13.2(Confirm Active)、3.2.5.1。
///
/// 这里刻意「收着报」:不广告 BITMAPCODECS(26)、不广告 SURFACE_COMMANDS(37)、
/// 不广告 BITMAPCACHE(4)/BITMAPCACHE_REV2(19),Order 能力集里 orderSupport 全 0。
/// 目的只有一个 —— 让服务端回退到最朴素的「整块位图更新」,后续位图解码才做得下去。
/// </summary>
public static class RdpCapabilities
{
    public const int PduTypeDemandActive = 0x0011;
    public const int PduTypeConfirmActive = 0x0013;

    /// <summary>本端要的会话位深。改这里要同时看 Client Core Data 的早期能力位(见 RdpMcs)。</summary>
    public const int ColorDepth = 32;

    private const ushort CapGeneral = 1;
    private const ushort CapBitmap = 2;
    private const ushort CapOrder = 3;
    private const ushort CapControl = 5;
    private const ushort CapActivation = 7;
    private const ushort CapPointer = 8;
    private const ushort CapShare = 9;
    private const ushort CapSound = 12;
    private const ushort CapInput = 13;
    private const ushort CapFont = 14;

    /// <summary>Demand Active 里客户端要用到的信息。</summary>
    /// <param name="DesktopWidth">服务端 Bitmap 能力集里声明的桌面宽。重连/改分辨率后以它为准。</param>
    public sealed record DemandActiveInfo(
        uint ShareId,
        ushort ServerChannel,
        int CapabilityTypesSum,
        int CombinedCapabilitiesDeclared,
        int[] CapabilityTypes,
        int DesktopWidth = 0,
        int DesktopHeight = 0,
        int ServerBitsPerPixel = 0)
    {
        public override string ToString() =>
            $"shareId=0x{ShareId:X8} 服务端通道={ServerChannel} 能力集 {CapabilityTypes.Length} 个" +
            $"(声明的合并长度={CombinedCapabilitiesDeclared},实际能力集字节和={CapabilityTypesSum})" +
            (DesktopWidth > 0 ? $" 桌面={DesktopWidth}x{DesktopHeight}@{ServerBitsPerPixel}bpp" : "");
    }

    /// <summary>
    /// 解析 Server Demand Active。入参是剥掉 MCS 封装后的 RDP 数据,
    /// 可能是「无安全头」也可能是「带 4 字节安全头」两种形态,这里都认。
    /// </summary>
    public static DemandActiveInfo ParseDemandActive(byte[] data)
    {
        var reader = new RdpReader(WithoutSecurityHeader(data));
        reader.UInt16();                                   // totalLength
        var pduType = reader.UInt16();
        if ((pduType & 0x000F) != 0x0001)
            throw new RdpException($"不是 Demand Active PDU(pduType=0x{pduType:X4})");

        var serverChannel = reader.UInt16();
        var shareId = reader.UInt32();
        var lengthSourceDescriptor = reader.UInt16();
        var lengthCombinedCapabilities = reader.UInt16();
        reader.Skip(lengthSourceDescriptor);               // sourceDescriptor("RDP\0")
        var numberCapabilities = reader.UInt16();
        reader.UInt16();                                   // pad2octets

        var types = new List<int>(numberCapabilities);
        var capsBytes = 0;
        var desktopWidth = 0;
        var desktopHeight = 0;
        var serverDepth = 0;
        // Combined 长度包含刚读过的 numberCapabilities/pad 共 4 字节；不能把尾部 sessionId 当成能力集。
        var capsEnd = reader.Position + lengthCombinedCapabilities - 4;
        if (lengthCombinedCapabilities < 4 || capsEnd > reader.Position + reader.Remaining)
            throw new RdpException("Demand Active 能力集长度非法");
        for (var i = 0; i < numberCapabilities; i++)
        {
            if (reader.Position + 4 > capsEnd) throw new RdpException("Demand Active 能力集头被截断");
            var type = reader.UInt16();
            var length = reader.UInt16();
            if (length < 4 || reader.Position + length - 4 > capsEnd)
                throw new RdpException("Demand Active 能力集内容被截断");
            types.Add(type);
            capsBytes += length;

            var body = reader.Raw(length - 4);

            // Bitmap 能力集里带着桌面尺寸和三方协商出来的位深,重激活之后拿它当准数。
            // 布局:首选位深、1/4/8bpp 支持各 2 字节,接着才是 desktopWidth/Height。
            if (type == CapBitmap && body.Length >= 12)
            {
                serverDepth = body[0] | (body[1] << 8);
                desktopWidth = body[8] | (body[9] << 8);
                desktopHeight = body[10] | (body[11] << 8);
            }
        }

        return new DemandActiveInfo(shareId, serverChannel, capsBytes, lengthCombinedCapabilities,
            types.ToArray(), desktopWidth, desktopHeight, serverDepth);
    }

    /// <summary>
    /// 组 Client Confirm Active。caps 与 numCapabilities 由内部按桌面尺寸生成,
    /// lengthCombinedCapabilities 按官方抓包实测填「能力集字节数之和 + 4」
    /// (多出来的 4 是 numberCapabilities + pad2Octets 本身,漏加会让尾部 sessionId 被当成能力集)。
    /// </summary>
    public static byte[] BuildConfirmActive(
        ushort clientChannel,
        uint shareId,
        ushort originatorId,
        ushort width,
        ushort height,
        uint sessionId,
        string sourceDescriptor = "TalosDesk",
        bool soundEnabled = false)
    {
        var caps = BuildCapabilitySets(width, height, soundEnabled);
        var descriptor = Encoding.ASCII.GetBytes(sourceDescriptor + "\0");

        var body = new RdpWriter()
            .UInt32(shareId)
            .UInt16(originatorId)
            .UInt16(descriptor.Length)       // lengthSourceDescriptor
            .UInt16(caps.Length + 4)         // lengthCombinedCapabilities
            .Raw(descriptor)
            .UInt16(CapabilitySetCount)
            .UInt16(0)                       // pad2Octets
            .Raw(caps)
            .UInt32(sessionId)
            .ToArray();

        return new RdpWriter()
            .UInt16(6 + body.Length)        // totalLength
            .UInt16(PduTypeConfirmActive)
            .UInt16(clientChannel)
            .Raw(body)
            .ToArray();
    }

    private const ushort CapabilitySetCount = 10;

    /// <summary>
    /// 对照实验:把服务端 Demand Active 里的能力集原样当成本端能力集回送,
    /// 用来区分「结构不对」还是「取值不被接受」。
    /// </summary>
    public static byte[] BuildConfirmActiveEcho(
        ushort clientChannel, uint shareId, ushort originatorId, int numberCapabilities, byte[] caps, uint sessionId)
    {
        const string descriptorText = "TalosDesk";
        var descriptor = Encoding.ASCII.GetBytes(descriptorText + "\0");

        var body = new RdpWriter()
            .UInt32(shareId)
            .UInt16(originatorId)
            .UInt16(descriptor.Length)
            .UInt16(caps.Length + 4)
            .Raw(descriptor)
            .UInt16(numberCapabilities)
            .UInt16(0)
            .Raw(caps)
            .UInt32(sessionId)
            .ToArray();

        return new RdpWriter()
            .UInt16(6 + body.Length)
            .UInt16(PduTypeConfirmActive)
            .UInt16(clientChannel)
            .Raw(body)
            .ToArray();
    }

    /// <summary>从 Demand Active 原始载荷里切出能力集字节(供回显实验用)。</summary>
    public static byte[] ExtractCapabilityBytes(byte[] demandActive)
    {
        var reader = new RdpReader(WithoutSecurityHeader(demandActive));
        reader.Skip(6);                                    // shareControlHeader
        reader.Skip(4);                                    // shareID
        var lengthSourceDescriptor = reader.UInt16();
        var lengthCombinedCapabilities = reader.UInt16();
        reader.Skip(lengthSourceDescriptor);
        reader.Skip(4);                                    // numberCapabilities + pad2octets
        var length = Math.Max(0, lengthCombinedCapabilities - 4);
        return reader.Raw(Math.Min(length, reader.Remaining));
    }

    /// <summary>
    /// 把服务端 Demand Active 里的能力集逐个打成一行。
    /// 排查「输入不被处理」这类问题时,服务端自己广告的 Input 能力位才是判断依据:
    /// 它不置 FASTPATH_INPUT,就说明它不打算接收 FastPath 输入。
    /// </summary>
    public static string DescribeCapabilities(byte[] demandActive)
    {
        var all = ExtractCapabilityBytes(demandActive);
        var text = new StringBuilder();
        var i = 0;
        while (i + 4 <= all.Length)
        {
            var type = (ushort)(all[i] | (all[i + 1] << 8));
            var length = all[i + 2] | (all[i + 3] << 8);
            if (length < 4 || i + length > all.Length) break;

            if (text.Length > 0) text.Append("，");
            text.Append($"{CapabilityName(type)}({type}):{length}B");

            // Input 能力集的 inputFlags 在类型/长度之后,偏移 +4。
            if (type == CapInput && length >= 6)
            {
                var flags = (ushort)(all[i + 4] | (all[i + 5] << 8));
                text.Append($" inputFlags=0x{flags:X4}{DescribeInputFlags(flags)}");
            }

            i += length;
        }

        return text.ToString();
    }

    private static string CapabilityName(ushort type) => type switch
    {
        CapGeneral => "General",
        CapBitmap => "Bitmap",
        CapOrder => "Order",
        CapControl => "Control",
        CapActivation => "Activation",
        CapPointer => "Pointer",
        CapShare => "Share",
        CapSound => "Sound",
        CapInput => "Input",
        CapFont => "Font",
        _ => "Unknown",
    };

    /// <summary>INPUT_FLAG_*,MS-RDPBCGR 2.2.7.1.6。</summary>
    private static string DescribeInputFlags(int flags)
    {
        const ushort scanCodes = 0x0001, mouseX = 0x0004, fastPath = 0x0008,
            unicode = 0x0010, fastPath2 = 0x0020, unused1 = 0x0040,
            mouseHWheel = 0x0100, qoe = 0x0200;
        var names = new List<string>();
        if ((flags & scanCodes) != 0) names.Add("SCANCODES");
        if ((flags & mouseX) != 0) names.Add("MOUSEX");
        if ((flags & fastPath) != 0) names.Add("FASTPATH_INPUT");
        if ((flags & unicode) != 0) names.Add("UNICODE");
        if ((flags & fastPath2) != 0) names.Add("FASTPATH_INPUT2");
        if ((flags & unused1) != 0) names.Add("UNUSED1");
        if ((flags & mouseHWheel) != 0) names.Add("MOUSE_HWHEEL");
        if ((flags & qoe) != 0) names.Add("QOE_TIMESTAMPS");
        return names.Count == 0 ? "" : "(" + string.Join("|", names) + ")";
    }

    /// <summary>本端会广告的能力集类型(回显对照用)。</summary>
    public static readonly ushort[] AdvertisedTypes =
        [CapGeneral, CapBitmap, CapOrder, CapInput, CapPointer, CapShare, CapFont, CapControl, CapActivation, CapSound];

    /// <summary>从 Demand Active 里把这些类型的原样字节拼成能力集(保持服务端取值)。</summary>
    public static (byte[] Caps, int Count) FilterCapabilityBytes(byte[] demandActive, ushort[] types)
    {
        var all = ExtractCapabilityBytes(demandActive);
        var writer = new RdpWriter();
        var count = 0;
        var i = 0;
        while (i + 4 <= all.Length)
        {
            var type = (ushort)(all[i] | (all[i + 1] << 8));
            var length = all[i + 2] | (all[i + 3] << 8);
            if (length < 4 || i + length > all.Length) break;
            if (Array.IndexOf(types, type) >= 0)
            {
                writer.Raw(all.AsSpan(i, length));
                count++;
            }
            i += length;
        }
        return (writer.ToArray(), count);
    }

    public static byte[] BuildCapabilitySets(ushort width, ushort height, bool soundEnabled = false) =>
        new RdpWriter()
            .Raw(BuildGeneral())
            .Raw(BuildBitmap(width, height))
            .Raw(BuildOrder())
            .Raw(BuildInput())
            .Raw(BuildPointer())
            .Raw(BuildShare())
            .Raw(BuildFont())
            .Raw(BuildControl())
            .Raw(BuildActivation())
            .Raw(BuildSound(soundEnabled))
            .ToArray();

    /// <summary>General(24 字节):协议版本、平台类型、压缩能力。</summary>
    private static byte[] BuildGeneral() =>
        new RdpWriter()
            .UInt16(CapGeneral).UInt16(24)
            .UInt16(1)              // osMajorType = OSMAJORTYPE_WINDOWS
            .UInt16(3)              // osMinorType = OSMINORTYPE_WINDOWS_NT
            .UInt16(0x0200)         // protocolVersion = TS_CAPS_PROTOCOLVERSION
            .UInt16(0)              // pad2octetsA
            .UInt16(0)              // compressionTypes = 不支持压缩
            .UInt16(0x0001)         // extraFlags = FASTPATH_OUTPUT_SUPPORTED(实测:不置这一位服务端不给画面)
            .UInt16(0)              // updateCapabilityFlag
            .UInt16(0)              // remoteUnshareFlag
            .UInt16(0)              // compressionLevel
            .Byte(1)                // refreshRectSupport = TRUE(本端会发 Refresh Rect 补绘,置 0 服务端可不理)
            .Byte(0)                // suppressOutputSupport
            .ToArray();

    /// <summary>
    /// Bitmap(28 字节)。位深声明 32bpp:服务端按这里下发的深度决定贴片格式,
    /// 声明 16 就只能拿到 RGB565(颜色被压成 5/6/5,深色渐变直接出色带)。
    /// 32bpp 还要配合 Client Core Data 的「想要 32bpp 会话」标志一起用,单独改这里无效。
    /// bitmapCompressionFlag 必须为 1 —— 置 0 会被服务端以 ERRINFO_BADCAPABILITIES
    /// 拒绝(Set Error Info 0x2F 后直接断链),和位深声明无关。
    /// </summary>
    private static byte[] BuildBitmap(ushort width, ushort height) =>
        new RdpWriter()
            .UInt16(CapBitmap).UInt16(28)
            .UInt16(ColorDepth)     // preferredBitsPerPixel = 32bpp(BGRA)
            .UInt16(1)              // receive1BitPerPixel
            .UInt16(1)              // receive4BitsPerPixel
            .UInt16(1)              // receive8BitsPerPixel
            .UInt16(width)          // desktopWidth
            .UInt16(height)         // desktopHeight
            .UInt16(0)              // pad2octets
            .UInt16(1)              // desktopResizeFlag
            .UInt16(1)              // bitmapCompressionFlag = TRUE(必填,否则 BADCAPABILITIES)
            .Byte(0)                // highColorFlags
            .Byte(0)                // drawingFlags
            .UInt16(1)              // multipleRectangleSupport
            .UInt16(0)              // pad2octetsB
            .ToArray();

    /// <summary>
    /// Order(88 字节):orderSupport 全 0 = 不支持任何绘图命令,只收位图。
    /// 但 orderFlags / textFlags 不能为 0 —— 实测全 0 会被服务端以
    /// ERRINFO_BADCAPABILITIES 拒绝(见探针变体 32/33 的对照结果)。
    /// </summary>
    private static byte[] BuildOrder() =>
        new RdpWriter()
            .UInt16(CapOrder).UInt16(88)
            .Raw(new byte[16])      // terminalDescriptor
            .UInt32(0)              // pad4octetsA
            .UInt16(1)              // desktopSaveXGranularity
            .UInt16(20)             // desktopSaveYGranularity
            .UInt16(0)              // pad2octetsA
            .UInt16(1)              // maximumOrderLevel = ORD_LEVEL_1_ORDERS
            .UInt16(0)              // numberFonts
            .UInt16(0x002A)         // orderFlags(实测必须非 0)
            .Raw(new byte[32])      // orderSupport(全 0)
            .UInt16(0x06A1)         // textFlags(实测必须非 0)
            .UInt16(0)              // orderSupportExFlags
            .UInt32(0)              // pad4octetsB
            .UInt32(0x00038400)     // desktopSaveSize
            .UInt16(0)              // pad2octetsC
            .UInt16(0)              // pad2octetsD
            .UInt16(0x04E4)         // textANSICodePage(1252)
            .UInt16(0)              // pad2octetsE
            .ToArray();

    /// <summary>
    /// 本端广告的 inputFlags:含 SCANCODES/MOUSEX/FASTPATH_INPUT/UNICODE/FASTPATH_INPUT2/UNUSED1/
    /// MOUSE_HWHEEL/QOE_TIMESTAMPS。FASTPATH_INPUT(0x0008) 是「我接受 FastPath 输入事件」的声明,
    /// 缺了它本端发的键盘/鼠标 FastPath 输入服务端可以整包忽略。
    /// </summary>
    private const ushort DefaultInputFlags = 0x037D;
    
    // 探针覆盖开关 TALOS_INPUT_FLAGS 已收进 RdpDiagnostics.InputFlagsOverride。
    
    /// <summary>
    /// Input(88 字节):键盘布局/类型,服务端据此解释键盘事件。
    /// inputFlags 填 0 会被服务端拒绝。
    /// </summary>
    private static byte[] BuildInput()
    {
        var ime = new byte[64];
        return new RdpWriter()
            .UInt16(CapInput).UInt16(88)
            .UInt16(RdpDiagnostics.InputFlagsOverride ?? DefaultInputFlags)  // inputFlags
            .UInt16(0)              // pad2octetsA
            .UInt32(0x00000409)     // keyboardLayout = 美式
            .UInt32(4)              // keyboardType = IBM 增强
            .UInt32(0)              // keyboardSubType
            .UInt32(12)             // keyboardFunctionKey
            .Raw(ime)               // imeFileName[64]
            .ToArray();
    }

    /// <summary>
    /// Pointer(10 字节):彩色指针 + 单色指针都收,两边缓存都开 32 格。
    /// 只报单色(colorPointerFlag=0)时服务端会把彩色光标压成单色 AND/XOR 掩码,阴影与半透明全丢;
    /// 缓存大小不能全为 0,否则服务端报 NOCURSORCACHE。
    /// </summary>
    private static byte[] BuildPointer() =>
        new RdpWriter()
            .UInt16(CapPointer).UInt16(10)
            .UInt16(1)              // colorPointerFlag = TRUE
            .UInt16(32)             // colorPointerCacheSize
            .UInt16(32)             // pointerCacheSize(单色指针缓存)
            .ToArray();

    /// <summary>Share(8 字节):多会话共享标识,客户端固定 nodeID = 0。</summary>
    private static byte[] BuildShare() =>
        new RdpWriter()
            .UInt16(CapShare).UInt16(8)
            .UInt16(0)              // nodeID
            .UInt16(0)              // pad2octets
            .ToArray();

    /// <summary>Font(8 字节):不接受服务端字体。</summary>
    private static byte[] BuildFont() =>
        new RdpWriter()
            .UInt16(CapFont).UInt16(8)
            .UInt16(0)              // supportFlags
            .UInt16(0)              // pad2octets
            .ToArray();

    /// <summary>Control(12 字节):不请求自动接管,其余保持默认。</summary>
    private static byte[] BuildControl() =>
        new RdpWriter()
            .UInt16(CapControl).UInt16(12)
            .UInt16(0)              // controlFlags
            .UInt16(0)              // remoteDetachFlag
            .UInt16(2)              // controlInterest
            .UInt16(2)              // detachInterest
            .ToArray();

    /// <summary>Activation(12 字节):四个助记键相关标志全 0。</summary>
    private static byte[] BuildActivation() =>
        new RdpWriter()
            .UInt16(CapActivation).UInt16(12)
            .UInt16(0)              // helpKeyFlag
            .UInt16(0)              // helpKeyIndexFlag
            .UInt16(0)              // helpExtendedKeyFlag
            .UInt16(0)              // windowManagerKeyFlag
            .ToArray();

    /// <summary>Sound(8 字节):声音重定向启用时报 SOUND_BEEPS_FLAG,否则全 0。</summary>
    private static byte[] BuildSound(bool enabled) =>
        new RdpWriter()
            .UInt16(CapSound).UInt16(8)
            .UInt16(enabled ? 1 : 0) // soundFlags = SOUND_BEEPS_FLAG
            .UInt16(0)               // pad2octetsA
            .ToArray();

    /// <summary>剥掉可能存在的 4 字节 TS_SECURITY_HEADER(TLS 下服务端实测不带)。</summary>
    private static byte[] WithoutSecurityHeader(byte[] data)
    {
        if (data.Length >= 6 && (data[2] & 0x000F) == 0x0001 && (data[2] & 0x0010) != 0)
            return data;
        if (data.Length > 6 && (data[6] & 0x000F) == 0x0001 && (data[6] & 0x0010) != 0)
            return data[4..];
        return data;
    }
}
