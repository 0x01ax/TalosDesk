using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Windows 平台的基础服务注册:凭据保护(DPAPI)、H.264 解码(Media Foundation)、
/// 应用数据目录、声音输出(waveOut)。WPF 壳与 Avalonia 壳共用这一份实现。
/// </summary>
internal static class WindowsPlatform
{
    public static void RegisterCoreServices()
    {
        PlatformServices.Secrets = new DpapiSecretProtector();
        PlatformServices.H264 = new MediaFoundationH264Backend();
        PlatformServices.Paths = new WindowsAppPaths();
        PlatformServices.Audio = new WindowsAudioBackend();
        PlatformServices.TalosDesktop = () => new WindowsTalosDesktop();
        PlatformServices.TalosVideo = new WindowsTalosVideo();
        PlatformServices.TalosClipboard = new WindowsClipboard();
    }
}
