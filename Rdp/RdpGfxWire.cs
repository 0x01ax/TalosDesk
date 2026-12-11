using System;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEGFX 的「信封 + 命令头」这一层:拆 RDP_SEGMENTED_DATA、解 RDP8 bulk 压缩、
/// 认命令号,外加客户端要回给服务端的 FRAME_ACKNOWLEDGE。
///
/// 信封口径(MS-RDPEGFX 2.2.5.1):
/// <code>
///   0xE0 = 单段:descriptor(1) | header(1) | bulkData[]
///   0xE1 = 多段:descriptor(1) | 段数(2) | 解压后总长(4) | 段长(4)+段数据[]
///   header 的 0x20 位置起来表示这段是 RDP8 压缩过的
/// </code>
///
/// 解压器必须一条通道一个实例、跨报文复用 —— RDP8 的历史缓冲是连续的,
/// 每条报文新建一个就指不回前一条的内容。
/// </summary>
public sealed class RdpGfxWire
{
    public const ushort CmdWireToSurface1 = 0x0001;
    public const ushort CmdWireToSurface2 = 0x0002;
    public const ushort CmdDeleteEncodingContext = 0x0003;
    public const ushort CmdSolidFill = 0x0004;
    public const ushort CmdSurfaceToSurface = 0x0005;
    public const ushort CmdSurfaceToCache = 0x0006;
    public const ushort CmdCacheToSurface = 0x0007;
    public const ushort CmdEvictCacheEntry = 0x0008;
    public const ushort CmdCreateSurface = 0x0009;
    public const ushort CmdDeleteSurface = 0x000A;
    public const ushort CmdStartFrame = 0x000B;
    public const ushort CmdEndFrame = 0x000C;
    public const ushort CmdFrameAcknowledge = 0x000D;
    public const ushort CmdResetGraphics = 0x000E;
    public const ushort CmdMapSurfaceToOutput = 0x000F;
    public const ushort CmdCacheImportOffer = 0x0010;
    public const ushort CmdCacheImportReply = 0x0011;
    public const ushort CmdCapsAdvertise = 0x0012;
    public const ushort CmdCapsConfirm = 0x0013;
    public const ushort CmdMapSurfaceToWindow = 0x0015;
    public const ushort CmdMapSurfaceToScaledOutput = 0x0017;
    public const ushort CmdMapSurfaceToScaledWindow = 0x0018;

    public const ushort CodecUncompressed = 0x0000;
    public const ushort CodecClearCodec = 0x0008;
    public const ushort CodecProgressive = 0x0009;
    public const ushort CodecPlanar = 0x000A;
    public const ushort CodecAvc420 = 0x000B;
    public const ushort CodecAlpha = 0x000C;
    public const ushort CodecProgressiveV2 = 0x000D;
    public const ushort CodecAvc444 = 0x000E;
    public const ushort CodecAvc444v2 = 0x000F;

    private const byte SegmentedSingle = 0xE0;
    private const byte SegmentedMultipart = 0xE1;
    private const byte PacketCompressed = 0x20;

    /// <summary>RDPGFX_HEADER 长度:cmdId(2) + flags(2) + length(4),length 含自己。</summary>
    public const int HeaderSize = 8;

    private readonly Rdp8BulkDecompressor _bulk = new();

    /// <summary>最近一次拆包失败的原因。</summary>
    public string LastError { get; private set; } = "";

    /// <summary>
    /// 把一条通道报文拆成内层明文(若干条 RDPGFX 命令首尾相接)。
    /// 失败时 <paramref name="plain"/> 为 null,原因在 <see cref="LastError"/>。
    /// </summary>
    public bool TryUnwrap(ReadOnlySpan<byte> payload, out byte[] plain, out string note)
    {
        plain = [];
        note = "";
        LastError = "";

        if (payload.Length < 2)
        {
            LastError = $"过短({payload.Length} 字节)";
            return false;
        }

        var descriptor = payload[0];

        if (descriptor == SegmentedSingle)
        {
            if (!UnwrapBulkData(payload[2..], payload[1], out plain, out var how))
                return false;

            note = $"[单段 {how}]";
            return true;
        }

        if (descriptor == SegmentedMultipart)
        {
            if (payload.Length < 7)
            {
                LastError = "多段头过短";
                return false;
            }

            var segments = (int)(payload[1] | (payload[2] << 8));
            var total = (int)(payload[3] | (payload[4] << 8) | (payload[5] << 16) | (payload[6] << 24));
            var parts = new byte[Math.Max(total, 0)];
            var written = 0;
            var offset = 7;
            var compressed = 0;
            var segInfo = new List<string>();

            for (var i = 0; i < segments; i++)
            {
                if (offset + 4 > payload.Length)
                {
                    LastError = $"第 {i} 段头越界";
                    return false;
                }

                var size = (int)(payload[offset] | (payload[offset + 1] << 8) |
                    (payload[offset + 2] << 16) | (payload[offset + 3] << 24));
                offset += 4;

                if (size <= 0 || offset + size > payload.Length)
                {
                    LastError = $"第 {i} 段长度 {size} 越界";
                    return false;
                }

                if (!UnwrapBulkData(payload.Slice(offset, size), header: null, out var part, out var how))
                {
                    LastError = $"第 {i} 段{how}";
                    return false;
                }

                offset += size;

                if (how == "已解压")
                    compressed++;

                segInfo.Add($"{size}→{part.Length}{(how == "已解压" ? "c" : "u")}");

                if (written + part.Length > parts.Length)
                    Array.Resize(ref parts, written + part.Length);

                Buffer.BlockCopy(part, 0, parts, written, part.Length);
                written += part.Length;
            }

            if (written != parts.Length)
                Array.Resize(ref parts, written);

            plain = parts;
            note = $"[{segments} 段,声明 {total},解出 {written},{string.Join(" ", segInfo)}]";
            return true;
        }

        // 没有信封:直接把整块当 GFX 报文(理论上不该发生)。
        plain = payload.ToArray();
        note = "[无信封]";
        return true;
    }

