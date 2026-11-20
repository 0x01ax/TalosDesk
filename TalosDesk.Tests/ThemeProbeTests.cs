using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 钉死换主题的实现前提。
///
/// 【实测结论(这些是设计依据,不是猜测)】
///   ① BAML 里的画刷单独加载时**不冻结**(22 个全可改);
///      但挂到 <c>Application.Resources</c> 上会被冻结,之后改 .Color 抛「只读状态」。
///   ② 画刷一旦**被控件真正用上**(成为某个依赖属性的值)就会被封住,改不了。
///      → **「原地改画刷颜色」这条路是死的**,不管画刷放在哪儿。
///   ③ 换资源项(<c>dict["Key"] = 新画刷</c>)能生效的前提:
///      · 引用必须是 <c>DynamicResource</c>;StaticResource 在解析时就固化了,永不更新;
///      · 字典挂在**窗口级**时能生效。
///   ④ 变更通知是**异步**的:换完项立刻读属性读到的还是旧值,必须让调度器跑一轮。
///
/// 【这一轮要验的】② 的准确触发条件 —— 是「赋给控件属性」还是「进资源字典」。
/// 这决定了主题字典该放在哪、什么时候就不能再改色了。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与资源字典,并行会互相覆写主题状态。同集合串行。
[Collection("WPF 共享 Application")]
public class ThemeProbeTests
{
    [Fact]
    public void BrushBecomesImmutableOnceUsedByAControl()
    {
        RunSta(() =>
        {
            var app = TestApp.Ensure();

            // ---- 阶段 1:只进资源字典,不进任何控件 ----
            var window = new Window();
            var dict = new ResourceDictionary
            {
                Source = new Uri("pack://application:,,,/TalosDesk;component/Themes/Dark.xaml", UriKind.Absolute),
            };
            window.Resources.MergedDictionaries.Add(dict);

            var textBrush = (SolidColorBrush)dict["TextBrush"];
            AppLog.Write($"① 进字典后 IsFrozen={textBrush.IsFrozen}");

            // ---- 阶段 2:把它用到一个真实控件上 ----
            var style = (Style)dict["FlatButton"];
            var button = new Button { Style = style, Content = "测试" };
            window.Content = button;

            AppLog.Write($"② 被控件用上后 IsFrozen={textBrush.IsFrozen}");
            Assert.True(textBrush.IsFrozen, "画刷被控件用上之后应当被封住 —— 「原地改色」路线因此失败");

            // 实证:改它会抛。
            var threw = false;
            try
            {
                textBrush.Color = Colors.Yellow;
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert.True(threw, "被封住的画刷改色应当抛异常");

            // ---- 阶段 ③:换资源项 + DynamicResource → 跟着变 ----
            //
            // 用一个 DynamicResource 绑定的控件来验「换项」这条路是通的。
            dict["Probe"] = new SolidColorBrush(Colors.Red);
            var dynamic = new TextBlock();
            dynamic.SetResourceReference(TextBlock.ForegroundProperty, "Probe");
            window.Content = dynamic;

            dict["Probe"] = new SolidColorBrush(Colors.Blue);
            Drain(app.Dispatcher);

            Assert.Equal(Colors.Blue, ((SolidColorBrush)dynamic.Foreground).Color);

            // ---- 阶段 ④:对照组 —— StaticResource 永不更新 ----
            var before = ((SolidColorBrush)button.Foreground).Color;
            dict["TextBrush"] = new SolidColorBrush(Colors.Yellow);
            Drain(app.Dispatcher);
            var after = ((SolidColorBrush)button.Foreground).Color;
            AppLog.Write($"③ StaticResource 对照:初始 {before},换项后 {after}");
            Assert.Equal(before, after);

            // 【为什么不 Shutdown】
            // Application 是整个测试程序集共用的(见 TestApp)。
            // 这里一 Shutdown,后面的测试就再也建不出新的 Application 了。
            // 窗口关掉就够了,Application 让它自己活到进程结束。
            window.Close();
        });
    }

    /// <summary>把调度器队列里排着的活抽干,让延迟通知真正发出来。</summary>
    private static void Drain(Dispatcher dispatcher)
    {
        dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
        dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        dispatcher.Invoke(() => { }, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// 在 STA 线程上跑一段 WPF 代码,并把里面抛的异常带回调用线程。
    ///
    /// WPF 的很多类型(Dispatcher、InputManager、依赖属性)要求 STA 线程,
    /// 而 xunit 默认给的是 MTA —— 不这么包一层,测试会以
    /// 「The calling thread must be STA」失败,那不是被测代码的问题。
    /// </summary>
    private static void RunSta(Action action)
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
        thread.Start();
        thread.Join();

        if (failure is not null)
            throw new Xunit.Sdk.XunitException("STA 线程里抛了异常: " + failure);
    }
}
