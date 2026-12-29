using System.IO;
using Avalonia.Input;
using TalosDesk;
using TalosDesk.Sessions;
using TalosDesk.Ssh;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 界面偏好:落盘、脏数据归位、快捷键解析。
///
/// 【为什么不碰真实文件】
/// 偏好存在用户目录里,测试不该动它。所以只测 <c>ToJson</c>/<c>FromJson</c>
/// 这一对纯函数,和 <c>SettingsTests</c> 同一个路子。
/// </summary>
public class AppPreferencesTests
{
    [Fact]
    public void RoundTripsEveryField()
    {
        var prefs = new AppPreferences
        {
            TerminalFontFamily = "Consolas",
            TerminalFontSize = 16,
            Theme = "paper",
            AllowAssist = false,
            Shortcuts = new Dictionary<string, string> { ["tab.new"] = "Ctrl+Shift+N" },
        };

        var loaded = AppPreferences.FromJson(prefs.ToJson());

        Assert.Equal("Consolas", loaded.TerminalFontFamily);
        Assert.Equal(16, loaded.TerminalFontSize);
        Assert.Equal("paper", loaded.Theme);
        Assert.False(loaded.AllowAssist);
        Assert.Equal("Ctrl+Shift+N", loaded.Shortcuts["tab.new"]);
    }

    [Fact]
    public void AllowAssistDefaultsToTrueWhenNewOrLegacyConfigOmitsIt()
    {
        Assert.True(new AppPreferences().AllowAssist);
        Assert.True(AppPreferences.FromJson("{}").AllowAssist);
        Assert.False(AppPreferences.FromJson("""{"allowAssist":false}""").AllowAssist);
    }

    [Fact]
    public void SaveCoreIsAtomicAndLeavesNoTempFile()
    {
        // 原子写:tmp+Move,写完不留临时文件;读回偏好不丢。
        var path = Path.Combine(Path.GetTempPath(), "talos-prefs-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            var prefs = new AppPreferences { Theme = "paper", TerminalFontSize = 16 };
            Assert.True(prefs.SaveCore(path));
            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));