    /// <summary>
    /// 解开一段 RDP8_BULK_ENCODED_DATA。<paramref name="header"/> 给 null 时从第一个字节取。
    /// </summary>
    private bool UnwrapBulkData(ReadOnlySpan<byte> data, byte? header, out byte[] plain, out string how)
    {
        how = "";
        plain = [];

        if (header is null)
        {
            if (data.Length < 2)
            {
                how = "数据过短";
                LastError = how;
                return false;
            }

            header = data[0];
            data = data[1..];
        }

        if ((header.Value & PacketCompressed) == 0)
        {
            // 未压缩段也要记进 RDP8 历史:后面压缩段的「往回多远」是按这整路明文字节流算的,
            // 服务端经常一条报文里混着两种段。漏了这段,下一条压缩报文就会报「距离 X 超过已输出 Y」
            // 然后整条链错位(Rdp8BulkDecompressor.Append 的注释里有实测数字)。
            _bulk.Append(data);
            plain = data.ToArray();
            how = "未压缩";
            return true;
        }

        if (!_bulk.TryDecompress(data, out plain))
        {
            how = $"解压失败({_bulk.LastError})";
            LastError = how;
            return false;
        }

        how = "已解压";
        return true;
    }

    /// <summary>
    /// FRAME_ACKNOWLEDGE:客户端收完一帧要回这条,不然服务端会把帧积在队列里
    /// (它的窗口有限,不回就等于让它一路减速到停)。
    ///
    /// 布局是 header(8) + queueDepth(4) + frameId(4) + totalFramesDecoded(4) = 20 字节,
    /// 不是 16 —— queueDepth 这一格很容易漏(MS-RDPEGFX 2.2.2.13)。
    /// 漏了它服务端会把 frameId 读成 queueDepth、把 totalFramesDecoded 读成 frameId,
    /// 最后一格没有数据 → 它立即断开连接。(实测:回 16 字节版,首帧之后立刻断;
    /// 不回 ack 则能多撑两帧 —— 两种症状不一样,能互相互证。)
    ///
    /// queueDepth=0 = QUEUE_DEPTH_UNAVAILABLE,即「不报本地还积着多少字节」,
    /// 系统自带远程桌面默认也这么回。
    /// </summary>
    public static byte[] BuildFrameAcknowledge(uint frameId, uint totalFramesDecoded) =>
        new RdpWriter()
            .UInt16(CmdFrameAcknowledge)
            .UInt16(0)
            .UInt32(HeaderSize + 12)
            .UInt32(0)                    // queueDepth
            .UInt32(frameId)
            .UInt32(totalFramesDecoded)
            .ToArray();

    public static string CommandName(ushort cmd) => cmd switch
    {
        CmdWireToSurface1 => "WIRE_TO_SURFACE_1",
        CmdWireToSurface2 => "WIRE_TO_SURFACE_2",
        CmdDeleteEncodingContext => "DELETE_ENCODING_CONTEXT",
        CmdSolidFill => "SOLID_FILL",
        CmdSurfaceToSurface => "SURFACE_TO_SURFACE",
        CmdSurfaceToCache => "SURFACE_TO_CACHE",
        CmdCacheToSurface => "CACHE_TO_SURFACE",
        CmdEvictCacheEntry => "EVICT_CACHE_ENTRY",
        CmdCreateSurface => "CREATE_SURFACE",
        CmdDeleteSurface => "DELETE_SURFACE",
        CmdStartFrame => "START_FRAME",
        CmdEndFrame => "END_FRAME",
        CmdFrameAcknowledge => "FRAME_ACKNOWLEDGE",
        CmdResetGraphics => "RESET_GRAPHICS",
        CmdMapSurfaceToOutput => "MAP_SURFACE_TO_OUTPUT",
        CmdCacheImportOffer => "CACHE_IMPORT_OFFER",
        CmdCacheImportReply => "CACHE_IMPORT_REPLY",
        CmdCapsAdvertise => "CAPS_ADVERTISE",
        CmdCapsConfirm => "CAPS_CONFIRM",
        CmdMapSurfaceToWindow => "MAP_SURFACE_TO_WINDOW",
        CmdMapSurfaceToScaledOutput => "MAP_SURFACE_TO_SCALED_OUTPUT",
        CmdMapSurfaceToScaledWindow => "MAP_SURFACE_TO_SCALED_WINDOW",
        _ => "",
    };

    public static string CodecName(ushort codec) => codec switch
    {
        CodecUncompressed => "UNCOMPRESSED",
        0x0003 => "CAVIDEO",
        CodecClearCodec => "CLEARCODEC",
        CodecProgressive => "CA_PROGRESSIVE",
        CodecPlanar => "PLANAR",
        CodecAvc420 => "AVC420",
        CodecAlpha => "ALPHA",
        CodecProgressiveV2 => "CA_PROGRESSIVE_V2",
        CodecAvc444 => "AVC444",
        CodecAvc444v2 => "AVC444v2",
        _ => $"0x{codec:X4}",
    };
}
