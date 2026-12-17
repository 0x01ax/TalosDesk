using System;
using System.Windows;
using TalosDesk.PlatformSupport;
using TalosDesk.Sys;
using TalosDesk.Terminal;

namespace TalosDesk;

public partial class App : Application
{
    /// <summary>
    /// 验收用的命令行开关:<c>--rdp-verify 主机 端口 账号 密码</c> 启动就直接拉一块 RDP 画面。
    /// 只在开发期手工敲,正常启动不带这个参数,窗口行为一点不受影响。
    /// </summary>
    public static (string Host, int Port, string User, string Password)? RdpVerify { get; private set; }

    /// <summary>
    /// 验收用的命令行开关:<c>--settings</c> 启动就直接打开设置窗口。
    /// 只在开发期手工敲,正常启动不带这个参数,窗口行为一点不受影响。
    /// </summary>
    public static bool OpenSettings { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // 把 Windows 壳的平台实现(DPAPI / Media Foundation / WPF JPEG)注册进 Core;
        // 模块初始化器通常已经先跑过一次,这里显式再调一次保证顺序确定。
        PlatformBootstrap.Register();

        // 管理员助手分支:应答已经落盘,不需要 WPF 的任何收尾。
        // 用 Environment.Exit 直接走人 —— 这里调 Shutdown 的话,基类还会继续处理 StartupUri。
        if (ElevatedNet.TryRunFromArgs(e.Args))
            Environment.Exit(0);

        // 日志是队列 + 后台批量写的(见 AppLog)。进程真要倒下时得把队列里剩下的行抢出来,
        // 否则崩溃现场恰好是“最后 250 毫秒”——也就是最想看的那段。
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            var e0 = args.ExceptionObject as Exception;
            AppLog.Write($"未处理异常: {e0}");
            AppLog.Flush();
        };

        // UI 线程上的异常默认是致命的:界面里那些 async void 事件处理器只要有一个抛了,
        // 进程就没了 —— 而此时可能正跑着隧道、终端和远程桌面。记下来并让窗口活下去,
        // 单个面板的失误不该把整个会话一起带走。
        DispatcherUnhandledException += (_, args) =>
        {
            AppLog.Write($"UI 线程未处理异常: {args.Exception}");
            AppLog.Flush();
            args.Handled = true;
        };

        RdpVerify = ParseRdpVerify(e.Args);
        OpenSettings = Array.IndexOf(e.Args, "--settings") >= 0;

        // 启动就把运行环境的判断依据记下来:本机终端点不开时,先看这一行是谁拉起的、权限到哪一级。
        // 日志位置也一并写,免得事后去猜它到底写到哪个文件里了。
        AppLog.Write($"启动 版本={typeof(App).Assembly.GetName().Version} 进程={Environment.ProcessId} "
            + $"{ConPtySession.DescribeEnvironment()} 日志={AppLog.FilePath}");
    }

    protected override void OnExit(ExitEventArgs e)
    {
        AppLog.Shutdown();
        base.OnExit(e);
    }

    private static (string Host, int Port, string User, string Password)? ParseRdpVerify(string[] args)
    {
        var at = Array.IndexOf(args, "--rdp-verify");
        if (at < 0 || args.Length < at + 5)
            return null;

        var port = int.TryParse(args[at + 2], out var parsed) ? parsed : 3389;
        return (args[at + 1], port, args[at + 3], args[at + 4]);
    }
}
