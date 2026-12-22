using System.Text;
using Avalonia.Media;
using TalosDesk.Terminal;
using TalosDesk.Theming;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端配色方案目录。钉住的是「每套都是完整的 16 色」——
/// 少一格会让 8 亮色落到别的下标上,表现出来就是颜色串位。
/// </summary>
public class TerminalColorSchemeTests
{
    [Fact]
    public void EverySchemeHasSixteenPaletteEntries()
    {
        foreach (var scheme in TerminalColorScheme.All)
        {
            if (scheme.FollowsTheme)
                continue;

            Assert.Equal(16, scheme.Ansi.Length);
        }
    }

    [Fact]
    public void SchemeIdsAreUnique()
    {
        var ids = TerminalColorScheme.All.Select(s => s.Id).ToList();

        Assert.Equal(ids.Count, ids.Distinct(StringComparer.OrdinalIgnoreCase).Count());
    }

    [Fact]
    public void FollowThemeIsTheFirstAndDefaultScheme()
    {
        Assert.True(TerminalColorScheme.All[0].FollowsTheme);
        Assert.Equal(TerminalColorScheme.FollowThemeId, TerminalColorScheme.All[0].Id);
    }

    [Fact]
    public void UnknownIdFallsBackToFollowTheme()
    {
        // 老配置或手改坏的 id 不能把终端弄成纯黑:退回跟随主题。
        Assert.Equal(TerminalColorScheme.FollowThemeId, TerminalColorScheme.ById("no-such-scheme").Id);
        Assert.Equal(TerminalColorScheme.FollowThemeId, TerminalColorScheme.ById(null).Id);
    }

    [Fact]
    public void IdLookupIsCaseInsensitive()
    {
        Assert.Equal("dracula", TerminalColorScheme.ById("Dracula").Id);
    }

    [Fact]
    public void FixedSchemesCarryTheirOwnBackground()
    {
        // 固定方案的底色必须与「跟随主题」区分开,否则选了等于没选。
        foreach (var scheme in TerminalColorScheme.All.Where(s => !s.FollowsTheme))
            Assert.NotEqual(0u, scheme.Background);
    }
}

/// <summary>
/// SGR 属性的解析。粗体既有字形含义又有「8 色提亮」含义,
/// 这两层分开存才不会跟 SGR 的先后顺序打架。
/// </summary>
public class TerminalAttributesTests
{
    private static Cell CellAt(string sequence, int column = 0)
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(Encoding.ASCII.GetBytes(sequence));
        return screen.RowAt(0)[column];
    }

    [Theory]
    [InlineData("\x1b[1;31m")]
    [InlineData("\x1b[31;1m")]
    public void BoldKeepsTheBasePaletteIndex(string sequence)
    {
        // 先粗体再红色、先红色再粗体,存下来的都该是「下标 1 + 粗体」,
        // 亮色由渲染层叠加 —— 否则两种写法会画出不同颜色。
        var cell = CellAt(sequence + "X");

        Assert.Equal(1, VtScreen.AnsiIndex(cell.Fg));
        Assert.True((cell.Flags & CellFlags.Bold) != 0);
    }

    [Fact]
    public void ResettingBoldKeepsTheColour()
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(Encoding.ASCII.GetBytes("\x1b[1;31mX\x1b[22mY"));

        var bold = screen.RowAt(0)[0];
        var plain = screen.RowAt(0)[1];

        Assert.True((bold.Flags & CellFlags.Bold) != 0);
        Assert.Equal(1, VtScreen.AnsiIndex(bold.Fg));
        Assert.Equal(CellFlags.None, plain.Flags);
        Assert.Equal(1, VtScreen.AnsiIndex(plain.Fg));
    }

    [Fact]
    public void DimItalicUnderlineAndStrikeAreRecorded()
    {
        var cell = CellAt("\x1b[2;3;4;9mX");

        Assert.True((cell.Flags & CellFlags.Dim) != 0);
        Assert.True((cell.Flags & CellFlags.Italic) != 0);
        Assert.True((cell.Flags & CellFlags.Underline) != 0);
        Assert.True((cell.Flags & CellFlags.Strike) != 0);
    }

    [Fact]
    public void EachAttributeCanBeTurnedOff()
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(Encoding.ASCII.GetBytes("\x1b[1;2;3;4;9mX\x1b[22;23;24;29mY"));

        var plain = screen.RowAt(0)[1];

        Assert.Equal(CellFlags.None, plain.Flags);
    }

    [Fact]
    public void ConcealIsRecordedAndCleared()
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(Encoding.ASCII.GetBytes("\x1b[8mX\x1b[28mY"));

        Assert.True((screen.RowAt(0)[0].Flags & CellFlags.Conceal) != 0);
        Assert.Equal(CellFlags.None, screen.RowAt(0)[1].Flags);
    }

    [Fact]
    public void FullResetClearsAttributes()
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(Encoding.ASCII.GetBytes("\x1b[1;4;31mX\x1b[0mY"));

        var plain = screen.RowAt(0)[1];

        Assert.Equal(CellFlags.None, plain.Flags);
        Assert.Equal(0u, plain.Fg);
    }
}

/// <summary>
/// 偏好 → 控件的映射:选了固定方案,终端的底/字/光标/选区要真的换掉。
/// Avalonia 控件只能在 UI 线程上创建,所以全部派发到 headless UI 线程。
/// </summary>
public class TerminalAppearanceTests
{
    [Fact]
    public void FixedSchemeOverridesColours() => AvaloniaUi.Run(() =>
    {
        var scheme = TerminalColorScheme.ById("dracula");
        var terminal = new TerminalView();

        TerminalAppearance.Apply(terminal, new AppPreferences { TerminalScheme = "dracula" });

        Assert.Equal(scheme.Background, Rgb(terminal.Background));
        Assert.Equal(scheme.Foreground, Rgb(terminal.Foreground));
        Assert.Equal(scheme.Cursor, Rgb(terminal.CursorBrush));
    });

    [Fact]
    public void SwitchingBackToFollowThemeDropsTheFixedBrush() => AvaloniaUi.Run(() =>
    {
        var palette = ThemePalette.ById(ThemeCatalog.Default)!;
        ThemeController.Apply(palette);

        var terminal = new TerminalView();
        TerminalAppearance.Apply(terminal, new AppPreferences { TerminalScheme = "nord" });
        var nord = Rgb(terminal.Background);

        // 切回「跟随主题」得换回当前主题的底色,否则终端会卡在上一套配色里。
        TerminalAppearance.Apply(terminal, new AppPreferences
        {
            TerminalScheme = TerminalColorScheme.FollowThemeId,
        });

        var theme = palette.ColorOf("TermBgBrush");
        Assert.NotNull(theme);
        Assert.Equal(RgbColor(theme!.Value), Rgb(terminal.Background));
        Assert.NotEqual(nord, Rgb(terminal.Background));
    });

    private static uint Rgb(IBrush brush)
    {
        var c = ((ISolidColorBrush)brush).Color;
        return RgbColor(c);
    }

    private static uint RgbColor(Color c) => ((uint)c.R << 16) | ((uint)c.G << 8) | c.B;
}
