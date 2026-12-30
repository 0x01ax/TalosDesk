using TalosDesk.Ssh;

namespace TalosDesk.Platform;

/// <summary>
/// 平台服务注册表:Core 只声明需要什么能力,壳工程在启动时填入具体实现。
/// 未注册的能力在调用点显式失败(或走调用方约定的安全默认值),不做隐式回退。
/// </summary>
public static class PlatformServices
{
    /// <summary>敏感字符串加解密(Windows = DPAPI)。</summary>
    public static ISecretProtector? Secrets { get; set; }

    /// <summary>H.264 解码后端(Windows = Media Foundation)。</summary>
    public static IH264Decoder? H264 { get; set; }

    /// <summary>TalosLink 专用持久编解码会话；缺失时保持无损链路。</summary>
    public static ITalosVideoBackend? TalosVideo { get; set; }

    /// <summary>JPEG 解码器(VNC Tight JPEG;Windows = WPF BitmapDecoder)。</summary>
    public static IJpegDecoder? Jpeg { get; set; }

    /// <summary>应用数据目录。</summary>
    public static IAppPaths? Paths { get; set; }

    /// <summary>严格模式下向用户确认 SSH 主机密钥;无界面路径可为 null。</summary>
    public static Func<HostKeyVerification, bool>? HostKeyAcceptor { get; set; }

    /// <summary>拉订阅是否借道系统代理;未注册时按默认开启处理。</summary>
    public static Func<bool>? UseSystemProxy { get; set; }

    /// <summary>本机声音输出(RDP rdpsnd 声音重定向;Windows = winmm waveOut,Linux = paplay/aplay)。</summary>
    public static IAudioBackend? Audio { get; set; }

    /// <summary>显式开启局域网共享时创建受控桌面；未注册的宿主不能共享。</summary>
    public static Func<TalosLink.ITalosDesktop>? TalosDesktop { get; set; }

    /// <summary>桌面工作进程内的宿主剪贴板（同一交互会话直接读写系统剪贴板）；未注册时剪贴板同步不可用。</summary>
    public static TalosLink.ITalosHostClipboard? TalosClipboard { get; set; }
}
