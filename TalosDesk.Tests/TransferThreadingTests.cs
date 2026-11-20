using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 传输流水跨线程的那条路。
///
/// 【★ 这组测试钉的是「下载失败」那个真凶】
/// 传输跑在后台线程,而 <c>TransferJournal.Records</c> 是个 ObservableCollection,
/// 订阅它的面板收到通知后会直接重建 WPF 元素。
/// 之前集合是在后台线程上改的,于是面板在后台线程上摸 UI ——
/// WPF 抛「另一个线程拥有这个对象」,那个异常顺着进度回调从
/// <c>client.Download</c> 里冒出来,被当成「下载失败」catch 住。
/// 用户看到的是「下载失败:The calling thread cannot access this object…」,
/// 而真实原因只是进度条更新时摸错了线程。
///
/// 所以这里模拟「后台线程报进度」,断言它不会炸。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与资源字典,并行会互相覆写主题状态。同集合串行。
[Collection("WPF 共享 Application")]
public class TransferJournalThreadingTests
{
    [Fact]
    public void ReportFromBackgroundThreadDoesNotThrow()
    {
        Sta.Run(() =>
        {
            // 【为什么必须造一个 Application】
            // TransferJournal 是靠 Application.Current.Dispatcher 找 UI 线程的。
            // 没有 Application 就找不到调度器 —— 生产环境里主窗口跑在
            // 应用的主线程上,所以一定找得到。
            TestApp.Ensure();

            var record = TransferJournal.Start("↓ /root/x.txt", "下载", 100);

            // 后台线程报进度 —— 之前这里就是炸的地方。
            Exception? error = null;
            var thread = new Thread(() =>
            {
                try
                {
                    for (var i = 0; i <= 100; i += 10)
                        TransferJournal.Report(record, i, 100);

                    TransferJournal.Finish(record, ok: true);
                }
                catch (Exception ex)
                {
                    error = ex;
                }
            });

            thread.IsBackground = true;
            thread.Start();
            thread.Join();

            Assert.Null(error);
        });
    }

    /// <summary>
    /// 集合的改动最终要落到 UI 线程上。
    ///
    /// 后台线程改完之后,集合里那条记录得在 UI 线程上可见 ——
    /// 也就是说改动确实被调度过去了,而不是被丢掉了。
    /// </summary>
    [Fact]
    public void BackgroundUpdateReachesCollectionOnUiThread()
    {
        Sta.Run(() =>
        {
            _ = TestApp.Ensure();

            var record = TransferJournal.Start("↑ /tmp/a.txt", "上传", 50);

            var thread = new Thread(() => TransferJournal.Report(record, 50, 50));
            thread.IsBackground = true;
            thread.Start();
            thread.Join();

            // 后台线程刚改完,调度器可能还没跑。把调度器抽干再断言。
            Drain();

            var updated = TransferJournal.Records.FirstOrDefault(r => r.Title == record.Title);
            Assert.NotNull(updated);
            Assert.Equal(50, updated!.Bytes);
        });
    }

    /// <summary>把调度器抽干:让排队的 BeginInvoke 都跑完。</summary>
    private static void Drain()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher is null)
            return;

        dispatcher.Invoke(() => { }, DispatcherPriority.SystemIdle);
    }
}

/// <summary>
/// 标签条的底色必须跟主题走。
///
/// 【★ 这组测试钉的是「浅色主题下那条黑杠」】
/// <c>TabGroup</c> 原来用 <c>ThemeLookup.Brush("BgElevBrush")</c> 取色 ——
/// 那是「一次性取值」,调用的那一刻把画刷取出来,之后再也不跟着主题变。
/// 所以切到浅色主题之后,标签条还是深色的 #171A21,
/// 在浅色界面里就是一条突兀的黑杠。
///
/// 现在改成 <c>SetResourceReference</c>(DynamicResource 语义),
/// 主题一换它自己就跟着变。这条测试把这件事钉住。
/// </summary>
// 【不能和其他 WPF 类并行跑】共用进程级 Application 与资源字典,并行会互相覆写主题状态。同集合串行。
[Collection("WPF 共享 Application")]
public class TabGroupThemeTests
{
    [Fact]
    public void TabStripBackgroundFollowsTheme()
    {
        Sta.Run(() =>
        {
            // 【为什么必须挂进一个 Window】
            // DynamicResource 的变更通知是顺着「可视树 → 资源拥有者」这条链发的。
            // 资源字典挂哪儿,查找就从哪儿开始 —— 生产环境里
            // ThemeController 把字典挂在窗口级(TalosDesk.csproj 的 MainWindow)。
            // 所以这里也照抄:字典挂窗口级,组挂在窗口的内容里。
            // 只挂应用级是测不出来的 —— 那条链根本没接上。
            var app = TestApp.Ensure();
            var window = new Window { Width = 400, Height = 300 };

            var dict = new ResourceDictionary();
            window.Resources.MergedDictionaries.Add(dict);

            // 先装深色:标签条应当拿到深色的 BgElevBrush。
            var dark = TalosDesk.ThemePalette.ById("dark");
            dark.ApplyTo(dict);

            var group = new TalosDesk.Sessions.TabGroup();
            window.Content = group.Root;
            window.Show();

            var strip = FindStrip(group);
            Assert.NotNull(strip);

            var darkColor = ((SolidColorBrush)strip!.Background).Color;
            Assert.Equal(dark.ColorOf("BgElevBrush"), darkColor);

            // 换成浅色:标签条必须跟着换,不能还停在深色。
            var light = TalosDesk.ThemePalette.ById("light");
            light.ApplyTo(dict);

            // 资源变更通知是异步派发的,得让调度器跑一轮。
            var dispatcher = Application.Current?.Dispatcher;
            dispatcher?.Invoke(() => { }, DispatcherPriority.SystemIdle);

            var lightColor = ((SolidColorBrush)strip.Background).Color;
            Assert.Equal(light.ColorOf("BgElevBrush"), lightColor);

            // 关键:浅色主题下不能还是深色 —— 这就是那条黑杠。
            Assert.NotEqual(dark.ColorOf("BgElevBrush"), lightColor);

            window.Close();
        });
    }

    /// <summary>从组里找出标签条那个 Border(有 ScrollViewer 子的那个)。</summary>
    private static Border? FindStrip(TalosDesk.Sessions.TabGroup group)
    {
        foreach (var child in group.Root.Children)
        {
            if (child is Border border && border.Child is ScrollViewer)
                return border;
        }

        return null;
    }
}
