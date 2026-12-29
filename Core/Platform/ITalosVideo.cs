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
    /// <summary>一个输入对应一个输出，无 B 帧和重排。null 表示本帧暂未输出（瞬态反压/超时），调用方可跳过后续帧用关键帧恢复。</summary>
    TalosVideoPacket? Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame);
}
public interface ITalosVideoDecoder : IDisposable
{
    /// <summary>返回像素只在下一次 Decode 或 Dispose 前有效，调用方必须同步拷走。null 表示输入已接收但本帧暂未输出，不代表解码器损坏。</summary>
    byte[]? Decode(ReadOnlySpan<byte> annexB, long timestampMicroseconds);
}

public enum TalosBitrateAdjustmentStatus
{
    /// <summary>当前编码器实例尚未发起动态调参（建流初始值已随媒体类型/选项配置）。</summary>
    NotRequested,
    Accepted,
    /// <summary>SetValue 未抛错，但后端无法回读确认设置值。</summary>
    Unconfirmed,
    Rejected,
    Unsupported
}

/// <summary>一次动态调参的结果；Detail 只记录诊断原因，不表示实测输出码率。</summary>
public readonly record struct TalosBitrateAdjustmentResult(TalosBitrateAdjustmentStatus Status, string? Detail = null);

/// <summary>可选实现：在不销毁重建编码器的前提下原地更新目标码率（bps）。</summary>
public interface ITalosDynamicBitrate
{
    TalosBitrateAdjustmentResult SetTargetBitrate(int bitrate);
}
