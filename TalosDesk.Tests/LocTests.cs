using TalosDesk;
using TalosDesk.Hosts;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 界面本地化:中文原文当键、英文表装载、插值模板、双向还原与偏好的语言字段。
/// 用 Translate(…, toEnglish) 指定方向,不改全局语言,免得并行测试互相串味。
/// </summary>
public class LocTests
{
    [Theory]
    [InlineData(null, "zh")]
    [InlineData("", "zh")]
    [InlineData("zh", "zh")]
    [InlineData("en", "en")]
    [InlineData("EN-us", "en")]
    [InlineData("english", "en")]
    [InlineData("ja", "zh")]
    public void NormalizeMapsLanguages(string? input, string expected)
    {
        Assert.Equal(expected, Loc.Normalize(input));
    }

    [Fact]
    public void EmbedsTranslationTable()
    {
        // 装载真实资源并确认不是占位小表。
        Assert.Equal("Settings", Loc.Translate("设置", true));
        Assert.True(Loc.Count > 1000, $"expected >1000 keys, got {Loc.Count}");
    }

    [Fact]
    public void TranslatesExactAndReverses()
    {
        Assert.Equal("Settings", Loc.Translate("设置", true));
        Assert.Equal("设置", Loc.Translate("Settings", false));
        Assert.Equal("Workspace", Loc.Translate("工作区", true));
    }

    [Fact]
    public void TranslatesInterpolatedTemplate()
    {
        var translated = Loc.Translate("已连接 10.0.0.1:22", true);
        Assert.Equal("Connected 10.0.0.1:22", translated);
        Assert.Equal("已连接 10.0.0.1:22", Loc.Translate(translated, false));
    }

    [Fact]
    public void TranslatorReturnsInputWhenUnknown()
    {
        Assert.Equal("没有这条翻译", Loc.Translate("没有这条翻译", true));
    }

    [Fact]
    public void DisplayCatalogsAreCovered()
    {
        Assert.Equal("Default group", Loc.Translate(HostGroups.Ungrouped, true));
        Assert.Equal("Serial", Loc.Translate("串口", true));
        Assert.Equal("-L local", Loc.Translate("-L 本地", true));
        Assert.Equal("Jump host", Loc.Translate("跳板机", true));
        Assert.Equal("Dark Glass", Loc.Translate("暗色玻璃", true));
    }

    [Fact]
    public void PreferencesRoundTripLanguage()
    {
        var prefs = new AppPreferences { Language = Loc.English };
        var loaded = AppPreferences.FromJson(prefs.ToJson());
        Assert.Equal(Loc.English, loaded.Language);

        var bad = AppPreferences.FromJson("{\"Language\":\"bogus\"}");
        Assert.Equal(Loc.Chinese, bad.Language);
    }

    [Fact]
    public void DeviceDisplayLabelsFollowLanguage()
    {
        // 中文默认下原样返回;英文走 Translate 验证对应键都收进了表。
        var device = new DeviceRecord { Protocol = HostProtocol.Serial };
        Assert.Equal("串口", device.ProtocolName);
        Assert.Equal("Serial", Loc.Translate(device.ProtocolName, true));
        Assert.Equal("Server", Loc.Translate(DeviceFingerprint.KindLabel(DeviceKind.Server), true));
        Assert.Equal("Jump host", Loc.Translate(new ProxyRecord { Kind = ProxyKind.Jump }.KindName, true));
        Assert.Equal("(address not set)", Loc.Translate(new TunnelNode().Endpoint, true));
    }
}
