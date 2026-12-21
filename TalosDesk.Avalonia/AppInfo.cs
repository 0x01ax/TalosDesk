using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;

namespace TalosDesk;

/// <summary>
/// 程序版本与运行环境。
/// 版本号优先取程序集的 informational version(打包脚本用 -p:Version 注入):
/// Linux 单文件发布的外壳是原生 ELF,FileVersionInfo 读不到 PE 版本资源,只能走程序集元数据。
/// </summary>
internal static class AppInfo
{
    /// <summary>版本号(不含 +commit 后缀)。</summary>
    public static string Version { get; } = ReadVersion();

    /// <summary>运行时描述,如 ".NET 10.0.0"。</summary>
    public static string Runtime { get; } = RuntimeInformation.FrameworkDescription;

    /// <summary>系统与架构,如 "Linux X64"。</summary>
    public static string Platform { get; } =
        (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) ? "Windows"
            : RuntimeInformation.IsOSPlatform(OSPlatform.Linux) ? "Linux"
            : RuntimeInformation.IsOSPlatform(OSPlatform.OSX) ? "macOS"
            : "Unknown")
        + " " + RuntimeInformation.OSArchitecture;

    private static string ReadVersion()
    {
        var asm = typeof(App).Assembly;

        try
        {
            var info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            var v = info?.Split('+')[0].Trim();
            if (!string.IsNullOrEmpty(v))
                return v;
        }
        catch
        {
            // 取不到版本不该影响开窗口。
        }

        try
        {
            var path = Environment.ProcessPath;
            if (path is not null)
            {
                var v = FileVersionInfo.GetVersionInfo(path).ProductVersion?.Split('+')[0].Trim();
                if (!string.IsNullOrEmpty(v))
                    return v;
            }
        }
        catch
        {
            // 同上:回退路径失败就继续往下兜。
        }

        try
        {
            var v = asm.GetName().Version;
            if (v is not null && v != new Version(0, 0, 0, 0))
                return v.ToString(3);
        }
        catch
        {
            // 同上。
        }

        return "dev";
    }
}
