using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using TalosDesk.PlatformSupport;
using TalosDesk.Theming;

namespace TalosDesk;

public partial class App : Application
{
    /// <summary>
    /// 验收用的命令行开关:<c>--settings</c> 启动就直接打开设置窗口。
    /// 只在开发期手工敲,正常启动不带这个参数,窗口行为一点不受影响。
    /// </summary>
    public static bool OpenSettings { get; private set; }

    public override void Initialize()
    {
        OpenSettings = Environment.GetCommandLineArgs()
            .Contains("--settings", StringComparer.OrdinalIgnoreCase);

        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // 把平台实现(DPAPI / Media Foundation / JPEG)注册进 Core;
        // 模块初始化器通常已经先跑过一次,这里显式再调一次保证顺序确定。
        PlatformBootstrap.Register();

        AppPreferences.Load();
        Loc.SetLanguage(AppPreferences.Instance.Language);
        // 语言切换:把已经建好的窗口原地翻一遍(对话框/设置页随后自行重建动态列表)。
        Loc.Changed += () => Localization.LocWalker.TranslateAll(Loc.IsEnglish);
        UiFontScale.Install();
        UiFontScale.Apply(AppPreferences.Instance.UiFontSize);

        // 日志是队列 + 后台批量写的(见 AppLog)。进程真要倒下时得把队列里剩下的行抢出来,
        // 否则崩溃现场恰好是“最后 250 毫秒”——也就是最想看的那段。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var error = args.ExceptionObject as Exception;
            Agent.AgentHealthMonitor.Shared.RecordException("unhandled", error);
            AppLog.Write($"未处理异常: {error}");
            AppLog.Flush();
        };

        // UI 线程上的异常默认是致命的:界面里那些 async void 事件处理器只要有一个抛了,
        // 进程就没了。记下来并让窗口活下去,单个面板的失误不该把整个会话一起带走。
        Dispatcher.UIThread.UnhandledException += (_, args) =>
        {
            Agent.AgentHealthMonitor.Shared.RecordException("ui", args.Exception);
            AppLog.Write($"UI 线程未处理异常: {args.Exception}");
            AppLog.Flush();
            args.Handled = true;
        };

        // 启动就把版本、进程号与日志位置记下来,免得事后去猜它写到哪个文件里。
        AppLog.Write($"启动 版本={typeof(App).Assembly.GetName().Version} 进程={Environment.ProcessId} "
            + $"日志={AppLog.FilePath}");

        // UI 线程卡死时进程没有异常也没有退出,只有 Windows 弹「未响应」;
        // 看门狗在后台记录卡顿时长与当时的活动,下次能直接知道卡在哪。
        UiWatchdog.Start();

        ThemeController.Apply(ThemePalette.ById(AppPreferences.Instance.Theme));

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new MainWindow();
            desktop.Exit += (_, _) => AppLog.Shutdown();
        }

        // 后台预热本机身份:进协助页时协助码立即可显,不用等身份读取完成。
        Task.Run(TalosLink.TalosIdentity.WarmUp);

        base.OnFrameworkInitializationCompleted();
    }
}
