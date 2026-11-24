using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Ssh;

namespace TalosDesk.Vnc;

/// <summary>
/// Tight(编码 7)解码:Fill / JPEG / Basic(Copy/Palette/Gradient 三种 filter)。
///
/// 【线格式】每个矩形一个 compression-control 字节:
///   低半字节 = 四条 zlib 流的复位标志(0x01/0x02/0x04/0x08);
///   bit7=0 时为 Basic:bit5-4 选 zlib 流,bit6 表示后面跟一个 filter id
///   (0 Copy / 1 Palette / 2 Gradient);bit7=1 时高半字节 0x8=Fill、0x9=JPEG。
///
/// 【两条容易踩的规矩】
/// 1. Basic 的数据不足 12 字节时**不压缩、也没有长度前缀**,直接按尺寸裸读;
///    够 12 字节才是 compact length + zlib 数据。
/// 2. 四条 zlib 流跨矩形持久(和 SSH 压缩同一种连续流),只有复位标志才重建。
///    所以这里直接复用 SshInflater —— 它就是「推转拉的常驻 zlib  inflate 流」,
///    每段 SYNC_FLUSH 恰好解出一块,契约由 SshZlibTests/SshInflateBoundaryTests 钉着。
///
/// 【TPIXEL】我们协商的是 32bpp/24 深度真彩(red-shift 16),Tight 的紧凑像素
/// 是 3 字节、按 shift 从高到低排 —— 即 R,G,B。转成帧缓冲的 BGRA 时倒一下。
/// </summary>
internal sealed class VncTightDecoder : IDisposable
{
    private const int MaxRectPixels = 16 * 1024 * 1024;

    private readonly SshInflater?[] _streams = new SshInflater?[4];

    /// <summary>读一个 Tight 矩形的数据,返回 w×h 的 BGRA(不透明)。</summary>
    public byte[] Read(VncReader reader, int w, int h)
    {
        if (w <= 0 || h <= 0 || (long)w * h > MaxRectPixels)
            throw new VncException($"Tight 矩形尺寸不合理: {w}x{h}");

        var ctl = reader.U8();

        // 复位标志在低半字节,与 Basic/Fill/JPEG 的选择无关。
        for (var i = 0; i < 4; i++)
        {
            if ((ctl & (1 << i)) != 0)
            {
                _streams[i]?.Dispose();
                _streams[i] = null;
            }
        }

        if ((ctl & 0x80) != 0)
        {
            var method = ctl >> 4;
            switch (method)
            {
                case 0x8: // Fill:一个 TPIXEL 铺满整块
                {
                    Span<byte> rgb = stackalloc byte[3];
                    reader.ReadExactly(rgb);
                    var bgra = new byte[w * h * 4];
                    for (var i = 0; i < bgra.Length; i += 4)
                    {
                        bgra[i] = rgb[2];
                        bgra[i + 1] = rgb[1];
                        bgra[i + 2] = rgb[0];
                        bgra[i + 3] = 0xFF;
                    }
                    return bgra;
                }
                case 0x9: // JPEG:compact length + 完整 JFIF
                {
                    var length = ReadCompactLength(reader);
                    var jpeg = new byte[length];
                    reader.ReadExactly(jpeg);
                    return DecodeJpeg(jpeg, w, h);
                }
                default:
                    throw new VncException($"不支持的 Tight 压缩类型 0x{method:X2}");
            }
        }

        return ReadBasic(reader, ctl, w, h);
    }

    private byte[] ReadBasic(VncReader reader, int ctl, int w, int h)
    {
        var streamId = (ctl >> 4) & 3;
        var filter = (ctl & 0x40) != 0 ? reader.U8() : 0;

        byte[] rgb;
        switch (filter)
        {
            case 0: // Copy:裸 TPIXEL
                rgb = ReadData(reader, streamId, w * h * 3);
                break;

            case 1: // Palette:调色板 + 索引
            {
                var count = reader.U8() + 1; // 线上存的是 numColors-1
                var palette = new byte[count * 3];
                reader.ReadExactly(palette);

                // ≤2 色按位打包(每行补齐到字节),否则一像素一字节。
                var rowBytes = count <= 2 ? (w + 7) / 8 : w;
                var indices = ReadData(reader, streamId, rowBytes * h);

                rgb = new byte[w * h * 3];
                for (var y = 0; y < h; y++)
                {
                    for (var x = 0; x < w; x++)
                    {
                        var index = count <= 2
                            ? (indices[y * rowBytes + (x >> 3)] >> (7 - (x & 7))) & 1
                            : indices[y * w + x];
                        if (index >= count)
                            throw new VncException($"Tight 调色板索引越界: {index} >= {count}");
                        var src = index * 3;
                        var dst = (y * w + x) * 3;
                        rgb[dst] = palette[src];
                        rgb[dst + 1] = palette[src + 1];
                        rgb[dst + 2] = palette[src + 2];
                    }
                }
                return ToBgra(rgb);
            }

            case 2: // Gradient:存的是与「左+上-左上」预测值的差
                rgb = ReadData(reader, streamId, w * h * 3);
                UndoGradient(rgb, w, h);
                break;

            default:
                throw new VncException($"不支持的 Tight filter {filter}");
        }

        return ToBgra(rgb);
    }

