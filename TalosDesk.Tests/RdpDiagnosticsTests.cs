using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// <see cref="RdpDiagnostics"/> 的默认值就是产品行为 ——
/// 这些开关直接改发出去的字节(能力集摆法、CS_NET 通道声明位、FastPath 长度字段),
/// 谁把某个默认值从 false 改成 true,探针阶段的实验就会跟着上生产。
///
/// 这里只读不写:测试进程里改静态开关会污染同批跑的其它用例。
/// </summary>
public class RdpDiagnosticsTests
{
    [Fact]
    public void ProbeSwitchesAreOffByDefault()
    {
        Assert.False(RdpDiagnostics.CliprdrLateCaps);
        Assert.False(RdpDiagnostics.CliprdrSendWildCapsResponse);
        Assert.False(RdpDiagnostics.CliprdrMirrorServerCaps);
        Assert.False(RdpDiagnostics.CliprdrDropPersistent);
        Assert.False(RdpDiagnostics.CliprdrDropEncrypt);
        Assert.False(RdpDiagnostics.CliprdrDropShowProtocol);
        Assert.False(RdpDiagnostics.CliprdrRdpdrOptions);
        Assert.False(RdpDiagnostics.GfxProbe);
        Assert.False(RdpDiagnostics.GfxNoAvc);
    }

    [Fact]
    public void DropEffectStaysOnByDefault()
    {
        // 这一条不是探针遗留,而是既定摆法:报「首选放置效果」里的 COPY,
        // 远端资源管理器才能区分这次粘贴是复制还是移动。
        Assert.True(RdpDiagnostics.ClipOfferDropEffect);
    }

    [Theory]
    [InlineData("375", (ushort)0x0375)]
    [InlineData("0357", (ushort)0x0357)]
    [InlineData("FFFF", (ushort)0xFFFF)]
    [InlineData("0000", (ushort)0)]
    public void InputFlagsOverrideParsesHex(string raw, ushort expected) =>
        Assert.Equal(expected, RdpDiagnostics.ParseInputFlags(raw));

    [Theory]
    [InlineData("")]
    [InlineData("0x0375")]  // HexNumber 不认 0x 前缀
    [InlineData("10000")]   // 超出 ushort
    [InlineData("zz")]
    public void InputFlagsOverrideRejectsGarbage(string? raw) =>
        Assert.Null(RdpDiagnostics.ParseInputFlags(raw));

    [Fact]
    public void InputFlagsOverrideIsNullWhenNotSet() =>
        Assert.Null(RdpDiagnostics.ParseInputFlags(null));

    [Theory]
    [InlineData("excl", true)]
    [InlineData("EXCL", true)]
    [InlineData("Excl", true)]
    [InlineData("incl", false)]
    [InlineData("", false)]
    public void FastPathLengthOnlyHonoursExcl(string? raw, bool expected) =>
        Assert.Equal(expected, RdpDiagnostics.ParseFastPathLength(raw));

    [Fact]
    public void FastPathLengthIsInclusiveWhenNotSet() =>
        Assert.False(RdpDiagnostics.ParseFastPathLength(null));

    [Fact]
    public void LiveSwitchesAreDerivedFromTheEnvironment()
    {
        // 环境变量口径只解析一次并存成静态值,这里确认它确实是环境变量的派生结果 ——
        // 探针设了 TALOS_INPUT_FLAGS / TALOS_FP_LEN 时也能对上。
        Assert.Equal(
            RdpDiagnostics.ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_INPUT_FLAGS")),
            RdpDiagnostics.InputFlagsOverride);
        Assert.Equal(
            RdpDiagnostics.ParseFastPathLength(Environment.GetEnvironmentVariable("TALOS_FP_LEN")),
            RdpDiagnostics.FastPathLengthExcludesHeader);
        Assert.Equal(
            RdpDiagnostics.ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_CS_EARLY_FLAGS")),
            RdpDiagnostics.EarlyCapabilityFlagsOverride);
        Assert.Equal(
            RdpDiagnostics.ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_NO_AVC")),
            RdpDiagnostics.GfxNoAvc);
    }
}
