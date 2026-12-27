namespace TalosDesk.Platform;

/// <summary>TalosLink 专用低延迟视频会话，与 RDP 的 IH264Decoder 隔离。像素为 BGRA、BT.709 limited NV12。</summary>
public interface ITalosVideoBackend
{
    ITalosVideoEncoder? TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note);
    ITalosVideoDecoder? TryCreateDecoder(int width, int height, out string note);
}

public sealed record TalosVideoPacket(byte[] AnnexB, bool KeyFrame);
public interface ITalosVideoEncoder : IDisposable
{
    /// <summary>一个输入对应一个输出，无 B 帧和重排。null 表示暂未输出，调用者负责超时回退。</summary>
    TalosVideoPacket? Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame);
}
public interface ITalosVideoDecoder : IDisposable
{
    /// <summary>返回像素只在下一次 Decode 或 Dispose 前有效，调用方必须同步拷走。</summary>
    byte[]? Decode(ReadOnlySpan<byte> annexB, long timestampMicroseconds);
}
