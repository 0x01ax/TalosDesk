using TalosDesk.Platform;
using TalosDesk.Rdp;

namespace TalosDesk.PlatformSupport;

/// <summary>Windows 壳的 H.264 解码后端:转发到 Media Foundation 实现。</summary>
internal sealed class MediaFoundationH264Backend : IH264Decoder
{
    public bool IsAvailable => MediaFoundationH264.IsAvailable;

    public bool TryDecodeAnnexB(
        byte[] annexB, int alignedWidth, int alignedHeight,
        out byte[] nv12, out string note) =>
        MediaFoundationH264.TryDecodeAnnexB(annexB, alignedWidth, alignedHeight, out nv12, out note);

    public IH264Session? TryOpenSession(out string note) => MediaFoundationH264Session.TryOpen(out note);
}
