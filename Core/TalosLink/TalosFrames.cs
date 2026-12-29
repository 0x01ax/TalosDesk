using System.Buffers.Binary;
using System.IO.Compression;
using System.Numerics;
using System.Runtime.InteropServices;
using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

/// <summary>有界 BGRA 瓦片增量，Brotli 标准压缩；低速链路降低色阶及节拍，没有排队的旧画面。</summary>
internal sealed class TalosFrames
{
    private const int Tile = 64;
    private byte[]? _previous, _tileBuffer, _rawBuffer;
    private int _width, _height;
    internal const int MaxDimension = 8192;
    internal const long MaxPixels = 36_000_000; // 覆盖 4K(8.3M)、超宽 5120×1440 与 8K(33.2M)。
    public static void ValidateSize(int width, int height)
    {
        if (width is < 1 || height is < 1 || width > MaxDimension || height > MaxDimension || (long)width * height > MaxPixels)
            throw new InvalidDataException("TalosLink 画幅超出限制");
    }
    /// <summary>原生 2K/4K 路径不做缩放，仅偶数化边缘 1 像素；需要兼容旧画幅上限时才调用 Scale。</summary>
    public static TalosCapture Fit(TalosCapture capture, int targetWidth, int targetHeight)
    {
        ValidateSize(capture.Width, capture.Height); ValidateSize(targetWidth, targetHeight);
        if (capture.Bgra.Length != (long)capture.Width * capture.Height * 4)
            throw new InvalidDataException("桌面捕获尺寸非法");
        if (targetWidth == capture.Width && targetHeight == capture.Height) return capture;
        var pixels = new byte[targetWidth * targetHeight * 4];
        // 双线性插值缩放：替代原先最近邻抽点（最近邻会让文字笔画断裂、锯齿发毛）。
        // 8 位定点权重（0..256）避免逐像素浮点开销。
        var x0 = new int[targetWidth]; var x1 = new int[targetWidth]; var wx = new int[targetWidth];
        for (var x = 0; x < targetWidth; x++)
        {
            var fx = (x + 0.5) * capture.Width / targetWidth - 0.5;
            var left = Math.Clamp((int)Math.Floor(fx), 0, capture.Width - 1);
            x0[x] = left; x1[x] = Math.Min(left + 1, capture.Width - 1);
            wx[x] = Math.Clamp((int)Math.Round((fx - Math.Floor(fx)) * 256), 0, 256);
            if (fx <= 0) { x0[x] = x1[x] = 0; wx[x] = 0; }
        }
        var source = capture.Bgra;
        var target = pixels;
        for (var y = 0; y < targetHeight; y++)
        {
            var fy = (y + 0.5) * capture.Height / targetHeight - 0.5;
            var top = Math.Clamp((int)Math.Floor(fy), 0, capture.Height - 1);
            var bottom = Math.Min(top + 1, capture.Height - 1);
            var wy = fy <= 0 ? 0 : Math.Clamp((int)Math.Round((fy - Math.Floor(fy)) * 256), 0, 256);
            var row0 = top * capture.Width * 4; var row1 = bottom * capture.Width * 4; var outRow = y * targetWidth * 4;
            for (var x = 0; x < targetWidth; x++)
            {
                var ax = wx[x]; var ay = wy; var axc = 256 - ax; var ayc = 256 - ay;
                var p00 = row0 + x0[x] * 4; var p01 = row0 + x1[x] * 4;
                var p10 = row1 + x0[x] * 4; var p11 = row1 + x1[x] * 4;
                var o = outRow + x * 4;
                target[o] = (byte)((source[p00] * axc + source[p01] * ax) * ayc / 65536 + (source[p10] * axc + source[p11] * ax) * ay / 65536);
                target[o + 1] = (byte)((source[p00 + 1] * axc + source[p01 + 1] * ax) * ayc / 65536 + (source[p10 + 1] * axc + source[p11 + 1] * ax) * ay / 65536);
                target[o + 2] = (byte)((source[p00 + 2] * axc + source[p01 + 2] * ax) * ayc / 65536 + (source[p10 + 2] * axc + source[p11 + 2] * ax) * ay / 65536);
                target[o + 3] = 255;
            }
        }
        NormalizePixels(pixels);
        return new(pixels, targetWidth, targetHeight);
    }
    public static TalosCapture Scale(TalosCapture capture, bool reduced)
    {
        if (capture.Width < 1 || capture.Height < 1 || (long)capture.Width * capture.Height > MaxPixels
            || capture.Bgra.Length != (long)capture.Width * capture.Height * 4)
            throw new InvalidDataException("桌面捕获尺寸非法");
        var ratio = Math.Min(1, Math.Min(1920d / capture.Width, 1080d / capture.Height));
        var width = Math.Max(1, (int)(capture.Width * ratio));
        var height = Math.Max(1, (int)(capture.Height * ratio));
        if (width == capture.Width && height == capture.Height && !reduced) return capture;
        var pixels = new byte[width * height * 4];
        if (width == capture.Width && height == capture.Height) capture.Bgra.CopyTo(pixels, 0);
        else
        {
            var columns = new int[width];
            for (var x = 0; x < width; x++) columns[x] = (int)((long)x * capture.Width / width);
            var source = MemoryMarshal.Cast<byte, uint>(capture.Bgra.AsSpan());
            var target = MemoryMarshal.Cast<byte, uint>(pixels.AsSpan());
            for (var y = 0; y < height; y++)
            {
                var row = (int)((long)y * capture.Height / height) * capture.Width;
                for (var x = 0; x < width; x++) target[y * width + x] = source[row + columns[x]];
            }
        }
        NormalizePixels(pixels, reduced);
        return new(pixels, width, height);
    }
    internal static void NormalizePixels(Span<byte> pixels, bool reduced = false)
    {
        if (!BitConverter.IsLittleEndian)
        {
            for (var at = 0; at < pixels.Length; at += 4)
            { if (reduced) { pixels[at] &= 0xfc; pixels[at + 1] &= 0xfc; pixels[at + 2] &= 0xfc; } pixels[at + 3] = 255; }
            return;
        }
        var words = MemoryMarshal.Cast<byte, uint>(pixels);
        var mask = reduced ? 0x00fcfcfcu : 0x00ffffffu;
        var i = 0;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian)
        {
            var keep = new Vector<uint>(mask); var alpha = new Vector<uint>(0xff000000u);
            for (; i <= words.Length - Vector<uint>.Count; i += Vector<uint>.Count)
                ((new Vector<uint>(words.Slice(i, Vector<uint>.Count)) & keep) | alpha).CopyTo(words.Slice(i));
        }
        for (; i < words.Length; i++) words[i] = (words[i] & mask) | 0xff000000u;
    }
    public double DirtyCoverage { get; private set; }
    public byte[]? Encode(TalosCapture frame, bool force)
    {
        ValidateSize(frame.Width, frame.Height);
        if (frame.Bgra.Length != (long)frame.Width * frame.Height * 4)
            throw new InvalidDataException("TalosLink 像素长度非法");
        force |= _previous is null || _width != frame.Width || _height != frame.Height;
        var tiles = new List<(int X, int Y, int W, int H)>();
        for (var y = 0; y < frame.Height; y += Tile)
            for (var x = 0; x < frame.Width; x += Tile)
            {
                var w = Math.Min(Tile, frame.Width - x); var h = Math.Min(Tile, frame.Height - y);
                var changed = force;
                for (var row = 0; row < h && !changed; row++)
                {
                    var at = ((y + row) * frame.Width + x) * 4;
                    changed = !frame.Bgra.AsSpan(at, w * 4).SequenceEqual(_previous!.AsSpan(at, w * 4));
                }
                if (changed) tiles.Add((x, y, w, h));
            }
        DirtyCoverage = tiles.Sum(t => (long)t.W * t.H) / (double)(frame.Width * frame.Height);
        if (tiles.Count == 0) return null;
        var rawLength = tiles.Sum(t => 16 + t.W * t.H * 4);
        _tileBuffer ??= new byte[16 + Tile * Tile * 4];
        var packet = TalosWire.Pack(writer =>
        {
            writer.Write(frame.Width); writer.Write(frame.Height); writer.Write(force); writer.Write(tiles.Count); writer.Write(rawLength);
            using var compressed = new BrotliStream(writer.BaseStream, CompressionLevel.Fastest, true);
            // 直接流式压缩瓦片，保持原有字节格式，不生成整屏原始包及其扩容副本。
            foreach (var (x, y, w, h) in tiles)
            {
                BinaryPrimitives.WriteInt32LittleEndian(_tileBuffer, x);
                BinaryPrimitives.WriteInt32LittleEndian(_tileBuffer.AsSpan(4), y);
                BinaryPrimitives.WriteInt32LittleEndian(_tileBuffer.AsSpan(8), w);
                BinaryPrimitives.WriteInt32LittleEndian(_tileBuffer.AsSpan(12), h);
                for (var row = 0; row < h; row++)
                    frame.Bgra.AsSpan(((y + row) * frame.Width + x) * 4, w * 4).CopyTo(_tileBuffer.AsSpan(16 + row * w * 4));
                compressed.Write(_tileBuffer, 0, 16 + w * h * 4);
            }
        });
        // 编码基线独占存储，捕获帧可以立即归还并被下一次采集改写。
        if (_previous is null || _previous.Length != frame.Bgra.Length) _previous = new byte[frame.Bgra.Length];
        frame.Bgra.CopyTo(_previous, 0); _width = frame.Width; _height = frame.Height;
        return packet;
    }
    public RemoteFrame Decode(byte[] data)
    {
        using var reader = TalosWire.Reader(data);
        var width = reader.ReadInt32(); var height = reader.ReadInt32();
        ValidateSize(width, height);
        var full = reader.ReadBoolean(); var count = reader.ReadInt32(); var rawLength = reader.ReadInt32();
        var maxTiles = ((width + Tile - 1) / Tile) * ((height + Tile - 1) / Tile);
        if (count < 1 || count > maxTiles || rawLength < 1 || rawLength > width * height * 4 + maxTiles * 16)
            throw new InvalidDataException("TalosLink 瓦片数据超出限制");
        var resized = _previous is null || _width != width || _height != height;
        if (resized && !full || full && count != maxTiles) throw new InvalidDataException("TalosLink 缺少完整首帧");
        if (_rawBuffer is null || _rawBuffer.Length < rawLength) _rawBuffer = new byte[rawLength];
        using (var compressed = new BrotliStream(reader.BaseStream, CompressionMode.Decompress, true))
        {
            compressed.ReadExactly(_rawBuffer.AsSpan(0, rawLength));
            if (compressed.ReadByte() != -1) throw new InvalidDataException("TalosLink 解压数据过长");
        }
        var pixels = resized ? new byte[width * height * 4] : _previous!;
        using var rawStream = new MemoryStream(_rawBuffer, 0, rawLength, false);
        using var tiles = new BinaryReader(rawStream);
        var visited = new HashSet<int>();
        var left = width; var top = height; var right = 0; var bottom = 0;
        for (var i = 0; i < count; i++)
        {
            var x = tiles.ReadInt32(); var y = tiles.ReadInt32(); var w = tiles.ReadInt32(); var h = tiles.ReadInt32();
            if (x < 0 || x >= width || y < 0 || y >= height || x % Tile != 0 || y % Tile != 0
                || w != Math.Min(Tile, width - x) || h != Math.Min(Tile, height - y) || !visited.Add(y * width + x))
                throw new InvalidDataException("TalosLink 瓦片坐标非法");
            left = Math.Min(left, x); top = Math.Min(top, y); right = Math.Max(right, x + w); bottom = Math.Max(bottom, y + h);
            for (var row = 0; row < h; row++) tiles.BaseStream.ReadExactly(pixels.AsSpan(((y + row) * width + x) * 4, w * 4));
        }
        TalosWire.End(tiles);
        _previous = pixels; _width = width; _height = height;
        return new RemoteFrame { X = left, Y = top, Width = right - left, Height = bottom - top, ScreenWidth = width, ScreenHeight = height,
            Source = pixels, SourceStride = width * 4, Resized = resized };
    }
}
