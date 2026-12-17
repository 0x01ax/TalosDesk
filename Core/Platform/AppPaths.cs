using System.IO;

namespace TalosDesk.Platform;

/// <summary>
/// Core 侧访问应用数据目录的统一入口:壳工程注册了 <see cref="PlatformServices.Paths"/>
/// 就用它,否则退回 BCL 的跨平台应用数据目录(与 Windows 壳的 %APPDATA%\TalosDesk 一致)。
/// </summary>
public static class AppPaths
{
    public const string AppFolderName = "TalosDesk";

    public static string DataDirectory =>
        PlatformServices.Paths?.DataDirectory
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppFolderName);
}
