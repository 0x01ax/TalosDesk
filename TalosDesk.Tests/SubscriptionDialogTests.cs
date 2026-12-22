using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 订阅对话框必须能被构造出来。
///
/// 1.1.3 装包实测:点「添加订阅」直接抛 NullReferenceException 并带崩进程 ——
/// XAML 给「全选可用」写了 IsChecked="True",解析到那一行立刻触发 Checked,
/// 而底部的 ImportButton 还没被赋值,UpdateCount 撞空。
/// 这条用例只做一件事:构造。它比任何截图都可靠,因为崩溃就发生在构造函数里。
/// </summary>
public class SubscriptionDialogTests
{
    [Fact]
    public void CtorSurvivesXamlInitializationWithSelectAllChecked() => AvaloniaUi.Run(() =>
    {
        var dialog = new SubscriptionDialog(null);

        // 「全选可用」的初始勾选必须在构造完成后仍然成立(它是被挪出 XAML 的)。
        Assert.True(dialog.SelectAllBox.IsChecked == true);
        dialog.Close();
    });
}
