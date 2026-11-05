using System.Collections.Generic;

namespace TalosDesk.Rdp;

/// <summary>一条 FastPath 更新:updateHeader 拆出来的类型/分片信息 + 它自己的数据段。</summary>
public readonly record struct FastPathUpdate(int UpdateCode, byte Fragment, byte[] Data);

/// <summary>
/// 拆 TS_FP_UPDATE_PDU 里的 fpOutputUpdates 数组。
/// 每个 TS_FP_UPDATE = updateHeader(1) + [compressionFlags(1)] + size(2) + updateData(size)。
/// updateHeader 位:低 4 位 updateCode、中 2 位 fragmentation、高 2 位 compression。
/// </summary>
public static class RdpFastPath
{
    public const int UpdateTypeOrders = 0x0;
    public const int UpdateTypeBitmap = 0x1;
    public const int UpdateTypePalette = 0x2;
    public const int UpdateTypeSynchronize = 0x3;
    public const int UpdateTypeSurfaceCommands = 0x4;
    public const int UpdateTypePointerHidden = 0x5;
    public const int UpdateTypePointerDefault = 0x6;
    public const int UpdateTypePointerPosition = 0x8;
    public const int UpdateTypeColorPointer = 0x9;
    public const int UpdateTypeCachedPointer = 0xA;
    public const int UpdateTypeNewPointer = 0xB;
    public const int UpdateTypeLargePointer = 0xC;

    public const byte FragmentSingle = 0;
    public const byte FragmentLast = 1;
    public const byte FragmentFirst = 2;
    public const byte FragmentNext = 3;

    /// <summary>compression 位为 0x2 时 updateHeader 后会多一个 compressionFlags 字节。</summary>
    private const int CompressionUsed = 0x2;

    public static List<FastPathUpdate> ParseUpdates(byte[] payload)
    {
        var updates = new List<FastPathUpdate>();
        var pos = 0;

        while (pos + 3 <= payload.Length)
        {
            var header = payload[pos++];
            var updateCode = header & 0x0F;
            var fragment = (byte)((header >> 4) & 0x03);
            var compression = (header >> 6) & 0x03;

            if (compression == CompressionUsed)
            {
                if (pos >= payload.Length)
                    break;
                pos++;
            }

            if (pos + 2 > payload.Length)
                break;

            var size = payload[pos] | (payload[pos + 1] << 8);
            pos += 2;

            // 分片还没拼完时 size 只覆盖本片,这里按原样切出去,由上层决定怎么拼。
            if (size > payload.Length - pos)
                break;

            updates.Add(new FastPathUpdate(updateCode, fragment, payload[pos..(pos + size)]));
            pos += size;
        }

        return updates;
    }

    public static string DescribeType(int updateCode) => updateCode switch
    {
        UpdateTypeOrders => "Orders",
        UpdateTypeBitmap => "Bitmap",
        UpdateTypePalette => "Palette",
        UpdateTypeSynchronize => "Synchronize",
        UpdateTypeSurfaceCommands => "SurfaceCommands",
        UpdateTypePointerHidden => "PointerHidden",
        UpdateTypePointerDefault => "PointerDefault",
        UpdateTypePointerPosition => "PointerPosition",
        UpdateTypeColorPointer => "ColorPointer",
        UpdateTypeCachedPointer => "CachedPointer",
        UpdateTypeNewPointer => "NewPointer",
        UpdateTypeLargePointer => "LargePointer",
        _ => $"未知(0x{updateCode:X})",
    };
}
