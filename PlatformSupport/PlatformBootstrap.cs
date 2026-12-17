using System.Runtime.CompilerServices;
using TalosDesk.Hosts;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Windows 壳的平台服务注册点:把 DPAPI / Media Foundation / WPF JPEG 等实现填入
/// <see cref="PlatformServices"/>,Core 协议层不直接引用 Windows API。
///
/// 模块初始化器保证主工程程序集被加载时自动注册;
/// 测试与独立探针在模块初始化器里显式再调一次(Register 幂等),不依赖加载顺序。
/// </summary>
internal static class PlatformBootstrap
{
    private static int _registered;

    [ModuleInitializer]
    internal static void AutoRegister() => Register();

    public static void Register()
    {
        if (Interlocked.Exchange(ref _registered, 1) == 1)
            return;

        WindowsPlatform.RegisterCoreServices();
        PlatformServices.Jpeg = new WpfJpegDecoder();
        PlatformServices.HostKeyAcceptor = HostKeyPrompt.Confirm;
        PlatformServices.UseSystemProxy = () => AppPreferences.Instance.UseSystemProxy;
    }
}