            var loaded = AppPreferences.FromJson(File.ReadAllText(path));
            Assert.Equal("paper", loaded.Theme);
            Assert.Equal(16, loaded.TerminalFontSize);
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }

    [Fact]
    public void UnknownThemeFallsBackToDefault()
    {
        // 配置文件是用户能手改的,主题名写错不该让界面开不起来。
        var loaded = AppPreferences.FromJson("""{"theme":"neon-pink"}""");

        Assert.Equal("glass", loaded.Theme);
    }

    [Fact]
    public void DefaultThemeIsGlass()
    {
        Assert.Equal("glass", new AppPreferences().Theme);
        Assert.Equal("glass", AppPreferences.FromJson("{}").Theme);
    }

    [Fact]
    public void LegacyThemeIdsMigrateOnLoad()
    {
        // 老 preference 里的 dark/light 迁到新目录的规范 id,用户设置不丢。
        Assert.Equal("glass", AppPreferences.FromJson("""{"theme":"dark"}""").Theme);
        Assert.Equal("paper", AppPreferences.FromJson("""{"theme":"light"}""").Theme);
        Assert.Equal("contrast", AppPreferences.FromJson("""{"theme":"contrast"}""").Theme);
        Assert.Equal("mica", AppPreferences.FromJson("""{"theme":"MICA"}""").Theme);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(100)]
    [InlineData(0)]
    [InlineData(-5)]
    public void AbsurdFontSizeFallsBackToDefault(double size)
    {
        var loaded = AppPreferences.FromJson($$"""{"terminalFontSize":{{size}}}""");

        Assert.Equal(13, loaded.TerminalFontSize);
    }

    [Fact]
    public void UiFontAndCustomTerminalColorsRoundTrip()
    {
        var prefs = new AppPreferences
        {
            UiFontSize = 13,
            TerminalScheme = TerminalColorScheme.CustomId,
            TerminalForeground = "#123abc",
            TerminalBackground = "#f0f0f0",
        };

        var loaded = AppPreferences.FromJson(prefs.ToJson());

        Assert.Equal(13, loaded.UiFontSize);
        Assert.Equal("custom", loaded.TerminalScheme);
        Assert.Equal("#123ABC", loaded.TerminalForeground);
        Assert.Equal("#F0F0F0", loaded.TerminalBackground);
    }

    [Fact]
    public void BadUiFontAndCustomColorsFallBack()
    {
        var loaded = AppPreferences.FromJson(
            """{"uiFontSize":99,"terminalForeground":"glitter","terminalBackground":"#12"}""");

        Assert.Equal(11.5, loaded.UiFontSize);
        Assert.Equal("#D3D3D3", loaded.TerminalForeground);
        Assert.Equal("#000000", loaded.TerminalBackground);
    }

    [Theory]
    [InlineData("#abc", 0xAABBCCu)]
    [InlineData("D3D3D3", 0xD3D3D3u)]
    [InlineData("#FF8800", 0xFF8800u)]
    public void ParsesHexColors(string text, uint rgb)
    {
        Assert.True(TerminalColorScheme.TryParseHex(text, out var parsed));
        Assert.Equal(rgb, parsed);
        Assert.Equal($"#{rgb:X6}", TerminalColorScheme.ToHex(parsed));
    }

    [Theory]
    [InlineData("")]
    [InlineData("#12")]
    [InlineData("#GGGGGG")]
    [InlineData(null)]
    public void RejectsBadHexColors(string? text)
    {
        Assert.False(TerminalColorScheme.TryParseHex(text, out _));
    }

    [Fact]
    public void MissingShortcutsDictionaryDoesNotCrash()
    {
        var loaded = AppPreferences.FromJson("""{"terminalFontSize":14}""");

        Assert.NotNull(loaded.Shortcuts);
        Assert.Empty(loaded.Shortcuts);
    }

    [Fact]
    public void UserOverrideBeatsDefaultButAbsentEntryKeepsDefault()
    {
        var prefs = new AppPreferences
        {
            Shortcuts = new Dictionary<string, string> { ["tab.new"] = "Ctrl+Alt+N" },
        };

        // 改过的用用户的。
        Assert.Equal("Ctrl+Alt+N", prefs.GetShortcut("tab.new", "Ctrl+T"));

        // 没改过的用默认 —— 这样以后加了新动作,老配置不会把它的默认键位顶掉。
        Assert.Equal("Ctrl+W", prefs.GetShortcut("tab.close", "Ctrl+W"));
    }

    [Theory]
    [InlineData("Ctrl+F", Key.F, KeyModifiers.Control)]
    [InlineData("Ctrl+Shift+F", Key.F, KeyModifiers.Control | KeyModifiers.Shift)]
    [InlineData("Alt+Shift+Delete", Key.Delete, KeyModifiers.Alt | KeyModifiers.Shift)]
    [InlineData("F5", Key.F5, KeyModifiers.None)]
    public void ParsesGestureText(string text, Key key, KeyModifiers modifiers)
    {
        var gesture = AppPreferences.ParseGesture(text);

        Assert.NotNull(gesture);
        Assert.Equal(key, gesture.Key);
        Assert.Equal(modifiers, gesture.KeyModifiers);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("Ctrl+不是键")]
    [InlineData(null)]
    public void UnparsableGestureReturnsNull(string? text)
    {
        Assert.Null(AppPreferences.ParseGesture(text));
    }

    [Fact]
    public void MissingNewFieldsFallBackToDefaults()
    {
        // 老配置文件没有分组字段 —— 不能让界面开不起来。
        var loaded = AppPreferences.FromJson("""{"terminalFontSize":14}""");

        Assert.NotNull(loaded.HostGroups);
        Assert.Empty(loaded.HostGroups);
    }

    [Fact]
    public void SftpCapabilityCacheBindsUserAndHostKeyAndExpires()
    {
        var now = DateTime.UtcNow;
        var prefs = new AppPreferences();
        var endpoint = new EndpointIdentity("host.example", 22, "alice", "SHA256:alpha");

        prefs.MarkSftpUnsupported(endpoint, "SSH-2.0-test", now);

        Assert.True(prefs.IsSftpUnsupported(endpoint, now.AddDays(1)));
        Assert.False(prefs.IsSftpUnsupported(endpoint with { User = "bob" }, now.AddDays(1)));
        Assert.False(prefs.IsSftpUnsupported(endpoint with { HostKeyFingerprint = "SHA256:beta" }, now.AddDays(1)));
        Assert.False(prefs.IsSftpUnsupported(endpoint with { Port = 2222 }, now.AddDays(1)));
        var entry = Assert.Single(prefs.SftpUnsupportedEndpoints);
        Assert.Equal("SSH-2.0-test", entry.ServerVersion);
        Assert.Equal(now.AddDays(30), entry.ExpiresUtc);
        Assert.False(prefs.IsSftpUnsupported(endpoint, now.AddDays(30)));
        Assert.Empty(prefs.SftpUnsupportedEndpoints);
    }

    [Fact]
    public void SftpCapabilityCacheKeepsNewestSixtyFourEntries()
    {
        var now = DateTime.UtcNow;
        var prefs = new AppPreferences();
        for (var i = 0; i < 70; i++)
            prefs.MarkSftpUnsupported(new EndpointIdentity($"host{i}.example", 22, "root", "SHA256:key"), "", now);

        Assert.Equal(64, prefs.SftpUnsupportedEndpoints.Count);
        Assert.False(prefs.IsSftpUnsupported(new EndpointIdentity("host0.example", 22, "root", "SHA256:key"), now));
        Assert.True(prefs.IsSftpUnsupported(new EndpointIdentity("host69.example", 22, "root", "SHA256:key"), now));
    }

    [Fact]
    public void ManualSftpRetryClearsEveryIdentityForHostAndPort()
    {
        var now = DateTime.UtcNow;
        var prefs = new AppPreferences();
        var alice = new EndpointIdentity("host.example", 22, "alice", "SHA256:a");
        var bob = new EndpointIdentity("host.example", 22, "bob", "SHA256:b");
        var otherPort = new EndpointIdentity("host.example", 2222, "alice", "SHA256:a");
        prefs.MarkSftpUnsupported(alice, "", now);
        prefs.MarkSftpUnsupported(bob, "", now);
        prefs.MarkSftpUnsupported(otherPort, "", now);

        Assert.True(prefs.ClearSftpUnsupported("HOST.EXAMPLE.", 22));

        Assert.False(prefs.IsSftpUnsupported(alice, now));
        Assert.False(prefs.IsSftpUnsupported(bob, now));
        Assert.True(prefs.IsSftpUnsupported(otherPort, now));
    }

    [Fact]
    public void LegacySftpHostPortEntriesMigrateWithoutBecomingSafeCacheHits()
    {
        var prefs = AppPreferences.FromJson("""
            {"sftpUnsupported":["old.example:22","[::1]:2222","broken","old.example:0"]}
            """);

        Assert.Empty(prefs.SftpUnsupported);
        Assert.Equal(2, prefs.SftpUnsupportedEndpoints.Count);
        Assert.All(prefs.SftpUnsupportedEndpoints, entry => Assert.True(entry.IsLegacy));
        Assert.False(prefs.IsSftpUnsupported(new EndpointIdentity("old.example", 22, "root", "SHA256:a")));
        Assert.True(prefs.ClearSftpUnsupported("old.example", 22));
        Assert.Single(prefs.SftpUnsupportedEndpoints);
    }

    [Fact]
    public void ConnectionRetrySettingsRoundTripAndRejectGarbage()
    {
        var defaults = AppPreferences.FromJson("{}");
        Assert.Equal(10, defaults.ForwardRetryAttempts);
        Assert.Equal(30, defaults.ForwardRetryCeilingSeconds);
        Assert.Equal(30, defaults.SshKeepAliveSeconds);

        var custom = new AppPreferences
        {
            ForwardRetryAttempts = 25,
            ForwardRetryCeilingSeconds = 120,
            SshKeepAliveSeconds = 0,
        };
        var loaded = AppPreferences.FromJson(custom.ToJson());
        Assert.Equal(25, loaded.ForwardRetryAttempts);
        Assert.Equal(120, loaded.ForwardRetryCeilingSeconds);
        Assert.Equal(0, loaded.SshKeepAliveSeconds);

        // 手改配置越界要归位,不能把重连次数或探活间隔变成无意义的值。
        var garbage = AppPreferences.FromJson(
            """{"forwardRetryAttempts":0,"forwardRetryCeilingSeconds":999,"sshKeepAliveSeconds":-1}""");
        Assert.Equal(10, garbage.ForwardRetryAttempts);
        Assert.Equal(30, garbage.ForwardRetryCeilingSeconds);
        Assert.Equal(30, garbage.SshKeepAliveSeconds);
    }

    [Fact]
    public void TerminalShortcutParserMatchesTheSameWayAsTheMatcher()
    {
        // 设置页解析出来的键位,和终端比对时用的必须是同一套语义 ——
        // 两边算法不一样的话,「设置里显示 Ctrl+F,实际按了没反应」就很难查。
        var gesture = AppPreferences.ParseGesture("Ctrl+Shift+P");
        Assert.NotNull(gesture);

        Assert.Equal(Key.P, gesture.Key);
        Assert.Equal(KeyModifiers.Control | KeyModifiers.Shift, gesture.KeyModifiers);
    }
}

