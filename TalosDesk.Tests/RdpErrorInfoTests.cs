using System;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 服务端断开原因(Set Error Info / Shutdown)与 CredSSP 错误翻译/收尾 TSRequest 解析。
/// 以前这些错误会被读成「TPKT 版本不对:0x30」或「服务端提前关闭了连接」。
/// </summary>
public class RdpErrorInfoTests
{
    // ---- RdpErrorInfo ----

    [Theory]
    [InlineData(0x00000003u, "空闲超时")]
    [InlineData(0x00000005u, "挤下线")]
    [InlineData(0x00000019u, "关机")]
    [InlineData(0x0000001Au, "重启")]
    [InlineData(0x000010EAu, "能力协商失败")]
    [InlineData(0x00001196u, "对端断开连接")]
    public void KnownErrorInfoCodesMapToChinese(uint code, string expected)
    {
        Assert.Contains(expected, RdpErrorInfo.Describe(code));
    }

    [Fact]
    public void UnknownErrorInfoCodeFallsBackToHex()
    {
        Assert.Contains("0x7FFF1234", RdpErrorInfo.Describe(0x7FFF1234));
    }

    // ---- Set Error Info / Shutdown PDU ----

    [Fact]
    public void SetErrorInfoPduCarriesLittleEndianErrorCode()
    {
        var pdu = RdpSharePdus.Wrap(1003, 0x00010001, RdpSharePdus.PduType2SetErrorInfo,
            [0x03, 0x00, 0x00, 0x00]);

        Assert.True(RdpSharePdus.TryReadErrorInfo(pdu, out var code));
        Assert.Equal(0x00000003u, code);
    }

    [Fact]
    public void SetErrorInfoReaderRejectsOtherPdusAndShortPayload()
    {
        var bitmap = RdpSharePdus.Wrap(1003, 0x00010001, RdpSharePdus.PduType2Update, [0x01, 0x02]);
        Assert.False(RdpSharePdus.TryReadErrorInfo(bitmap, out _));

        var shortPdu = RdpSharePdus.Wrap(1003, 0x00010001, RdpSharePdus.PduType2SetErrorInfo, [0x03, 0x00]);
        Assert.False(RdpSharePdus.TryReadErrorInfo(shortPdu, out _));
    }

    [Fact]
    public void ShutdownRequestIsDistinguishedInHeader()
    {
        var pdu = RdpSharePdus.Wrap(1003, 0x00010001, RdpSharePdus.PduType2ShutdownRequest, new byte[4]);

        Assert.True(RdpSharePdus.TryReadHeader(pdu, out var pduType, out _, out var pduType2, out _));
        Assert.Equal(RdpSharePdus.PduTypeData, pduType);
        Assert.Equal(RdpSharePdus.PduType2ShutdownRequest, pduType2);
    }

    // ---- CredSSP 错误映射 ----

    [Theory]
    [InlineData(0xC000006Au, "密码错误")]
    [InlineData(0xC000006Du, "用户名或密码错误")]
    [InlineData(0xC0000072u, "账户已被禁用")]
    [InlineData(0xC0000071u, "密码已过期")]
    [InlineData(0xC0000224u, "要求先修改密码")]
    [InlineData(0xC0000234u, "账户已被锁定")]
    [InlineData(0xC0000193u, "账户已过期")]
    [InlineData(0x8009030Cu, "登录被拒绝")]
    public void CredSspErrorCodesMapToReadableMessages(uint code, string expected)
    {
        Assert.Contains(expected, RdpCredSsp.DescribeError(code));

        var ex = Assert.Throws<RdpException>(() =>
            RdpCredSsp.EnsureSuccess(new TsRequest { ErrorCode = unchecked((int)code) }, "测试"));
        Assert.Contains(expected, ex.Message);
        Assert.DoesNotContain("提前关闭", ex.Message);
    }

