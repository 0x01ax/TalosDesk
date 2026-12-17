using TalosDesk.Platform;

namespace TalosDesk.Hosts;

/// <summary>
/// 凭据保护的统一入口。实现由壳工程经 <see cref="PlatformServices.Secrets"/> 注册
/// (Windows 壳是 DPAPI),调用点仍留在原来的命名空间里。
/// </summary>
internal static class SecretProtector
{
    public static string Protect(string text) =>
        (PlatformServices.Secrets ?? throw new InvalidOperationException("未注册凭据保护实现")).Protect(text);

    public static string Unprotect(string cipher) =>
        (PlatformServices.Secrets ?? throw new InvalidOperationException("未注册凭据保护实现")).Unprotect(cipher);
}
