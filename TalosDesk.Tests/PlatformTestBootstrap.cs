using System.Runtime.CompilerServices;
using TalosDesk.PlatformSupport;

namespace TalosDesk.Tests;

/// <summary>
/// 测试程序集加载时显式注册 Windows 平台实现(DPAPI / Media Foundation / WPF JPEG),
/// 保证测试直调 Core(SecretProtector、VncTightDecoder JPEG、RdpAvc*)时不依赖主工程
/// 模块初始化器的加载顺序。
/// </summary>
internal static class PlatformTestBootstrap
{
    [ModuleInitializer]
    internal static void Register() => PlatformBootstrap.Register();
}
