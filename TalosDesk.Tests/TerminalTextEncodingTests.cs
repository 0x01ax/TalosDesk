using System.Text;
using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端显示编码回归:华为/华三等网络设备 VRP 终端中文输出是 GBK(CP936),
/// 固定按 UTF-8 解码会把每个汉字变成两个 U+FFFD 问号方块。
/// 同时不能误伤正常 UTF-8 中文与跨包多字节边界。
/// </summary>
public class TerminalTextEncodingTests
{
    static TerminalTextEncodingTests()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    [Fact]
    public void GbkAddressSetNamesAreDecodedWithoutReplacementChars()
    {
        var screen = new VtScreen(80, 5);
        var gbk = Encoding.GetEncoding(936);
        screen.Feed(Encoding.ASCII.GetBytes("[QBZX_FW01]display current-configuration | include address-set\r\n"));
        screen.Feed(gbk.GetBytes("ip address-set 内网服务器 type object\r\nip address-set 办公网段 type object\r\n"));

        Assert.Contains("ip address-set 内网服务器 type object", screen.RowText(1));
        Assert.Contains("ip address-set 办公网段 type object", screen.RowText(2));
        Assert.DoesNotContain('\uFFFD', screen.RowText(1));
        Assert.DoesNotContain('\uFFFD', screen.RowText(2));
    }

    [Fact]
    public void GbkBytesSplitAcrossFeedsDecodeWholeCharacters()
    {
        var screen = new VtScreen(80, 5);
        var bytes = Encoding.GetEncoding(936).GetBytes("防火墙安全域");

        // 逐字节喂入:跨包半个汉字必须留在解码器里等下一个字节,不能吐半截替换符。
        foreach (var b in bytes)
            screen.Feed(new[] { b });

        Assert.Equal("防火墙安全域", screen.RowText(0));
    }

    [Fact]
    public void Utf8ChineseWithAnsiColorsAndSplitFeedsRemainIntact()
    {
        var screen = new VtScreen(80, 5);
        var bytes = Encoding.UTF8.GetBytes("\x1b[32m内网网关\x1b[0m ready ┌─┐\r\n");

        for (var i = 0; i < bytes.Length; i += 3)
            screen.Feed(bytes.AsSpan(i, Math.Min(3, bytes.Length - i)));

        Assert.Equal("内网网关 ready ┌─┐", screen.RowText(0));
    }

    [Fact]
    public void ResetAfterGbkRestoresUtf8DecodingForNextSession()
    {
        var screen = new VtScreen(80, 5);
        screen.Feed(Encoding.GetEncoding(936).GetBytes("内网地址池"));
        Assert.Equal("内网地址池", screen.RowText(0));

        screen.Reset();
        screen.Feed(Encoding.UTF8.GetBytes("UTF8 中文正常"));

        Assert.Equal("UTF8 中文正常", screen.RowText(0));
    }
}
