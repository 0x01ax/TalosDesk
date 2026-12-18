using Avalonia;
#if TALOS_WINDOWS || TALOS_LINUX
using TalosDesk.Sys;
#endif

namespace TalosDesk;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
#if TALOS_WINDOWS
        // 管理员助手分支:应答已经落盘,不需要起窗口(提权助手仅 Windows 有)。
        if (ElevatedNet.TryRunFromArgs(args))
            Environment.Exit(0);
#endif
#if TALOS_LINUX
        // root 提权助手分支(pkexec 拉起):先处理请求并退出,不初始化图形界面。
        if (LinuxElevatedNet.TryRunFromArgs(args))
            Environment.Exit(0);
#endif

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
