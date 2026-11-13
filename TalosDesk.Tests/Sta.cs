using System.Threading;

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
