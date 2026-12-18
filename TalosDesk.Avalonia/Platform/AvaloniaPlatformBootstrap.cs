using TalosDesk.Hosts;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Avalonia 壳的平台服务注册点:把 JPEG 解码、系统代理开关填进
/// <see cref="PlatformServices"/>;Windows 上再接入 DPAPI / Media Foundation 的共用实现。
///
/// 【不挂 ModuleInitializer】单元测试进程没有初始化 Avalonia 渲染平台,测试自己显式注册
/// JPEG 实现(WPF BitmapDecoder);这里若在程序集加载时自动注册会把它覆盖成 Avalonia 实现,
/// JPEG 解码就失败。Avalonia 应用启动在 App.OnFrameworkInitializationCompleted 里
/// 显式调用 Register(幂等)。
/// </summary>
internal static class PlatformBootstrap
{
    private static int _registered;

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1)
            return;

#if TALOS_WINDOWS
        WindowsPlatform.RegisterCoreServices();
#endif
#if TALOS_LINUX
        LinuxPlatform.RegisterCoreServices();
#endif
        PlatformServices.Jpeg = new AvaloniaJpegDecoder();
        PlatformServices.HostKeyAcceptor = HostKeyPrompt.Confirm;
        PlatformServices.UseSystemProxy = () => AppPreferences.Instance.UseSystemProxy;
    }
}
