using System.Buffers.Binary;

namespace TalosDesk.TalosLink;

public enum TalosCodec : byte { Bgra = 1, H264 = 2 }
[Flags]
internal enum TalosFeatures : uint { None = 0, SeparateCursor = 1 }
internal sealed record TalosCapabilities(byte EncodeCodecs, byte DecodeCodecs, int Width = 1920, int Height = 1080,
    int FramesPerSecond = 120, TalosFeatures Features = TalosFeatures.SeparateCursor)
{
    public bool CanEncode(TalosCodec codec) => (EncodeCodecs & (byte)codec) != 0;
    public bool CanDecode(TalosCodec codec) => (DecodeCodecs & (byte)codec) != 0;
    public byte[] Pack(int version = 5) => TalosWire.Pack(w =>
    {
        w.Write(EncodeCodecs); w.Write(DecodeCodecs); w.Write(Width); w.Write(Height); w.Write(FramesPerSecond);
        if (!TalosWire.IsSupportedVersion(version)) throw new InvalidDataException("TalosLink 需要 v5/v6 能力消息");
        w.Write((uint)Features);
    });
    public static TalosCapabilities Parse(byte[] data, int version = 5)
    {
        using var r = TalosWire.Reader(data);
        var encode = r.ReadByte(); var decode = r.ReadByte(); var width = r.ReadInt32(); var height = r.ReadInt32(); var fps = r.ReadInt32();
        if (!TalosWire.IsSupportedVersion(version)) throw new InvalidDataException("TalosLink 需要 v5/v6 能力消息");
        var features = (TalosFeatures)r.ReadUInt32();
        TalosWire.End(r); TalosFrames.ValidateSize(width, height);
        if ((encode & 1) == 0 || (decode & 1) == 0 || (encode | decode) > 3 || fps is < 1 or > 240)
            throw new InvalidDataException("TalosLink 能力消息非法");
        if (features != TalosFeatures.SeparateCursor) throw new InvalidDataException("TalosLink v5 要求独立光标");
        return new(encode, decode, width, height, fps, features);
    }
}

/// <summary>TLK2 固定帧头；先校验字段、画幅与长度，再把负载交给解码器。</summary>
internal sealed record TalosVideoFrame(TalosCodec Codec, int Generation, long Sequence, long CapturedMicroseconds,
    int Width, int Height, bool KeyFrame, byte[] Payload)
{
    internal const int HeaderLength = 36;
    public byte[] Pack()
    {
        Validate();
        return TalosWire.Pack(w =>
        {
            w.Write((byte)Codec); w.Write(Generation); w.Write(Sequence); w.Write(CapturedMicroseconds);
            w.Write(Width); w.Write(Height); w.Write((byte)(KeyFrame ? 1 : 0));
            w.Write((byte)1); w.Write((byte)1); // BT.709，limited；无损 BGRA 不做色彩变换。
            w.Write(Payload.Length); w.Write(Payload);
        });
    }
    private void Validate()
    {
        TalosFrames.ValidateSize(Width, Height);
        if (Codec is not (TalosCodec.Bgra or TalosCodec.H264) || Generation < 1 || Sequence < 1
            || CapturedMicroseconds < 0 || Payload.Length < 1 || Payload.Length > TalosWire.MaxPayload - HeaderLength
            || Codec == TalosCodec.H264 && ((Width | Height) & 1) != 0)
            throw new InvalidDataException("TalosLink 视频帧字段非法");
    }
    public static TalosVideoFrame Parse(byte[] data)
    {
        if (data.Length < HeaderLength) throw new InvalidDataException("TalosLink 视频帧头不完整");
        using var r = TalosWire.Reader(data);
        var codec = (TalosCodec)r.ReadByte(); var generation = r.ReadInt32(); var sequence = r.ReadInt64(); var captured = r.ReadInt64();
        var width = r.ReadInt32(); var height = r.ReadInt32(); var key = r.ReadByte(); var matrix = r.ReadByte(); var range = r.ReadByte();
        var length = r.ReadInt32();
        TalosFrames.ValidateSize(width, height);
        if (key > 1 || matrix != 1 || range != 1 || length < 1 || length > TalosWire.MaxPayload - HeaderLength
            || length != data.Length - HeaderLength || codec is not (TalosCodec.Bgra or TalosCodec.H264)
            || generation < 1 || sequence < 1 || captured < 0 || codec == TalosCodec.H264 && ((width | height) & 1) != 0)
            throw new InvalidDataException("TalosLink 视频帧字段非法");
        return new(codec, generation, sequence, captured, width, height, key == 1, r.ReadBytes(length));
    }
    internal static bool HasIdrAndParameters(ReadOnlySpan<byte> annexB)
    {
        var sps = false; var pps = false; var idr = false;
        for (var i = 0; i + 3 < annexB.Length; i++)
        {
            if (annexB[i] != 0 || annexB[i + 1] != 0) continue;
            var offset = annexB[i + 2] == 1 ? i + 3 : annexB[i + 2] == 0 && i + 4 < annexB.Length && annexB[i + 3] == 1 ? i + 4 : -1;
            if (offset < 0) continue;
            switch (annexB[offset] & 31) { case 7: sps = true; break; case 8: pps = true; break; case 5: idr = true; break; }
            i = offset;
        }
        return sps && pps && idr;
    }
}

internal sealed record TalosAck(int Generation, long Sequence, byte Stage)
{
    public byte[] Pack() => TalosWire.Pack(w => { w.Write(Generation); w.Write(Sequence); w.Write(Stage); });
    public static TalosAck Parse(byte[] data)
    {
        if (data.Length != 13) throw new InvalidDataException("TalosLink ACK 长度非法");
        var gen = BinaryPrimitives.ReadInt32LittleEndian(data);
        var seq = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4)); var stage = data[12];
        if (gen < 1 || seq < 1 || stage is not (1 or 2 or 4 or 5)) throw new InvalidDataException("TalosLink ACK 非法");
        return new(gen, seq, stage); // 1 解码完成、2 bitmap 提交、4 解码失败（重建流）、5 跳过单帧（只释放信用不回退）。
    }
}

internal sealed class TalosReceiveSequence
{
    public int Generation { get; private set; }
    public long Sequence { get; private set; }
    private TalosCodec _codec;
    private int _width, _height;
    public bool Accept(TalosVideoFrame frame)
    {
        if (frame.Generation < Generation) return false;
        var fresh = frame.Generation != Generation;
        if (fresh && (frame.Generation != Generation + 1 || !frame.KeyFrame)
            || !fresh && (frame.Sequence != Sequence + 1 || frame.Codec != _codec || frame.Width != _width || frame.Height != _height)
            || frame.Sequence <= Sequence)
            throw new InvalidDataException("TalosLink 流世代或帧序号非法");
        if (fresh && frame.Codec == TalosCodec.H264 && !TalosVideoFrame.HasIdrAndParameters(frame.Payload))
            throw new InvalidDataException("TalosLink H.264 首帧缺少 IDR/SPS/PPS");
        Generation = frame.Generation; Sequence = frame.Sequence; _codec = frame.Codec; _width = frame.Width; _height = frame.Height;
        return true;
    }
}
