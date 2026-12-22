using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;

namespace TalosDesk.Tests;

/// <summary>
/// Avalonia 界面测试的基座:全程序集共用一个 headless UI 线程。
///
/// 【为什么需要】
/// Avalonia 控件只能在 UI 线程上创建和访问;xunit 测试跑在线程池上,
/// 所以凡是要 new 控件/窗口的测试,都得把动作派发到那条常驻的 headless UI 线程。
/// 会话按 <see cref="AvaloniaTestIsolationLevel.PerAssembly"/> 建一次 Application 和 Dispatcher,
/// 由 <c>HeadlessApp.axaml</c> 装载与主线壳同一套主题资源。
/// </summary>
internal static class AvaloniaUi
{
    private static readonly Lazy<HeadlessUnitTestSession> LazySession = new(() =>
        HeadlessUnitTestSession.StartNew(typeof(HeadlessEntry), AvaloniaTestIsolationLevel.PerAssembly));

    private static HeadlessUnitTestSession Session => LazySession.Value;

    /// <summary>在 headless UI 线程上执行 action 并等它结束,异常原样抛回。</summary>
    public static void Run(Action action) =>
        Session.Dispatch(action, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>在 headless UI 线程上执行 func 并取回结果。</summary>
    public static T Run<T>(Func<T> func) =>
        Session.Dispatch(func, CancellationToken.None).GetAwaiter().GetResult();

    /// <summary>把派发到 UI 线程的队列(Post/InvokeAsync)跑干净,用于等异步事件落定。</summary>
    public static void Flush() => Run(() => Dispatcher.UIThread.RunJobs(null));

    /// <summary>反复泵 UI 队列直到条件成立或超时,给依赖后台任务的测试用。</summary>
    public static void WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            Flush();
            if (condition())
                return;
            if (Environment.TickCount64 >= deadline)
                return;
            Thread.Sleep(10);
        }
    }
}