    /// <summary>
    /// 不足 12 字节裸读;否则 compact length + zlib(走第 streamId 条常驻流)。
    /// </summary>
    private byte[] ReadData(VncReader reader, int streamId, int size)
    {
        if (size < 12)
        {
            var raw = new byte[size];
            reader.ReadExactly(raw);
            return raw;
        }

        var length = ReadCompactLength(reader);
        var compressed = new byte[length];
        reader.ReadExactly(compressed);

        var stream = _streams[streamId] ??= new SshInflater();
        stream.Feed(compressed);
        var plain = stream.Inflate();
        if (plain.Length != size)
            throw new VncException($"Tight 解压尺寸不符: 期望 {size},实际 {plain.Length}");
        return plain;
    }

    /// <summary>
    /// compact length:1~3 字节,每字节低 7 位有效、最高位是续标(第三字节无续标)。
    /// </summary>
    internal static int ReadCompactLength(VncReader reader)
    {
        var b = reader.U8();
        var length = b & 0x7F;
        if ((b & 0x80) != 0)
        {
            b = reader.U8();
            length |= (b & 0x7F) << 7;
            if ((b & 0x80) != 0)
            {
                b = reader.U8();
                length |= b << 14;
            }
        }

        if (length > MaxRectPixels * 3)
            throw new VncException($"Tight 数据长度不合理: {length}");
        return length;
    }

    /// <summary>
    /// Gradient 逆变换:预测值 = clamp(左 + 上 - 左上, 0, 255),
    /// 真值 = (预测 + 差) mod 256。行主序遍历,左/上/左上此刻都已还原。
    /// </summary>
    private static void UndoGradient(byte[] rgb, int w, int h)
    {
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 3;
                for (var c = 0; c < 3; c++)
                {
                    var left = x > 0 ? rgb[i - 3 + c] : 0;
                    var up = y > 0 ? rgb[i - w * 3 + c] : 0;
                    var upLeft = x > 0 && y > 0 ? rgb[i - w * 3 - 3 + c] : 0;
                    var predicted = Math.Clamp(left + up - upLeft, 0, 255);
                    rgb[i + c] = (byte)((predicted + rgb[i + c]) & 0xFF);
                }
            }
        }
    }

    private static byte[] ToBgra(byte[] rgb)
    {
        var bgra = new byte[rgb.Length / 3 * 4];
        for (var i = 0; i < rgb.Length / 3; i++)
        {
            bgra[i * 4] = rgb[i * 3 + 2];
            bgra[i * 4 + 1] = rgb[i * 3 + 1];
            bgra[i * 4 + 2] = rgb[i * 3];
            bgra[i * 4 + 3] = 0xFF;
        }
        return bgra;
    }

    /// <summary>
    /// JPEG 用 WPF 内置解码器(零新依赖)。解出来统一转 Bgra32 再按目标步长拷,
    /// 解码器自己的行对齐不用操心。
    /// </summary>
    private static byte[] DecodeJpeg(byte[] jpeg, int w, int h)
    {
        BitmapFrame frame;
        try
        {
            var decoder = BitmapDecoder.Create(new MemoryStream(jpeg),
                BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            frame = decoder.Frames[0];
        }
        catch (Exception ex) when (ex is NotSupportedException or FileFormatException)
        {
            throw new VncException($"Tight JPEG 数据解不开: {ex.Message}");
        }

        if (frame.PixelWidth != w || frame.PixelHeight != h)
            throw new VncException($"Tight JPEG 尺寸与矩形不符: {frame.PixelWidth}x{frame.PixelHeight} != {w}x{h}");

        BitmapSource source = frame.Format == PixelFormats.Bgra32
            ? frame
            : new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        var bgra = new byte[w * h * 4];
        source.CopyPixels(bgra, w * 4, 0);
        return bgra;
    }

    public void Dispose()
    {
        foreach (var stream in _streams)
            stream?.Dispose();
    }
}