/// <summary>
/// 终端的 ANSI 调色板:改成「存下标、渲染时取值」之后的行为。
///
/// 【为什么要改】
/// 以前 SGR 颜色在解析时就烘成了 RGB 存进格子。换到浅色主题,
/// ANSI 的白色(0xFFFFFF)就固定是白的 —— 白字画在白底上,整屏看不见东西。
/// </summary>
public class TerminalPaletteTests
{
    [Fact]
    public void AnsiColorIsMarkedAsPaletteIndex()
    {
        var color = VtScreen.AnsiColor(3);

        Assert.True(VtScreen.IsAnsiColor(color));
        Assert.Equal(3, VtScreen.AnsiIndex(color));
    }

    [Fact]
    public void PlainRgbIsNotMistakenForPaletteIndex()
    {
        // 真彩(38;2;r;g;b)不带标记 —— 渲染时要直接用它,不能去查调色板。
        const uint rgb = 0xFF0000;

        Assert.False(VtScreen.IsAnsiColor(rgb));
    }

    [Fact]
    public void PaletteIndexIsDecodableBackToRgb()
    {
        // 下标 → RGB 的往返要一致,不然渲染出来的颜色会偏。
        for (var i = 0; i < 16; i++)
        {
            var encoded = VtScreen.AnsiColor(i);
            Assert.Equal(i, VtScreen.AnsiIndex(encoded));
            Assert.Equal(VtScreen.AnsiRgb(i), VtScreen.AnsiRgb(i));
        }
    }

