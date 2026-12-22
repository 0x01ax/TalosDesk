using System.Threading;
using Avalonia.Controls;
using Avalonia.Media;
using TalosDesk.Sessions;
using TalosDesk.Ssh;
using TalosDesk.Theming;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 传输流水跨线程的那条路。
///
/// 【★ 这组测试钉的是「下载失败」那个真凶】
/// 传输跑在后台线程,而 <c>TransferJournal.Records</c> 是个 ObservableCollection,
/// 订阅它的面板收到通知后会直接重建界面元素。
/// 之前集合是在后台线程上改的,于是面板在后台线程上摸 UI ——
/// 界面层抛「另一个线程拥有这个对象」,那个异常顺着进度回调从
/// <c>client.Download</c> 里冒出来,被当成「下载失败」catch 住。
/// 用户看到的是「下载失败:The calling thread cannot access this object…」,
/// 而真实原因只是进度条更新时摸错了线程。
///
/// 所以这里模拟「后台线程报进度」,断言它不会炸。
/// </summary>
public class TransferJournalThreadingTests
{
    [Fact]
    public void ReportFromBackgroundThreadDoesNotThrow()
    {
        var record = AvaloniaUi.Run(() =>
        {
            TransferJournal.Records.Clear();
            return TransferJournal.Start("↓ /root/x.txt", "下载", 100);
        });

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

        // 把后台线程 Post 过来的改动在 UI 线程上跑完。
        AvaloniaUi.WaitUntil(() => AvaloniaUi.Run(() =>
            TransferJournal.Records.Any(r => r.Title == record.Title && r.State == "完成")));

        Assert.Null(error);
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
        var record = AvaloniaUi.Run(() =>
        {
            TransferJournal.Records.Clear();
            return TransferJournal.Start("↑ /tmp/a.txt", "上传", 50);
        });

        var thread = new Thread(() => TransferJournal.Report(record, 50, 50));
        thread.IsBackground = true;
        thread.Start();
        thread.Join();

        // 后台线程刚改完,调度器可能还没跑。把 UI 队列抽干再断言。
        AvaloniaUi.WaitUntil(() => AvaloniaUi.Run(() =>
            TransferJournal.Records.Any(r => r.Title == record.Title && r.Bytes == 50)));

        var updated = AvaloniaUi.Run(() =>
            TransferJournal.Records.FirstOrDefault(r => r.Title == record.Title));
        Assert.NotNull(updated);
        Assert.Equal(50, updated!.Bytes);
    }
}

/// <summary>
/// 标签条的底色必须跟主题走。
///
/// 【★ 这组测试钉的是「浅色主题下那条黑杠」】
/// <c>TabGroup</c> 用 <c>ThemeLookup.Brush("TabStripBrush")</c> 取当前主题快照,
/// 换主题后由宿主重新调 <c>ApplyTheme()</c> 刷新。
/// 之前漏了刷新,切到浅色主题之后标签条还是深色,
/// 在浅色界面里就是一条突兀的黑杠。这条测试把这件事钉住。
/// </summary>
public class TabGroupThemeTests
{
    [Fact]
    public void TabStripBackgroundFollowsTheme() => AvaloniaUi.Run(() =>
    {
        var dark = ThemePalette.ById(ThemeCatalog.Glass)!;
        ThemeController.Apply(dark);

        var group = new TabGroup();
        var strip = FindStrip(group);
        Assert.NotNull(strip);

        Assert.Equal(dark.ColorOf("TabStripBrush"), ((ISolidColorBrush)strip!.Background!).Color);

        // 换成浅色:宿主换主题后重新 ApplyTheme,标签条必须跟着换。
        var light = ThemePalette.ById(ThemeCatalog.Paper)!;
        ThemeController.Apply(light);
        group.ApplyTheme();

        var lightColor = ((ISolidColorBrush)strip.Background!).Color;
        Assert.Equal(light.ColorOf("TabStripBrush"), lightColor);

        // 关键:浅色主题下不能还是深色 —— 这就是那条黑杠。
        Assert.NotEqual(dark.ColorOf("TabStripBrush"), lightColor);

        // 还原默认主题,免得影响同进程里后面的测试。
        ThemeController.Apply(dark);
    });

    /// <summary>从组里找出标签条那个 Border(有 ScrollViewer 子的那个)。</summary>
    private static Border? FindStrip(TabGroup group)
    {
        foreach (var child in group.Root.Children)
        {
            if (child is Border border && border.Child is ScrollViewer)
                return border;
        }

        return null;
    }
}
