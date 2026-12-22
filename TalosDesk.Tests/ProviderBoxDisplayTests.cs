using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 厂商下拉回归:选中框显示的是厂商名(经 ProviderChoice.ToString 转出的本地化名称),
/// 不能把内部类型名/记录 ToString 露给用户。
///
/// 【为什么每个用例都套 AvaloniaUi.Run】要构造 SettingsWindow 等 Avalonia 元素,
/// 它们必须在 UI 线程上创建。
/// </summary>
public class ProviderBoxDisplayTests
{
    [Fact]
    public void SelectionBoxShowsVendorNameNotToString() => AvaloniaUi.Run(() =>
    {
        var window = new SettingsWindow(new TalosDesk.Agent.Settings(), new AppPreferences());
        try
        {
            var combo = window.ProviderBox;
            var item = combo.SelectedItem;
            Assert.NotNull(item);

            var text = item!.ToString() ?? string.Empty;
            Assert.False(string.IsNullOrWhiteSpace(text));
            Assert.DoesNotContain("ProviderChoice", text);
            Assert.DoesNotContain("ProviderView", text);

            // 展示文本必须是当前语言下的厂商名,不是类型名。
            var view = item.GetType().GetProperty("View")!.GetValue(item)!;
            var name = (string)view.GetType().GetProperty("Name")!.GetValue(view)!;
            Assert.Equal(Loc.T(name), text);
        }
        finally
        {
            window.Close();
        }
    });

    /// <summary>
    /// 助手面板的「模型」入口传 startTab=2,设置窗必须直落模型页,
    /// 不能还停在外观页让用户自己再点一次页签。
    /// </summary>
    [Fact]
    public void StartTabTwoLandsOnModelPage() => AvaloniaUi.Run(() =>
    {
        var window = new SettingsWindow(new TalosDesk.Agent.Settings(), new AppPreferences(), startTab: 2);
        try
        {
            Assert.True(window.ModelScroll.IsVisible);
            Assert.False(window.AppearanceScroll.IsVisible);
            Assert.False(window.ShortcutPanelHost.IsVisible);
        }
        finally
        {
            window.Close();
        }
    });
}
