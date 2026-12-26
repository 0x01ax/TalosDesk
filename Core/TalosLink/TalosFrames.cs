using System.IO.Compression;
using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

/// <summary>有界 BGRA 瓦片增量，Brotli 标准压缩；低速链路降低色阶及节拍，没有排队的旧画面。</summary>
internal sealed class TalosFrames
{
    private const int Tile = 64;
    private byte[]? _previous;
    private int _width, _height;
    public static void ValidateSize(int width, int height)
    {
        if (width is < 1 or > 1920 || height is < 1 or > 1080)
            throw new InvalidDataException("TalosLink 画幅超出限制");
    }
    public static TalosCapture Scale(TalosCapture capture, bool reduced)
    {
        if (capture.Width < 1 || capture.Height < 1 || (long)capture.Width * capture.Height > 16777216
            || capture.Bgra.Length != (long)capture.Width * capture.Height * 4)
            throw new InvalidDataException("桌面捕获尺寸非法");
        var ratio = Math.Min(1, Math.Min(1920d / capture.Width, 1080d / capture.Height));
        var width = Math.Max(1, (int)(capture.Width * ratio));
        var height = Math.Max(1, (int)(capture.Height * ratio));
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var from = ((int)((long)y * capture.Height / height) * capture.Width + (int)((long)x * capture.Width / width)) * 4;
                var to = (y * width + x) * 4;
                for (var c = 0; c < 3; c++) pixels[to + c] = reduced ? (byte)(capture.Bgra[from + c] & 0xfc) : capture.Bgra[from + c];
                pixels[to + 3] = 255;
            }
        return new(pixels, width, height);
    }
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
        if (tiles.Count == 0) return null;
        var raw = TalosWire.Pack(writer =>
        {
            foreach (var (x, y, w, h) in tiles)
            {
                writer.Write(x); writer.Write(y); writer.Write(w); writer.Write(h);
                for (var row = 0; row < h; row++) writer.Write(frame.Bgra, ((y + row) * frame.Width + x) * 4, w * 4);
            }
        });
        var packet = TalosWire.Pack(writer =>
        {
            writer.Write(frame.Width); writer.Write(frame.Height); writer.Write(force); writer.Write(tiles.Count); writer.Write(raw.Length);
            using var compressed = new BrotliStream(writer.BaseStream, CompressionLevel.Fastest, true);
            compressed.Write(raw);
        });
        _previous = frame.Bgra; _width = frame.Width; _height = frame.Height;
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
        var raw = new byte[rawLength];
        using (var compressed = new BrotliStream(reader.BaseStream, CompressionMode.Decompress, true))
        {
            compressed.ReadExactly(raw);
            if (compressed.ReadByte() != -1) throw new InvalidDataException("TalosLink 解压数据过长");
        }
        var pixels = resized ? new byte[width * height * 4] : _previous!;
        using var tiles = TalosWire.Reader(raw);
        var visited = new HashSet<int>();
        for (var i = 0; i < count; i++)
        {
            var x = tiles.ReadInt32(); var y = tiles.ReadInt32(); var w = tiles.ReadInt32(); var h = tiles.ReadInt32();
            if (x < 0 || x >= width || y < 0 || y >= height || x % Tile != 0 || y % Tile != 0
                || w != Math.Min(Tile, width - x) || h != Math.Min(Tile, height - y) || !visited.Add(y * width + x))
                throw new InvalidDataException("TalosLink 瓦片坐标非法");
            for (var row = 0; row < h; row++) tiles.BaseStream.ReadExactly(pixels.AsSpan(((y + row) * width + x) * 4, w * 4));
        }
        TalosWire.End(tiles);
        _previous = pixels; _width = width; _height = height;
        return new RemoteFrame { Width = width, Height = height, ScreenWidth = width, ScreenHeight = height,
            Source = pixels, SourceStride = width * 4, Resized = resized };
    }
}
