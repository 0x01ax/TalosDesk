using System.Buffers.Binary;
using System.Text;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// cliprdr 文件剪贴板的报文编解码(MS-RDPECLIP 2.2.5)。
/// 和 RdpChannelTests 一个路子:关键结构按规范逐字节断言,
/// 服务端 rdpclip 只认规范字节,"能读回来"式的对称断言抓不出一起错的编法。
/// </summary>
public class RdpClipFilesTests
{
    // ---- FILEGROUPDESCRIPTORW ----

    [Fact]
    public void FileGroupDescriptorMatchesSpecBytes()
    {
        var fileTime = 133_000_000_000_000_000L;   // 一个固定的 FILETIME
        var items = new[]
        {
            new RdpClipFiles.Descriptor("报告.txt", 0x20, 5 + (4UL << 32), fileTime),  // 大小跨高 32 位
        };

        var bytes = RdpClipFiles.BuildFileGroupDescriptor(items);

        // cItems(4) + 1 × 592
        Assert.Equal(4 + RdpClipFiles.DescriptorLength, bytes.Length);
        Assert.Equal(592, RdpClipFiles.DescriptorLength);
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(bytes));

        var at = 4;
        // dwFlags:FD_ATTRIBUTES(0x04)|FD_WRITESTIME(0x20)|FD_FILESIZE(0x40)|FD_PROGRESSUI(0x4000)
        // = 0x4064 —— 与 Windows rdpclip.exe 真机摆法逐字节一致。
        Assert.Equal(0x4064u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at, 4)));
        // 属性在 +36;clsid(+4)/sizel(+20)/pointl(+28)/创建与访问时间(+40/+48)全 0
        Assert.Equal(0x20u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 36, 4)));
        Assert.All(bytes[(at + 4)..(at + 36)], b => Assert.Equal(0, b));
        Assert.All(bytes[(at + 40)..(at + 56)], b => Assert.Equal(0, b));
        // 大小是「高 32 位在前」:高在 +64、低在 +68
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 64, 4)));
        Assert.Equal(5u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + 68, 4)));
        Assert.Equal(fileTime, BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + 56, 8)));
        // 文件名在 +72:UTF-16LE,占 520 字节
        Assert.Equal("报告.txt", ReadUtf16At(bytes, at + 72, 520));
    }

    [Fact]
    public void FileGroupDescriptorRoundTrips()
    {
        var items = new[]
        {
            new RdpClipFiles.Descriptor("a.bin", 0x80, 0, 0),
            new RdpClipFiles.Descriptor("目录 名", 0x10, 1UL << 40, 132_100_000_000_000_000L),
        };

        var parsed = RdpClipFiles.ParseFileGroupDescriptor(RdpClipFiles.BuildFileGroupDescriptor(items));

        Assert.Equal(items, parsed);
    }

    [Fact]
    public void FileGroupDescriptorRejectsMismatchedLength()
    {
        // cItems 和字节数对不上:宁可整份作废,也不按猜的步长读出乱名字。
        var bytes = RdpClipFiles.BuildFileGroupDescriptor(
            [new RdpClipFiles.Descriptor("x", 0, 1, 0)]);
        var truncated = bytes[..^1];

        Assert.Empty(RdpClipFiles.ParseFileGroupDescriptor(truncated));
        Assert.Empty(RdpClipFiles.ParseFileGroupDescriptor([1, 0, 0, 0, 9, 9]));
    }

    // ---- FILECONTENTS_REQUEST / RESPONSE(0x0008 / 0x0009)----

    [Fact]
    public void FileContentsRangeRequestMatchesSpecBytes()
    {
        var pdu = RdpClipFiles.BuildFileContentsRangeRequest(7, 2, 0x0000_0001_0000_0000UL, 65536);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFileContentsRequest, msg.MsgType);
        Assert.Equal(0u, msg.MsgFlags);
        // 流号(4) + 文件下标(4) + 标志(4) + 偏移低(4) + 偏移高(4) + 要多少(4)
        Assert.Equal(RdpClipFiles.FileContentsRequestLength, msg.Data.Length);
        Assert.Equal(new byte[]
        {
            0x07, 0x00, 0x00, 0x00,      // streamId = 7
            0x02, 0x00, 0x00, 0x00,      // lindex = 2(对号用它,不是流号)
            0x02, 0x00, 0x00, 0x00,      // dwFlags = FILECONTENTS_RANGE
            0x00, 0x00, 0x00, 0x00,      // nPositionLow
            0x01, 0x00, 0x00, 0x00,      // nPositionHigh
            0x00, 0x00, 0x01, 0x00,      // cbRequested = 65536
        }, msg.Data);

        Assert.True(RdpClipFiles.TryReadFileContentsRequest(
            msg.Data, out var streamId, out var index, out var flags, out var position, out var count));
        Assert.Equal(7u, streamId);
        Assert.Equal(2, index);
        Assert.Equal(RdpClipFiles.FileContentsRange, flags);
        Assert.Equal(0x1_0000_0000UL, position);
        Assert.Equal(65536u, count);
    }

    [Fact]
    public void FileContentsSizeRequestAsksForEightBytes()
    {
        var pdu = RdpClipFiles.BuildFileContentsSizeRequest(1, 0);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        // 规范:问大小时偏移必须 0,cbRequested 必须正好 8。
        Assert.Equal(new byte[]
        {
            0x01, 0x00, 0x00, 0x00,      // streamId
            0x00, 0x00, 0x00, 0x00,      // lindex = 0
            0x01, 0x00, 0x00, 0x00,      // dwFlags = FILECONTENTS_SIZE
            0x00, 0x00, 0x00, 0x00,      // nPositionLow = 0
            0x00, 0x00, 0x00, 0x00,      // nPositionHigh = 0
            0x08, 0x00, 0x00, 0x00,      // cbRequested = 8
        }, msg.Data);
    }

    [Fact]
    public void FileContentsResponseIsOnlyStreamIdThenData()
    {
        var payload = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF };
        var pdu = RdpClipFiles.BuildFileContentsResponse(7, payload);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFileContentsResponse, msg.MsgType);
        Assert.Equal(RdpCliprdr.ResponseOk, msg.MsgFlags);
        // 应答里只有流号 + 数据:多写偏移和长度,对端会把它们当成文件开头的内容。
        Assert.Equal(new byte[] { 0x07, 0x00, 0x00, 0x00, 0xDE, 0xAD, 0xBE, 0xEF }, msg.Data);
        Assert.True(RdpClipFiles.TryReadFileContentsResponse(msg.Data, out var streamId, out var back));
        Assert.Equal(7u, streamId);
        Assert.Equal(payload, back);
    }

    [Fact]
    public void FileContentsSizeResponseCarriesSixtyFourBitSize()
    {
        var pdu = RdpClipFiles.BuildFileContentsSizeResponse(5, 0x1_2345_6789UL);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.ResponseOk, msg.MsgFlags);
        Assert.Equal(new byte[] { 0x05, 0x00, 0x00, 0x00, 0x89, 0x67, 0x45, 0x23, 0x01, 0x00, 0x00, 0x00 },
            msg.Data);
    }

    [Fact]
    public void FileContentsFailureCarriesResponseFail()
    {
        var pdu = RdpClipFiles.BuildFileContentsFailure(2);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFileContentsResponse, msg.MsgType);
        Assert.Equal(RdpCliprdr.ResponseFail, msg.MsgFlags);
        // FAIL 也得把流号原样带回去,不然对端没法把这应答对到在途的请求上。
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x00 }, msg.Data);
    }

    // ---- FORMAT_DATA_REQUEST:四字节与带流号的八字节 ----

    [Fact]
    public void FormatDataRequestWithStreamIdIsEightBytes()
    {
        var pdu = RdpCliprdr.BuildFormatDataRequest(0xC002, 5);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFormatDataRequest, msg.MsgType);
        Assert.Equal(8, msg.Data.Length);
        Assert.True(RdpCliprdr.TryReadRequestedFormat(msg.Data, out var formatId, out var streamId));
        Assert.Equal(0xC002u, formatId);
        Assert.Equal(5u, streamId);
    }

    [Fact]
    public void LegacyFormatDataRequestReadsBackWithZeroStream()
    {
        var pdu = RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(4, msg.Data.Length);
        Assert.True(RdpCliprdr.TryReadRequestedFormat(msg.Data, out var formatId, out var streamId));
        Assert.Equal(RdpCliprdr.CfUnicodeText, formatId);
        Assert.Equal(0u, streamId);
    }

    // ---- 格式表里的文件格式条目 ----

    [Fact]
    public void LongNameFormatListCarriesFileFormats()
    {
        var pdu = RdpCliprdr.BuildFormatList(true,
            new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null),
            new RdpCliprdr.Format(RdpClipFiles.IdFileGroupDescriptor, RdpClipFiles.FormatFileGroupDescriptor),
            new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase, RdpClipFiles.FormatFileContents));

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        var formats = RdpCliprdr.ReadFormats(msg.Data, longNames: true);

        Assert.Equal(3, formats.Length);
        Assert.Equal(RdpCliprdr.CfUnicodeText, formats[0].Id);
        Assert.Null(formats[0].Name);
        Assert.Equal("FileGroupDescriptorW", formats[1].Name);
        Assert.Equal("FileContents", formats[2].Name);
    }

    /// <summary>
    /// 「首选放置效果」这条自定义格式必须带**名字**:资源管理器是按名字认它的,
    /// 光有个 id 它不认(真机对照:服务端的格式表里这条就叫 Preferred DropEffect)。
    /// </summary>
    [Fact]
    public void PreferredDropEffectCarriesItsRegisteredName()
    {
        var pdu = RdpCliprdr.BuildFormatList(true,
            new RdpCliprdr.Format(RdpClipFiles.IdFileGroupDescriptor, RdpClipFiles.FormatFileGroupDescriptor),
            new RdpCliprdr.Format(RdpClipFiles.IdPreferredDropEffect, RdpClipFiles.FormatPreferredDropEffect));

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        var formats = RdpCliprdr.ReadFormats(msg.Data, longNames: true);

        Assert.Equal(2, formats.Length);
        Assert.Equal(RdpClipFiles.IdPreferredDropEffect, formats[1].Id);
        Assert.Equal("Preferred DropEffect", formats[1].Name);
    }

    /// <summary>
    /// 这条格式的 id 不能撞上文件那几段:短名模式下每个文件各占一条 FileContents,
    /// id 从 0xC002 连号排下去,撞上了远端就会把「要文件内容」当成「要放置效果」。
    /// </summary>
    [Fact]
    public void PreferredDropEffectIdDoesNotCollideWithFileFormats()
    {
        Assert.True(RdpClipFiles.IdPreferredDropEffect < RdpClipFiles.IdFileGroupDescriptor);
        Assert.True(RdpClipFiles.IdPreferredDropEffect < RdpClipFiles.IdFileContentsBase);
    }

    [Fact]
    public void ShortNameFormatListCarriesPerFileContentsEntries()
    {
        // 短名模式:每条 4+32 定长,FileContents 每个文件一条、id 递增 —— 服务端靠 id 对号。
        var pdu = RdpCliprdr.BuildFormatList(false,
            new RdpCliprdr.Format(RdpClipFiles.IdFileGroupDescriptor, RdpClipFiles.FormatFileGroupDescriptor),
            new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase, RdpClipFiles.FormatFileContents),
            new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase + 1, RdpClipFiles.FormatFileContents));

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        var formats = RdpCliprdr.ReadFormats(msg.Data, longNames: false);

        Assert.Equal(3, formats.Length);
        Assert.Equal(RdpClipFiles.IdFileGroupDescriptor, formats[0].Id);
        Assert.Equal("FileGroupDescriptorW", formats[0].Name);
        Assert.Equal(RdpClipFiles.IdFileContentsBase + 1, formats[2].Id);
        Assert.Equal("FileContents", formats[2].Name);
    }

    [Fact]
    public void DescriptorResponsePduIsFormatDataResponseOk()
    {
        var pdu = RdpClipFiles.BuildFileGroupDescriptorResponse(
            [new RdpClipFiles.Descriptor("x", 0, 1, 0)]);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFormatDataResponse, msg.MsgType);
        Assert.Equal(RdpCliprdr.ResponseOk, msg.MsgFlags);
        Assert.Single(RdpClipFiles.ParseFileGroupDescriptor(msg.Data));
    }

    // ---- 落盘名字的消毒 ----

    [Theory]
    [InlineData("", "file")]
    [InlineData(null, "file")]
    [InlineData("报告.txt", "报告.txt")]
    [InlineData("a:b*c?d", "a_b_c_d")]                       // 盘符样式/通配符都换下划线
    [InlineData("..\\..\\evil", ".._.._evil")]             // 分隔符换掉,中间的字点保留
    [InlineData("trailing...", "trailing")]                  // 尾点会被 Windows 吃掉
    [InlineData("非法\x01字符", "非法_字符")]
    public void SafeFileNameSanitizes(string? raw, string expected)
    {
        Assert.Equal(expected, RdpClipFiles.SafeFileName(raw!));
    }

    [Fact]
    public void SafeFileNameTrimsOverlongNames()
    {
        var longName = new string('x', 300);
        Assert.Equal(180, RdpClipFiles.SafeFileName(longName).Length);
    }

    private static string ReadUtf16At(byte[] bytes, int at, int room)
    {
        var sb = new StringBuilder();
        for (var i = 0; i + 1 < room; i += 2)
        {
            var c = (char)(bytes[at + i] | (bytes[at + i + 1] << 8));
            if (c == '\0')
                break;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
