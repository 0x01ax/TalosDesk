namespace TalosDesk.Platform;

/// <summary>
/// H.264 解码后端。Windows 壳用 Media Foundation;macOS 换 VideoToolbox;Linux 换 FFmpeg/OpenH264。
/// 协议层只认「喂 Annex B 字节流,拿 NV12 / 持久会话」这一组契约。
/// </summary>
public interface IH264Decoder
{
    /// <summary>本机解码后端是否可用(组件缺席时协议层要降级关掉 AVC 能力)。</summary>
    bool IsAvailable { get; }

    /// <summary>解一段自包含的 Annex B 码流(AVC420),输出对齐尺寸的 NV12。</summary>
    bool TryDecodeAnnexB(
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note);

    /// <summary>开一个常驻解码会话(AVC444 连续码流),开不出来返回 null 并给出原因。</summary>
    IH264Session? TryOpenSession(out string note);
}

/// <summary>常驻 H.264 解码会话:连续喂码流、逐帧取 NV12。</summary>
public interface IH264Session : IDisposable
{
    /// <summary>记录画幅(按 16 对齐)。</summary>
    void SetSize(int width, int height);

    /// <summary>喂一段 Annex B 码流(内部按访问单元切分并流控,不要求调用方拷贝)。</summary>
    void Push(ReadOnlySpan<byte> annexB);

    /// <summary>取最近一帧解码结果;返回 false 表示还没解出来。</summary>
    bool TryTakeFrame(out byte[] nv12);

    /// <summary>最近一次请求的画幅宽(按 16 对齐)。</summary>
    int Width { get; }

    /// <summary>最近一次请求的画幅高(按 16 对齐)。</summary>
    int Height { get; }

    /// <summary>解码器实际输出的裁剪后画幅宽。</summary>
    int DecodedWidth { get; }

    /// <summary>解码器实际输出的裁剪后画幅高。</summary>
    int DecodedHeight { get; }
}
