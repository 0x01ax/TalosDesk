using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Linux 平台的基础服务注册:凭据保护(本机密钥 + AES-GCM)、应用数据目录、
/// H.264 解码后端(FFmpeg 动态加载;没装 FFmpeg 时 IsAvailable 为 false,
/// 协议层据此关闭 AVC 能力,RDP 走非 H264 渲染路径)、声音输出(paplay/aplay)。
/// </summary>
internal static class LinuxPlatform
{
    public static void RegisterCoreServices()
    {
        PlatformServices.Secrets = new LinuxSecretProtector();
        PlatformServices.Paths = new LinuxAppPaths();
        PlatformServices.H264 = new LinuxH264Backend();
        PlatformServices.Audio = new LinuxAudioBackend();
        PlatformServices.TalosDesktop = () => new LinuxTalosDesktop();
        PlatformServices.TalosVideo = new LinuxTalosVideo();
    }
}
