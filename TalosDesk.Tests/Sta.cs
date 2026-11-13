using System.Threading;
using System.Windows;
using System.Windows.Threading;

namespace TalosDesk.Tests;

/// <summary>
/// 在 STA 线程上跑一段代码。
///
/// 【为什么需要】
/// WPF 的 UI 元素必须在 STA 线程上创建 —— 哪怕只是 new 一个 Grid,
/// 底下的 KeyboardNavigation 也要初始化输入管理器,MTA 线程上会直接抛
/// "The calling thread must be STA"。
///
/// xunit v2 默认每个测试跑在 MTA 的线程池线程上,所以凡是碰 WPF 元素的
/// 测试都得自己换一条 STA 线程来跑。
///
/// 【为什么不用 WpfFact】
/// 引入 xunit 的 STA 扩展要多一个包,而且它把整个测试类都搬到 STA 上 ——
/// 那会让不碰界面的测试也慢一圈。这里只给需要的测试用。
/// </summary>
internal static class Sta
{
    /// <summary>在一条新的 STA 线程上执行 action,等它跑完,把异常原样抛回来。</summary>
    public static void Run(Action action)
    {
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        });

        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw failure;
    }
}

/// <summary>
/// 一个进程里只能有一个 <see cref="System.Windows.Application"/>。
///
/// 【为什么需要它】
/// <c>TransferJournal</c> 是靠 <c>Application.Current.Dispatcher</c> 找 UI 线程的,
/// 没有 Application 就找不到调度器 —— 生产环境里主窗口跑在应用的主线程上,一定找得到。
///
/// 而一个 AppDomain 里只允许有一个 Application 实例,
/// 所以整个测试程序集共用这一个。
/// </summary>
internal static class TestApp
{
    private static Application? _app;
    private static readonly object Gate = new();

    /// <summary>拿到(必要时创建)那个共用的 Application。</summary>
    public static Application Ensure()
    {
        // 【为什么要加锁】
        // xunit 默认并行跑不同的测试类,两个类可能同时进来。
        // 没有锁的话两边都会看到 _app == null,各建一个 Application,
        // 第二个就撞上「一个 AppDomain 只能有一个 Application」。
        lock (Gate)
        {
            if (_app is not null)
                return _app;

            // 【为什么要留一条常驻线程】
            // Application 绑定在创建它的那条线程的 Dispatcher 上,
            // 而 Dispatcher 必须有一条消息循环才能处理 TransferJournal 派发过来的
            // BeginInvoke。
            //
            // 如果在测试自己的 STA 线程上创建 Application,那个线程跑完就结束了,
            // Application 随之被关闭,下一次 Ensure() 再 new 就会撞上
            // 「一个 AppDomain 只能有一个 Application」。
            //
            // 所以这里起一条常驻 STA 线程,在线程里创建 Application 并跑 Dispatcher.Run,
            // 让它活到整个测试程序集结束。
            using var ready = new ManualResetEventSlim(false);
            Application? created = null;

            var thread = new Thread(() =>
            {
                created = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ready.Set();
                Dispatcher.Run();
            })
            {
                IsBackground = true,
                Name = "TalosDesk.TestApp",
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            ready.Wait(TimeSpan.FromSeconds(5));

            return _app = created!;
        }
    }
}
