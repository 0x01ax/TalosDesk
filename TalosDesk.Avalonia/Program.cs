using Avalonia;
using TalosDesk.Sys;

namespace TalosDesk;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        // 管理员助手分支:应答已经落盘,不需要起窗口。
        if (ElevatedNet.TryRunFromArgs(args))
            Environment.Exit(0);

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .LogToTrace();
}
