using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>系统服务的数据目录:%ProgramData%\TalosDesk，与当前用户界面的应用数据隔离。</summary>
internal sealed class TalosServicePaths : IAppPaths
{
    public string DataDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), AppPaths.AppFolderName);
}
