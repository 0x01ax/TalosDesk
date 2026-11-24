using System.IO;
using TalosDesk.Ssh;

namespace TalosDesk.Vnc;

/// <summary>
/// ZRLE(编码 16)解码:zlib 压缩的 64×64 tile 流。
///
/// 【线格式】每个矩形 = U32 压缩长度 + 压缩数据。整条连接只有**一条** zlib 流,
/// 跨矩形持久(和 Tight 的四条流同理),所以复用 SshInflater —— 服务端每段
/// SYNC_FLUSH,喂一段恰好解出一块。
///
/// 【解压后】按行主序铺 64×64 的 tile(右/下边缘的 tile 按矩形实际尺寸截短),
/// 每个 tile 一个 subencoding 字节:
///   0      = 裸 CPIXEL;
///   1      = 纯色,一个 CPIXEL 铺满;
///   2~16   = 打包调色板:N 色 + 按位打包的索引(≤2 色 1 位、≤4 色 2 位、
///            ≤16 色 4 位,高位在前,每行补齐到字节);
///   128    = 纯 RLE(游程长度无条件跟随像素);130~255 = 调色板 RLE
///            (色数 = subencoding-128,索引最高位置位才带游程)。
///   RLE 的游程可跨行但**不跨 tile**;游程长度 = 后续字节累加,255 表示继续。
///
/// 【CPIXEL】我们协商的是 32bpp/24 深度、小端 BGRA(red-shift 16),
/// 紧凑像素就是低 3 字节 B,G,R —— 拷进帧缓冲补个不透明 alpha 即可,不用倒序。
/// </summary>
internal sealed class VncZrleDecoder : IDisposable
{
    private const int MaxRectPixels = 16 * 1024 * 1024;
    private const int TileSize = 64;

    private SshInflater? _zlib;

    /// <summary>读一个 ZRLE 矩形的数据,返回 w×h 的 BGRA(不透明)。</summary>
    public byte[] Read(VncReader reader, int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)w * h > MaxRectPixels)
            throw new VncException($"ZRLE 矩形尺寸不合理: {w}x{h}");

        var length = reader.S32();
        if (length is <= 0 or > 64 * 1024 * 1024)
            throw new VncException($"ZRLE 压缩长度不合理: {length}");
        var compressed = new byte[length];
        reader.ReadExactly(compressed);

        _zlib ??= new SshInflater();
        _zlib.Feed(compressed);
        var plain = _zlib.Inflate();

        // tile 的子编码各自不同,解压后总长不固定 —— 没法预先算期望值,
        // 只能解完后查游标恰好消费完:多了少了都说明流已错位,早炸比画错好。
        var bgra = new byte[w * h * 4];
        var cursor = 0;
        var tilesX = (w + TileSize - 1) / TileSize;
        var tilesY = (h + TileSize - 1) / TileSize;
        for (var ty = 0; ty < tilesY; ty++)
        {
            var tileH = Math.Min(TileSize, h - ty * TileSize);
            for (var tx = 0; tx < tilesX; tx++)
            {
                var tileW = Math.Min(TileSize, w - tx * TileSize);
                DecodeTile(plain, ref cursor, bgra, w, tx * TileSize, ty * TileSize, tileW, tileH);
            }
        }
        if (cursor != plain.Length)
            throw new VncException($"ZRLE tile 数据没对齐: 消费 {cursor},实际 {plain.Length}");
        return bgra;
    }

    private static void DecodeTile(byte[] data, ref int cursor, byte[] bgra, int stride,
        int ox, int oy, int tileW, int tileH)
    {
        var sub = data[cursor++];
        var pixels = tileW * tileH;

        // 写一个像素到矩形缓冲的 (ox+dx, oy+dy)。
        void Put(int index, byte b, byte g, byte r)
        {
            var dst = ((oy + index / tileW) * stride + ox + index % tileW) * 4;
            bgra[dst] = b;
            bgra[dst + 1] = g;
            bgra[dst + 2] = r;
            bgra[dst + 3] = 0xFF;
        }

        switch (sub)
        {
            case 0: // 裸 CPIXEL
                for (var i = 0; i < pixels; i++)
                {
                    Put(i, data[cursor], data[cursor + 1], data[cursor + 2]);
                    cursor += 3;
                }
                return;

            case 1: // 纯色
            {
                byte b = data[cursor], g = data[cursor + 1], r = data[cursor + 2];
                cursor += 3;
                for (var i = 0; i < pixels; i++)
                    Put(i, b, g, r);
                return;
            }

            case >= 2 and <= 16: // 打包调色板
            {
                var count = sub;
                var palette = new byte[count * 3];
                Array.Copy(data, cursor, palette, 0, palette.Length);
                cursor += palette.Length;

                var bits = count <= 2 ? 1 : count <= 4 ? 2 : 4;
                var rowBytes = (tileW * bits + 7) / 8;
                for (var y = 0; y < tileH; y++)
                {
                    var rowStart = cursor + y * rowBytes;
                    for (var x = 0; x < tileW; x++)
                    {
                        var bit = x * bits;
                        var index = (data[rowStart + (bit >> 3)] >> (8 - bits - (bit & 7))) & ((1 << bits) - 1);
                        if (index >= count)
                            throw new VncException($"ZRLE 调色板索引越界: {index} >= {count}");
                        var src = index * 3;
                        Put(y * tileW + x, palette[src], palette[src + 1], palette[src + 2]);
                    }
                }
                cursor += rowBytes * tileH;
                return;
            }

            case 128: // 纯 RLE
                ReadRle(data, ref cursor, pixels, null, 0, Put);
                return;

            case >= 130 and <= 255: // 调色板 RLE
            {
                var count = sub - 128;
                var palette = new byte[count * 3];
                Array.Copy(data, cursor, palette, 0, palette.Length);
                cursor += palette.Length;
                ReadRle(data, ref cursor, pixels, palette, count, Put);
                return;
            }

            default:
                throw new VncException($"不支持的 ZRLE 子编码 {sub}");
        }
    }

    /// <summary>
    /// RLE 游程:先读一个像素(裸 CPIXEL 或调色板索引)。
    /// 纯 RLE 的游程长度**无条件跟随**;调色板 RLE 只有索引最高位置位才带游程。
    /// 长度编码:逐字节累加,读到不足 255 的字节为止,至少 1 个像素。
    /// 游程不跨 tile,剩余像素不够就截断(协议保证服务端不会发超)。
    /// </summary>
    private static void ReadRle(byte[] data, ref int cursor, int pixels, byte[]? palette, int count,
        Action<int, byte, byte, byte> put)
    {
        var done = 0;
        while (done < pixels)
        {
            byte b, g, r;
            var first = data[cursor++];
            var hasRun = true;
            if (palette is null)
            {
                b = first;
                g = data[cursor++];
                r = data[cursor++];
            }
            else
            {
                var index = first & 0x7F;
                if (index >= count)
                    throw new VncException($"ZRLE 调色板索引越界: {index} >= {count}");
                var src = index * 3;
                b = palette[src];
                g = palette[src + 1];
                r = palette[src + 2];
                hasRun = (first & 0x80) != 0;
            }

            var run = 1;
            if (hasRun)
            {
                int more;
                do
                {
                    more = data[cursor++];
                    run += more;
                } while (more == 255);
            }

            var take = Math.Min(run, pixels - done);
            for (var i = 0; i < take; i++)
                put(done + i, b, g, r);
            done += take;
        }
    }

    public void Dispose() => _zlib?.Dispose();
}