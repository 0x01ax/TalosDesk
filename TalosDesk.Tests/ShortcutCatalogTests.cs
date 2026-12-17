using TalosDesk;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 快捷键目录(Core 的 <see cref="ShortcutCatalog"/> 与 WPF 壳的包装)。
///
/// 【为什么钉这些】设置页显示什么、按下去触发什么、落进 preferences.json 的键位文本,
/// 全靠这份清单。id 重复会让两个动作抢同一个覆盖项;默认键位写成解析不了的文本,
/// 用户没改过的动作就直接失灵。
/// </summary>
public class ShortcutCatalogTests
{
    [Fact]
    public void EveryActionIdIsUnique()
    {
        var ids = ShortcutCatalog.All.Select(d => d.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Fact]
    public void EveryActionHasNameCategoryAndDefaultGesture()
    {
        Assert.NotEmpty(ShortcutCatalog.All);
        Assert.All(ShortcutCatalog.All, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Id));
            Assert.False(string.IsNullOrWhiteSpace(d.Name));
            Assert.False(string.IsNullOrWhiteSpace(d.Category));
            Assert.True(d.Enabled);
        });
    }

    [Theory]
    [InlineData("tab.new", "Ctrl+T")]
    [InlineData("pane.split", "Alt+Shift+D")]
    [InlineData("term.copy", "Ctrl+C")]
    [InlineData("view.vault", "Ctrl+1")]
    [InlineData("connect.quick", "Ctrl+K")]
    [InlineData("app.settings", "Ctrl+,")]
    public void DefaultGesturesStayStable(string id, string gesture)
    {
        // 键位文本是落盘格式,改了就相当于把所有老用户的默认键位悄悄换掉。
        var definition = ShortcutCatalog.Find(id);

        Assert.NotNull(definition);
        Assert.Equal(gesture, definition!.DefaultGesture);
    }

    [Fact]
    public void FindReturnsNullForUnknownId()
    {
        Assert.Null(ShortcutCatalog.Find("no.such.action"));
    }

    [Fact]
    public void EveryDefaultGestureParsesOnWpf()
    {
        Assert.All(ShortcutCatalog.All, d =>
            Assert.NotNull(AppPreferences.ParseGesture(d.DefaultGesture)));
    }

    [Fact]
    public void WpfCatalogMirrorsCoreDefinitions()
    {
        var core = ShortcutCatalog.All;
        var wpf = WpfShortcutCatalog.All;

        Assert.Equal(core.Count, wpf.Count);
        for (var i = 0; i < core.Count; i++)
        {
            Assert.Equal(core[i].Id, wpf[i].Id);
            Assert.Equal(core[i].Name, wpf[i].Name);
            Assert.Equal(core[i].Category, wpf[i].Category);
            Assert.Equal(core[i].DefaultGesture, wpf[i].DefaultGesture);
            Assert.NotNull(WpfShortcutCatalog.Find(core[i].Id));
        }
    }

    [Fact]
    public void ThemeCatalogAcceptsExactlyTheFiveThemes()
    {
        Assert.Equal(new[] { "glass", "linear", "mica", "paper", "contrast" }, ThemeCatalog.Ids);
        Assert.Equal("glass", ThemeCatalog.Default);
        Assert.True(ThemeCatalog.IsKnown("glass"));
        Assert.True(ThemeCatalog.IsKnown("LINEAR"));
        Assert.True(ThemeCatalog.IsKnown("mica"));
        Assert.True(ThemeCatalog.IsKnown("paper"));
        Assert.True(ThemeCatalog.IsKnown("contrast"));
        Assert.False(ThemeCatalog.IsKnown("neon-pink"));
        Assert.False(ThemeCatalog.IsKnown(""));
        Assert.False(ThemeCatalog.IsKnown(null));
    }

    [Fact]
    public void ThemeCatalogMigratesLegacyIds()
    {
        Assert.True(ThemeCatalog.IsKnown("dark"));
        Assert.True(ThemeCatalog.IsKnown("LIGHT"));
        Assert.Equal("glass", ThemeCatalog.Normalize("dark"));
        Assert.Equal("paper", ThemeCatalog.Normalize("light"));
        Assert.Equal("contrast", ThemeCatalog.Normalize("contrast"));
        Assert.Equal("glass", ThemeCatalog.Normalize("GLASS"));
        Assert.Null(ThemeCatalog.Normalize("neon-pink"));
        Assert.Null(ThemeCatalog.Normalize(null));
    }
}
