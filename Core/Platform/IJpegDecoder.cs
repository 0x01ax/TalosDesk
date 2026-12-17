namespace TalosDesk.Platform;

/// <summary>
/// JPEG → BGRA 解码(VNC Tight JPEG 矩形用)。
/// Windows 壳用 WPF 内置解码器;跨平台壳后续换平台解码器或纯托管实现。
/// </summary>
public interface IJpegDecoder
{
    /// <summary>把 JPEG 解成 w×h 的 BGRA(不透明),尺寸不符或数据损坏时抛 VncException。</summary>
    byte[] DecodeToBgra(byte[] jpeg, int width, int height);
}
