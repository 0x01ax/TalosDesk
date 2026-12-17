using System.IO;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>Windows 平台的数据目录:%APPDATA%\TalosDesk。</summary>
internal sealed class WindowsAppPaths : IAppPaths
{
    public string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppPaths.AppFolderName);
}