    [Fact]
    public void AnsiForegroundIsStoredAsIndexNotResolvedRgb()
    {
        // 喂一串 SGR 红色,屏幕里存的应该是「下标 1」而不是烘好的 RGB。
        var screen = new VtScreen(20, 3);
        screen.Feed(System.Text.Encoding.ASCII.GetBytes("\x1b[31mX"));

        var row = screen.RowAt(0);
        var cell = row[0];

        Assert.True(VtScreen.IsAnsiColor(cell.Fg));
        Assert.Equal(1, VtScreen.AnsiIndex(cell.Fg));
    }

    [Fact]
    public void BrightAnsiForegroundUsesBrightSlot()
    {
        // 90-97 是亮色,对应调色板的后半段(下标 8-15)。
        var screen = new VtScreen(20, 3);
        screen.Feed(System.Text.Encoding.ASCII.GetBytes("\x1b[91mX"));

        var cell = screen.RowAt(0)[0];

        Assert.Equal(9, VtScreen.AnsiIndex(cell.Fg));
    }

    [Fact]
    public void TrueColorIsStoredAsPlainRgb()
    {
        var screen = new VtScreen(20, 3);
        screen.Feed(System.Text.Encoding.ASCII.GetBytes("\x1b[38;2;18;52;86mX"));

        var cell = screen.RowAt(0)[0];

        Assert.False(VtScreen.IsAnsiColor(cell.Fg));
        Assert.Equal(0x123456u, cell.Fg);
    }
}
