using System.Buffers.Binary;

namespace TalosDesk.Rdp;

/// <summary>
/// 调色板更新(TS_UPDATE_PALETTE / FastPath Palette,MS-RDPBCGR 2.2.9.1.1.3.2)。
/// 两种路径的载荷布局相同:updateType(2)=0x0002 + pad2OctetsA(2) + colorCount(4) +
/// 每项 3 字节 RGB(red, green, blue)。解出来统一存成 256 项 BGRA(和帧缓冲同序),
/// 8bpp 索引位图按索引直接查。
/// </summary>
public static class RdpPaletteUpdate
{
    public const ushort UpdateTypePalette = 0x0002;

    /// <summary>调色板最多 256 项(8bpp 索引范围)。</summary>
    public const int MaxColors = 256;

    /// <summary>输出数组每项 4 字节(B,G,R,A),和帧缓冲像素顺序一致。</summary>
    public const int BytesPerEntry = 4;

    public static byte[] Parse(byte[] data)
    {
        if (data.Length < 8)
            throw new RdpException($"调色板更新载荷不足:{data.Length} 字节,至少 8 字节");

        var updateType = BinaryPrimitives.ReadUInt16LittleEndian(data);
        if (updateType != UpdateTypePalette)
            throw new RdpException($"调色板更新里的 updateType 不是 UPDATETYPE_PALETTE:0x{updateType:X4}");

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(4, 4));
        if (count > MaxColors)
            count = MaxColors;

        var available = (data.Length - 8) / 3;
        if (count > (uint)available)
            throw new RdpException($"调色板更新声明 {count} 色,但只带了 {available} 项");

        // 未声明的项留成不透明黑,免得 8bpp 索引越界时贴出透明像素。
        var palette = new byte[MaxColors * BytesPerEntry];
        for (var i = 3; i < palette.Length; i += BytesPerEntry)
            palette[i] = 0xFF;

        for (var i = 0; i < (int)count; i++)
        {
            var src = 8 + i * 3;
            var dst = i * BytesPerEntry;
            palette[dst] = data[src + 2];     // B
            palette[dst + 1] = data[src + 1]; // G
            palette[dst + 2] = data[src];     // R
        }

        return palette;
    }
}