    [Fact]
    public void UnknownCredSspErrorCodeStillShowsHex()
    {
        var ex = Assert.Throws<RdpException>(() =>
            RdpCredSsp.EnsureSuccess(new TsRequest { ErrorCode = unchecked((int)0x80090399) }, "测试"));

        Assert.Contains("0x80090399", ex.Message);
    }

    [Fact]
    public void SuccessfulCredSspRequestDoesNotThrow()
    {
        RdpCredSsp.EnsureSuccess(new TsRequest { ErrorCode = 0 }, "测试");
    }

    // ---- TSRequest 收尾解析 ----

    [Fact]
    public void ParseTsRequestReadsErrorCodeFromDer()
    {
        // SEQUENCE { [0] version=6, [4] errorCode=0xC000006D }
        var body = Der.Concat(
            Der.Context(0, Der.Integer(6)),
            Der.Context(4, Der.Integer(unchecked((int)0xC000006D))));

        var request = RdpCredSsp.ParseTsRequest(0x30, body);

        Assert.Equal(6, request.Version);
        Assert.Equal(unchecked((int)0xC000006D), request.ErrorCode);
    }

    [Fact]
    public void ParseTsRequestAcceptsUnsignedStyleStatusWithLeadingZero()
    {
        // 服务端把 NTSTATUS 当无符号数编码时会多补一个 0x00(5 字节:00 C0 00 00 6D)
        var body = Der.Concat(
            Der.Context(0, Der.Integer(6)),
            Der.Context(4, new byte[] { 0x02, 0x05, 0x00, 0xC0, 0x00, 0x00, 0x6D }));

        var request = RdpCredSsp.ParseTsRequest(0x30, body);

        Assert.Equal(unchecked((int)0xC000006D), request.ErrorCode);
    }

    [Fact]
    public void HandleServerFinalSwallowsSuccessAndReturnsErrorOnFailure()
    {
        var success = Der.Sequence(Der.Context(0, Der.Integer(6)), Der.Context(4, Der.Integer(0)));
        Assert.Null(RdpCredSsp.HandleServerFinal(new MemoryStream(success), _ => { }));

        var failure = Der.Sequence(
            Der.Context(0, Der.Integer(6)),
            Der.Context(4, Der.Integer(unchecked((int)0xC000006A))));
        var error = RdpCredSsp.HandleServerFinal(new MemoryStream(failure), _ => { });

        Assert.NotNull(error);
        var rdpError = Assert.IsType<RdpException>(error);
        Assert.Contains("NLA 身份验证失败", rdpError.Message);
        Assert.Contains("密码错误", rdpError.Message);
        Assert.DoesNotContain("提前关闭", rdpError.Message);
    }

    [Fact]
    public void ReadTpktSwallowsSuccessfulNlaFinalBeforeNextTpkt()
    {
        // NLA 成功后服务端先回 TSRequest(errorCode=0),再回真正的 TPKT(MCS Connect Response)
        var final = Der.Sequence(Der.Context(0, Der.Integer(6)), Der.Context(4, Der.Integer(0)));
        var tpkt = new byte[] { 0x03, 0x00, 0x00, 0x0B, 0x02, 0xF0, 0x80, 0xAA, 0xBB, 0xCC, 0xDD };
        var stream = new MemoryStream(Der.Concat(final, tpkt));

        var packet = RdpConnection.ReadTpkt(stream, null, s => RdpCredSsp.HandleServerFinal(s, _ => { }));

        Assert.Equal(tpkt, packet);
    }

    [Fact]
    public void ReadTpktSurfacesNlaFailureInsteadOfTpktVersionError()
    {
        var failure = Der.Sequence(
            Der.Context(0, Der.Integer(6)),
            Der.Context(4, Der.Integer(unchecked((int)0xC000006A))));
        var stream = new MemoryStream(failure);

        var ex = Assert.Throws<RdpException>(() =>
        {
            RdpConnection.ReadTpkt(stream, null, s => RdpCredSsp.HandleServerFinal(s, _ => { }));
        });

        Assert.Contains("密码错误", ex.Message);
        Assert.DoesNotContain("TPKT 版本不对", ex.Message);
    }
}
