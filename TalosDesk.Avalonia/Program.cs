using Avalonia;
#if TALOS_WINDOWS
using TalosDesk.PlatformSupport;
#endif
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
        // 系统服务与桌面工作进程分支:常驻/后台运行,不初始化 Avalonia 界面。
        if (TalosServiceHost.HandleArgs(args) is { } serviceExit)
        {
            Environment.Exit(serviceExit);
            return;
        }
        if (TalosWorkerHost.HandleArgs(args) is { } workerExit)
        {
            Environment.Exit(workerExit);
            return;
        }
        // 预授权会话切回任务分支:计划任务以管理员身份拉起自身执行 tscon，不建窗口。
        if (TalosSessionReattach.HandleArgs(args) is { } reattachExit)
        {
            Environment.Exit(reattachExit);
            return;
        }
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
