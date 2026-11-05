using System.IO;
using System.IO.Compression;

namespace RdpProbe;

/// <summary>
/// 最小 PNG 编码器(仅 RGBA8、不隔行)。
/// 探针把帧缓冲落成 PNG 才能用眼睛确认「真的画出桌面了」,
/// 为此引第三方图像库不值得,自己拼几个 chunk 足够。
/// </summary>
internal static class PngWriter
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>写 PNG。输入是 BGRA(和 <c>RdpFramebuffer.Pixels</c> 一致)。</summary>
    public static void SaveBgra(string path, int width, int height, byte[] bgra)
    {
        var stride = width * 4;
        var raw = new byte[height * (1 + stride)];
        for (var y = 0; y < height; y++)
        {
            var dst = y * (1 + stride);
            raw[dst] = 0;                       // filter = None
            for (var x = 0; x < width; x++)
            {
                var s = y * stride + x * 4;
                var d = dst + 1 + x * 4;
                raw[d] = bgra[s + 2];           // R
                raw[d + 1] = bgra[s + 1];       // G
                raw[d + 2] = bgra[s];           // B
                raw[d + 3] = bgra[s + 3];       // A
            }
        }

        var ihdr = new byte[13];
        WriteBigEndian(ihdr, 0, (uint)width);
        WriteBigEndian(ihdr, 4, (uint)height);
        ihdr[8] = 8;    // bit depth
        ihdr[9] = 6;    // color type = RGBA
        ihdr[10] = 0;   // compression
        ihdr[11] = 0;   // filter
        ihdr[12] = 0;   // interlace

        byte[] compressed;
        using (var buffer = new MemoryStream())
        {
            using (var zlib = new ZLibStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                zlib.Write(raw, 0, raw.Length);
            compressed = buffer.ToArray();
        }

        using var file = File.Create(path);
        file.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        WriteChunk(file, "IHDR", ihdr);
        WriteChunk(file, "IDAT", compressed);
        WriteChunk(file, "IEND", []);
    }

    private static void WriteChunk(Stream stream, string type, byte[] data)
    {
        var header = new byte[8];
        WriteBigEndian(header, 0, (uint)data.Length);
        header[4] = (byte)type[0];
        header[5] = (byte)type[1];
        header[6] = (byte)type[2];
        header[7] = (byte)type[3];
        stream.Write(header);

        if (data.Length > 0)
            stream.Write(data);

        var crc = Crc32(header, 4, 4);
        crc = Crc32(data, 0, data.Length, crc) ^ 0xFFFFFFFF;
        Span<byte> tail = stackalloc byte[4];
        tail[0] = (byte)(crc >> 24);
        tail[1] = (byte)(crc >> 16);
        tail[2] = (byte)(crc >> 8);
        tail[3] = (byte)crc;
        stream.Write(tail);
    }

    private static void WriteBigEndian(byte[] buffer, int offset, uint value)
    {
        buffer[offset] = (byte)(value >> 24);
        buffer[offset + 1] = (byte)(value >> 16);
        buffer[offset + 2] = (byte)(value >> 8);
        buffer[offset + 3] = (byte)value;
    }

    /// <summary>累计 CRC32。seed 是上一段的「未取反」中间值,收尾时由调用方取反。</summary>
    private static uint Crc32(byte[] data, int offset, int count, uint seed = 0xFFFFFFFF)
    {
        var crc = seed;
        for (var i = 0; i < count; i++)
            crc = CrcTable[(crc ^ data[offset + i]) & 0xFF] ^ (crc >> 8);
        return crc;
    }

    private static uint[] BuildCrcTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
            table[n] = c;
        }
        return table;
    }
}
