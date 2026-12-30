using TalosDesk.Remote;

namespace TalosDesk.TalosLink;

/// <summary>v5 光标逻辑流，独立于视频解码、帧序号和图像提交。</summary>
internal sealed record TalosCursorPacket(long Sequence, TalosCursorSnapshot Cursor, bool ShapeChanged, long ShapeId = 1)
{
    internal const int MaxDimension = 256;
    internal const int MaxPayload = 41 + MaxDimension * MaxDimension * 4;

    internal byte[] Pack()
    {
        Validate();
        return TalosWire.Pack(w =>
        {
            w.Write(Sequence); w.Write(ShapeId); w.Write(Cursor.DesktopWidth); w.Write(Cursor.DesktopHeight);
            w.Write(Cursor.X); w.Write(Cursor.Y);
            w.Write((byte)((Cursor.Visible ? 1 : 0) | (ShapeChanged ? 2 : 0) | (Cursor.OutsideSharedDesktop ? 4 : 0) | (!Cursor.Available ? 8 : 0)));
            if (!ShapeChanged) return;
            var shape = Cursor.Shape;
            w.Write((ushort)(shape?.Width ?? 0)); w.Write((ushort)(shape?.Height ?? 0));
            w.Write((ushort)(shape?.HotspotX ?? 0)); w.Write((ushort)(shape?.HotspotY ?? 0));
            if (shape is not null) w.Write(shape.Bgra);
        });
    }

    internal static TalosCursorPacket Parse(byte[] data)
    {
        if (data.Length < 33 || data.Length > MaxPayload) throw new InvalidDataException("光标消息长度非法");
        using var r = TalosWire.Reader(data);
        var sequence = r.ReadInt64(); var shapeId = r.ReadInt64(); var dw = r.ReadInt32(); var dh = r.ReadInt32();
        var x = r.ReadInt32(); var y = r.ReadInt32(); var flags = r.ReadByte();
        if ((flags & ~15) != 0) throw new InvalidDataException("光标标志非法");
        RemotePointerShape? shape = null;
        if ((flags & 2) != 0)
        {
            if (data.Length < 41) throw new InvalidDataException("光标形状头被截断");
            var width = r.ReadUInt16(); var height = r.ReadUInt16();
            var hx = r.ReadUInt16(); var hy = r.ReadUInt16();
            if (width == 0 && height == 0 && hx == 0 && hy == 0) { }
            else
            {
                if (width is < 1 or > MaxDimension || height is < 1 or > MaxDimension || hx >= width || hy >= height)
                    throw new InvalidDataException("光标尺寸或热点非法");
                var length = width * height * 4;
                if (length != r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("光标像素被截断");
                shape = new(r.ReadBytes(length), width, height, hx, hy);
            }
        }
        TalosWire.End(r);
        var packet = new TalosCursorPacket(sequence, new(x, y, dw, dh, (flags & 1) != 0, shape, (flags & 4) != 0, (flags & 8) == 0), (flags & 2) != 0, shapeId);
        packet.Validate();
        return packet;
    }

    private void Validate()
    {
        TalosFrames.ValidateSize(Cursor.DesktopWidth, Cursor.DesktopHeight);
        if (Sequence < 1 || ShapeId < 1 || Cursor.X < 0 || Cursor.Y < 0 || Cursor.X >= Cursor.DesktopWidth || Cursor.Y >= Cursor.DesktopHeight)
            throw new InvalidDataException("光标序号或位置非法");
        if (Cursor.Shape is { } shape && (shape.Width is < 1 or > MaxDimension || shape.Height is < 1 or > MaxDimension ||
            shape.HotspotX < 0 || shape.HotspotY < 0 || shape.HotspotX >= shape.Width || shape.HotspotY >= shape.Height ||
            shape.Bgra.Length != shape.Width * shape.Height * 4)) throw new InvalidDataException("光标形状非法");
    }

    // 无法取得系统形状时仍提供清晰的远端位置，不把透明像素当成整个桌面。
    internal static readonly RemotePointerShape DefaultArrow = CreateDefaultArrow();
    private static RemotePointerShape CreateDefaultArrow()
    {
        const int w = 16, h = 24;
        var pixels = new byte[w * h * 4];
        for (var y = 0; y < 20; y++)
            for (var x = 0; x <= Math.Min(12, y / 2); x++)
            {
                var at = (y * w + x) * 4;
                var edge = x == 0 || x == Math.Min(12, y / 2) || y == 19;
                pixels[at] = pixels[at + 1] = pixels[at + 2] = edge ? (byte)255 : (byte)0;
                pixels[at + 3] = 255;
            }
        return new(pixels, w, h, 0, 0);
    }
}

/// <summary>每个 TLS 图像分成 16KiB 消息，消息间释放发送锁供光标/控制流使用。</summary>
internal static class TalosFrameChunks
{
    internal const int ChunkSize = 16384;
    internal static Task Send(TalosWire wire, byte[] frame, CancellationToken token) => Send(wire, frame, 0, frame.Length, token);
    /// <summary>从缓冲指定偏移发送一段完整视频帧；服务进程转发工作进程编码帧时跳过前置的尺寸前缀，避免整帧复制。</summary>
    internal static async Task Send(TalosWire wire, byte[] frame, int offset, int length, CancellationToken token)
    {
        if (offset < 0 || length < 0 || offset > frame.Length - length) throw new ArgumentOutOfRangeException(nameof(length));
        for (var at = 0; at < length; at += ChunkSize)
        {
            var start = at;
            var count = Math.Min(ChunkSize, length - at);
            var part = TalosWire.Pack(w => { w.Write(length); w.Write(start); w.Write(frame, offset + start, count); });
            await wire.Send(TalosPacket.FrameChunk, part, token).ConfigureAwait(false);
        }
    }
}

/// <summary>可靠 TLS 按序重组，至多保存一幅图像；光标消息可穿插，不触碰此状态。</summary>
internal sealed class TalosFrameChunkReader
{
    private byte[]? _frame;
    private int _written;
    internal byte[]? Push(byte[] part)
    {
        if (part.Length is < 9 or > TalosFrameChunks.ChunkSize + 8) throw new InvalidDataException("视频分片长度非法");
        using var r = TalosWire.Reader(part);
        var total = r.ReadInt32(); var offset = r.ReadInt32();
        var count = part.Length - 8;
        if (total < TalosVideoFrame.HeaderLength || total > TalosWire.MaxPayload || offset < 0 || offset > total - count)
            throw new InvalidDataException("视频分片边界非法");
        if (_frame is null)
        {
            if (offset != 0) throw new InvalidDataException("缺少视频首片");
            _frame = new byte[total]; _written = 0;
        }
        if (_frame.Length != total || offset != _written) throw new InvalidDataException("视频分片顺序非法");
        part.AsSpan(8).CopyTo(_frame.AsSpan(offset)); _written += count;
        if (_written != total) return null;
        var complete = _frame; _frame = null; _written = 0;
        return complete;
    }
}
