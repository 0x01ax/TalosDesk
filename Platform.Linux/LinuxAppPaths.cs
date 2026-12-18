using System.IO;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>Linux 平台的数据目录:$XDG_DATA_HOME/TalosDesk,未设则 ~/.local/share/TalosDesk。</summary>
internal sealed class LinuxAppPaths : IAppPaths
{
    public string DataDirectory
    {
        get
        {
            var xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            var root = string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share")
                : xdg;
            return Path.Combine(root, AppPaths.AppFolderName);
        }
    }
}
