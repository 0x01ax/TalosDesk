using System.IO;
using System.Text;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 静态虚拟通道的分块/重组 + cliprdr 剪贴板报文。
/// 和 SshWireTests 一个路子:断言写成逐字节相等,不写「能读回来」——
/// 对称的错编法这种断言是盲的,而服务端只认规范字节。
/// </summary>
public class RdpChannelTests
{
    // ---- CHANNEL_PDU_HEADER 拆片 ----

    [Fact]
    public void ShortDataIsOneChunkWithFirstAndLast()
    {
        var chunks = RdpChannelChunker.Split([0xAA, 0xBB], 1600);

        Assert.Single(chunks);
        // 总长 2 + 标志 FIRST|LAST,然后才是数据
        Assert.Equal(new byte[] { 0x02, 0, 0, 0, 0x03, 0, 0, 0, 0xAA, 0xBB }, chunks[0]);
    }

    [Fact]
    public void EveryChunkHeaderCarriesTheTotalLength()
    {
        var payload = new byte[2100];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i % 251);

        var chunks = RdpChannelChunker.Split(payload, 1000);

        Assert.Equal(3, chunks.Count);
        foreach (var chunk in chunks)
            Assert.Equal((uint)payload.Length, (uint)(chunk[0] | (chunk[1] << 8) | (chunk[2] << 16) | (chunk[3] << 24)));

        // 标志:首片 0x1、中间 0x0、末片 0x2。填错服务端会一直等不到 LAST。
        Assert.Equal(RdpChannelChunker.FlagFirst, ReadFlags(chunks[0]));
        Assert.Equal(0u, ReadFlags(chunks[1]));
        Assert.Equal(RdpChannelChunker.FlagLast, ReadFlags(chunks[2]));

        // 每片实际带的字节数:1000 + 1000 + 100 = 2100
        Assert.Equal(1000, chunks[0].Length - RdpChannelChunker.HeaderLength);
        Assert.Equal(1000, chunks[1].Length - RdpChannelChunker.HeaderLength);
        Assert.Equal(100, chunks[2].Length - RdpChannelChunker.HeaderLength);
    }

    [Fact]
    public void EmptyDataStillGoesOutAsOneChunk()
    {
        // 剪贴板里「格式表应答」这类报文本来就是零长载荷。一条都不发的话,
        // 对端等不到任何一片,状态机原地卡死。
        var chunks = RdpChannelChunker.Split([], 1600);

        Assert.Single(chunks);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0x03, 0, 0, 0 }, chunks[0]);
    }

    [Fact]
    public void MissingChunkSizeFallsBackToSpecDefault()
    {
        // chunkSize 是不可用的坏值(0)时按默认 1600 走:1600 字节正好一片,1601 就得两片。
        Assert.Equal(1, RdpChannelChunker.Split(new byte[1600], 0).Count);
        Assert.Equal(2, RdpChannelChunker.Split(new byte[1601], 0).Count);
    }

    // ---- 收侧重组 ----

    [Fact]
    public void AssemblerGluesChunksBackIntoOneFrame()
    {
        var payload = new byte[2100];
        new Random(7).NextBytes(payload);

        var assembler = new RdpChannelChunker.Assembler();
        var chunks = RdpChannelChunker.Split(payload, 1000);

        Assert.False(assembler.Push(chunks[0], out _));
        Assert.Equal(1000, assembler.Buffered);
        Assert.False(assembler.Push(chunks[1], out _));
        Assert.True(assembler.Push(chunks[2], out var complete));

        Assert.Equal(payload, complete);
        Assert.Equal(0, assembler.Buffered);
    }

    [Fact]
    public void AssemblerRestartsOnANewFirstChunk()
    {
        var assembler = new RdpChannelChunker.Assembler();

        // 上一轮丢了末片(服务端被打断),攒着的东西不能和下一轮拼在一起。
        var started = RdpChannelChunker.Split(new byte[2000], 1000)[0];    // 只有 FIRST,没到 LAST
        Assert.False(assembler.Push(started, out _));
        Assert.Equal(1000, assembler.Buffered);

        var second = new byte[] { 1, 2, 3 };
        Assert.True(assembler.Push(RdpChannelChunker.Wrap(second), out var complete));
        Assert.Equal(second, complete);
    }

    [Fact]
    public void AssemblerIgnoresFramesShorterThanTheHeader()
    {
        var assembler = new RdpChannelChunker.Assembler();

        Assert.False(assembler.Push([1, 2, 3], out _));
        Assert.Equal(0, assembler.Buffered);
    }

    [Fact]
    public void WrapMatchesSplitForASingleChunk()
    {
        byte[] payload = [0x10, 0x11, 0x12];

        Assert.Equal(RdpChannelChunker.Split(payload, 1600)[0], RdpChannelChunker.Wrap(payload));
    }

    [Fact]
    public void ShowProtocolAddsTheBitToEveryChunk()
    {
        // 真 mstsc 的 cliprdr 帧 flags 是 0x13(FIRST|LAST|SHOW_PROTOCOL),因为它在 CS_NET 里
        // 声明了 CHANNEL_OPTION_SHOW_PROTOCOL。我们声明了却只发 0x03,服务端的 rdpclip 就把
        // 8 字节通道头当正文读、整条丢掉 —— 2026-11 真机对出来的根因。
        var chunks = RdpChannelChunker.Split([0xAA, 0xBB], 1600, showProtocol: true);
        Assert.Equal(new byte[] { 0x02, 0, 0, 0, 0x13, 0, 0, 0, 0xAA, 0xBB }, chunks[0]);

        // 拆片时每一片都得带这一位:首片 0x11、中间 0x10、末片 0x12。
        var split = RdpChannelChunker.Split(new byte[2100], 1000, showProtocol: true);
        Assert.Equal(0x11u, ReadFlags(split[0]));
        Assert.Equal(0x10u, ReadFlags(split[1]));
        Assert.Equal(0x12u, ReadFlags(split[2]));

        // 零长载荷(FORMAT_LIST_RESPONSE 那种)也带。
        Assert.Equal(0x13u, ReadFlags(RdpChannelChunker.Split([], 1600, showProtocol: true)[0]));

        // Wrap 与 Split 走同一条路。
        Assert.Equal(RdpChannelChunker.Split([0x10, 0x11], 1600, showProtocol: true)[0],
            RdpChannelChunker.Wrap([0x10, 0x11], showProtocol: true));
    }

    [Fact]
    public void ChannelDeclarationsMatchWhatMstscSends()
    {
        // 四个值照真 mstsc 的 CS_NET 抄;只有 cliprdr 含 SHOW_PROTOCOL(0x00200000)。
        Assert.Equal(0x80800000u, RdpMcs.DeclaredChannelOptions(RdpMcs.RdpdrChannelName));
        Assert.Equal(0xC0A00000u, RdpMcs.DeclaredChannelOptions(RdpMcs.CliprdrChannelName));
        Assert.Equal(0xC0000000u, RdpMcs.DeclaredChannelOptions("rdpsnd"));
        Assert.Equal(0xC0800000u, RdpMcs.DeclaredChannelOptions(RdpMcs.DrdynvcChannelName));

        // 声明与帧必须一致:声明里没这一位的通道,发出去的帧也不能有,反之亦然。
        foreach (var (name, _) in RdpMcs.StaticChannels)
        {
            var declared = (RdpMcs.DeclaredChannelOptions(name) & RdpMcs.ChannelOptionShowProtocol) != 0;
            Assert.Equal(name == RdpMcs.CliprdrChannelName, declared);
        }
    }

    // ---- cliprdr 报文 ----

    [Fact]
    public void CapabilitiesAnnounceShortNamesByDefault()
    {
        var pdu = RdpCliprdr.BuildCapabilities();

        Assert.Equal(new byte[]
        {
            // CLIPRDR_HEADER:msgType=CB_CLIP_CAPS(0x0007) msgFlags=0 dataLen=16
            // 0x0001 是服务端发下来的 MONITOR_READY,本端把它当能力集发出去,
            // 服务端的 rdpclip 会当成坏报文 —— 真机上就是这一条把整路剪贴板堵死的。
            0x07, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00,
            // cCapabilitiesSets=1 pad1=0
            0x01, 0x00, 0x00, 0x00,
            // 通用能力集:type=0x0001 length=12 version=1 generalFlags=0(不用长名)
            0x01, 0x00, 0x0C, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
        }, pdu);

        var caps = RdpCliprdr.ReadCapabilities(pdu[8..]);
        Assert.Equal(RdpCliprdr.CapsVersion1, caps.Version);
        Assert.Equal(0u, caps.GeneralFlags);
    }

    [Fact]
    public void CapabilitiesWithLongNamesRaiseVersionAndFlag()
    {
        // 开了长格式名,version 必须是 2,generalFlags 里那一位必须置上 —— 两位是一对,
        // 只改一位就成了「说自己长名、其实按短名发」的自相矛盾。
        // generalFlags 同时必须带文件剪贴板的 0x04|0x08:不报这两位,服务端连
        // FileGroupDescriptorW 都不会放进远端格式表,远端复制文件本机永远收不到。
        var pdu = RdpCliprdr.BuildCapabilities(longNames: true);

        Assert.Equal(new byte[]
        {
            0x07, 0x00, 0x00, 0x00, 0x10, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x00, 0x00,
            0x01, 0x00, 0x0C, 0x00, 0x02, 0x00, 0x00, 0x00, 0x0E, 0x00, 0x00, 0x00,
        }, pdu);

        var caps = RdpCliprdr.ReadCapabilities(pdu[8..]);
        Assert.Equal(RdpCliprdr.CapsVersionLongNames, caps.Version);
        Assert.Equal(
            RdpCliprdr.CapUseLongFormatNames | RdpCliprdr.CapStreamFileClip |
            RdpCliprdr.CapFileClipNoFilePaths,
            caps.GeneralFlags);
    }

    [Fact]
    public void TempDirectoryIsTheSpecFixed520ByteBlock()
    {
        // 规范 2.2.2.2.3.1 的 wszTempDir 是「520-byte block」,没用的位子补 NUL,
        // 所以 DataLength 恒为 520 —— mstsc/FreeRDP 都这么发。上一轮改成精确长度是改错了。
        var pdu = RdpCliprdr.BuildTempDirectory(@"C:\Temp\");

        Assert.Equal(0x0006, pdu[0] | (pdu[1] << 8));                      // CB_TEMP_DIRECTORY
        Assert.Equal(520, pdu[4] | (pdu[5] << 8) | (pdu[6] << 16) | (pdu[7] << 24));
        Assert.Equal(8 + 520, pdu.Length);                                 // 8 字节头 + 定长块
        Assert.Equal(@"C:\Temp\", Encoding.Unicode.GetString(pdu[8..]).TrimEnd('\0'));
        Assert.True(pdu[(8 + 16)..].All(b => b == 0));                     // 路径之后全是补位 NUL

        // 变长那份只留给 A/B 打靶,默认不能再发它。
        Assert.Equal(8 + 18, RdpCliprdr.BuildTempDirectory(@"C:\Temp\", padded: false).Length);
    }

    [Fact]
    public void RealWindowsServerCapabilitiesAreParsedAsTheyCome()
    {
        // 真机(Windows Server 2019)原样抓下来的一份:个数打头 + 12 字节通用能力集,
        // 里面是 version=2、generalFlags=0x3E(长名 + 文件剪贴板 + 无路径 + 可锁定)。
        // 以前把 version 当 generalFlags、把 generalFlags 当 lockPeriod,才写出「镜像」那种歪打正着的字节。
        byte[] wire =
        [
            0x01, 0x00, 0x00, 0x00, 0x01, 0x00, 0x0C, 0x00,
            0x02, 0x00, 0x00, 0x00, 0x3E, 0x00, 0x00, 0x00,
        ];

        var caps = RdpCliprdr.ReadCapabilities(wire);
        Assert.Equal(2u, caps.Version);
        Assert.Equal(0x3Eu, caps.GeneralFlags);
        Assert.True((caps.GeneralFlags & RdpCliprdr.CapUseLongFormatNames) != 0);
    }

    [Fact]
    public void FormatListAnnouncesUnicodeTextInAFixedNameSlot()
    {
        var pdu = RdpCliprdr.BuildFormatList(false, new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null));

        // 短格式名的摆法(MS-RDPECLIP 2.2.5.1.2.1):正文**没有条数字段**,就是
        // 每条 [id(4) + 名字(定长 32)] 紧挨着排到 dataLen 用完。
        // 曾经在开头缀过一个 count(4),2026-11 拿真 mstsc 经代理的报文对出来没有这个字段 ——
        // 多那 4 字节会让 rdpclip 把第一条的 id(0xD)读成「共 13 条」,整张表错位,两个方向全哑。
        Assert.Equal(new byte[]
        {
            0x02, 0x00, 0x00, 0x00, 0x24, 0x00, 0x00, 0x00,       // 类型 2、msgFlags 0、正文 36 字节
            0x0D, 0x00, 0x00, 0x00,                               // CF_UNICODETEXT
        }, pdu[..12]);
        Assert.Equal(8 + 36, pdu.Length);
        Assert.True(pdu[12..].All(b => b == 0));                    // 标准格式没有名字,整槽 0

        var read = RdpCliprdr.ReadFormats(pdu[8..]);
        Assert.Single(read);
        Assert.Equal(RdpCliprdr.CfUnicodeText, read[0].Id);
        Assert.True(RdpCliprdr.WantsText(read));
    }

    [Fact]
    public void FormatListWithLongNamesCarriesUnicodeNames()
    {
        var pdu = RdpCliprdr.BuildFormatList(true,
            new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null),
            new RdpCliprdr.Format(0xC001, "HTML Format"));

        // 长名摆法:若干[id(4) + UTF-16 名 + NUL] 连排,名字长度随内容变:
        // [13 + 结尾 NUL 2 字节] + [C001 + "HTML Format"+NUL 24 字节] = 34,没有条数字段。
        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFormatList, msg.MsgType);
        Assert.Equal(0u, msg.MsgFlags);   // msgFlags 只能是 0 或 CB_ASCII_NAMES;0x2 在这里是 CB_RESPONSE_FAIL
        Assert.Equal(6 + 4 + 24, msg.Data.Length);

        var read = RdpCliprdr.ReadFormats(msg.Data);
        Assert.Equal(2, read.Length);
        Assert.Null(read[0].Name);                                // CF_UNICODETEXT 只带一个 NUL
        Assert.Equal("HTML Format", read[1].Name);
    }

    [Fact]
    public void EmptyFormatListHasZeroLengthBody()
    {
        // 初始化第 5 步(收到 CB_MONITOR_READY 之后)必须把本机格式表发出去,本机没文本
        // 也得发 —— 空表就是 dataLen 0、正文一个字节都没有(没有条数字段可填)。
        var pdu = RdpCliprdr.BuildFormatList(true);

        Assert.True(RdpCliprdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpCliprdr.MsgFormatList, msg.MsgType);
        Assert.Equal(0u, msg.MsgFlags);
        Assert.Empty(msg.Data);

        var read = RdpCliprdr.ReadFormats(msg.Data);
        Assert.Empty(read);
        // 注意 WantsText 把空表当作"按文本去要" —— 那是收方向的兜底(读不出服务端报了
        // 哪些格式时宁可试一次文本)。发方向的空表意思是"本机没东西",两回事。
    }

    [Fact]
    public void FormatDataRequestCarriesOneFormatId()
    {
        var pdu = RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText);

        Assert.Equal(new byte[]
        {
            0x04, 0x00, 0x00, 0x00, 0x04, 0x00, 0x00, 0x00,
            0x0D, 0x00, 0x00, 0x00,
        }, pdu);

        Assert.True(RdpCliprdr.TryRead(pdu, out var read));
        Assert.True(RdpCliprdr.TryReadRequestedFormat(read.Data, out var id));
        Assert.Equal(RdpCliprdr.CfUnicodeText, id);
    }

    [Fact]
    public void FormatDataResponseIsTheDataItselfWithNothingInFront()
    {
        // 2.2.2.5:内容段前面不接格式 id、也不接长度。多包 8 字节,远端粘出来就是乱码头。
        var pdu = RdpCliprdr.BuildFormatDataResponse(RdpCliprdr.EncodeUnicodeText("ab"));

        Assert.Equal(new byte[]
        {
            0x05, 0x00, 0x01, 0x00, 0x06, 0x00, 0x00, 0x00,       // CB_RESPONSE_OK,6 字节
            0x61, 0x00, 0x62, 0x00, 0x00, 0x00,                   // "ab" + 结尾 NUL
        }, pdu);

        Assert.True(RdpCliprdr.TryRead(pdu, out var read));
        Assert.Equal(RdpCliprdr.MsgFormatDataResponse, read.MsgType);
        Assert.Equal(RdpCliprdr.ResponseOk, read.MsgFlags);
        Assert.Equal("ab", RdpCliprdr.DecodeUnicodeText(read.Data));
    }

    [Fact]
    public void FailureResponseTellsThePeerThereIsNothingToTake()
    {
        var pdu = RdpCliprdr.BuildFormatDataFailure();

        Assert.Equal(new byte[] { 0x05, 0x00, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00 }, pdu);
        Assert.True(RdpCliprdr.TryRead(pdu, out var read));
        Assert.Equal(RdpCliprdr.ResponseFail, read.MsgFlags);
        Assert.Empty(read.Data);
    }

    [Fact]
    public void UnicodeTextRoundTripsAcrossTheTrailingNull()
    {
        const string text = "第一行\n第二行 tail";

        var bytes = RdpCliprdr.EncodeUnicodeText(text);
        Assert.Equal((text.Length + 1) * 2, bytes.Length);          // 多出来的正是结尾 NUL
        Assert.Equal(text, RdpCliprdr.DecodeUnicodeText(bytes));
        Assert.Equal("", RdpCliprdr.DecodeUnicodeText([]));
    }

    [Fact]
    public void FormatListReadsBothDelayedRenderingAndNames()
    {
        // 延迟渲染:服务端只说「有东西」,格式表是空的 —— 这时按文本去要就行。
        var delayed = RdpCliprdr.BuildFormatList();
        Assert.True(RdpCliprdr.TryRead(delayed, out var delayedPdu));
        Assert.Empty(RdpCliprdr.ReadFormats(delayedPdu.Data));
        Assert.True(RdpCliprdr.WantsText(RdpCliprdr.ReadFormats(delayedPdu.Data)));

        // 自定义格式(id ≥ 0xC000)才带名字:短名摆法里是 32 字节槽位的一段 ASCII。
        var withName = RdpCliprdr.BuildFormatList(false,
            new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null),
            new RdpCliprdr.Format(0xC001, "HTML Format"));
        Assert.True(RdpCliprdr.TryRead(withName, out var namePdu));
        var formats = RdpCliprdr.ReadFormats(namePdu.Data);
        Assert.Equal(2, formats.Length);
        Assert.Equal(RdpCliprdr.CfUnicodeText, formats[0].Id);
        Assert.Null(formats[0].Name);
        Assert.Equal("HTML Format", formats[1].Name);
        Assert.True(RdpCliprdr.WantsText(formats));
    }

    [Fact]
    public void ReaderParsesRawShortNameArraysWithoutCountPrefix()
    {
        // 对端发来的短名表:就是 36 字节一条的定长数组紧挨着,没有条数字段。
        // 读侧从第 0 字节起就是第一条的 id —— 以前拿 count 起步,把真 id 当条数,全表错位。
        var raw = new RdpWriter()
            .UInt32(RdpCliprdr.CfUnicodeText).Raw(new byte[32])
            .UInt32(0xC003).Raw(AsciiSlot("Data Object"))
            .ToArray();

        var formats = RdpCliprdr.ReadFormats(raw);
        Assert.Equal(2, formats.Length);
        Assert.Equal(0xC003u, formats[1].Id);
        Assert.Equal("Data Object", formats[1].Name);
    }

    private static byte[] AsciiSlot(string name)
    {
        var slot = new byte[32];
        Encoding.ASCII.GetBytes(name, 0, name.Length, slot, 0);
        return slot;
    }

    [Fact]
    public void ReaderRejectsFramesShorterThanDeclared()
    {
        // dataLen 说 100 字节,实际只到 12 —— 这种要么是被截断要么是长度写歪了,不能硬解。
        var broken = new byte[] { 0x02, 0x00, 0x00, 0x00, 64, 0, 0, 0, 1, 0, 0, 0 };

        Assert.False(RdpCliprdr.TryRead(broken, out _));
        Assert.False(RdpCliprdr.TryRead([0x01, 0x00], out _));
    }

    [Fact]
    public void FormatListResponseHasAnEmptyBody()
    {
        // 这一条没有 body,但必须表个态:CB_RESPONSE_OK。发 0 等于说「没处理成」,
        // 对端就不来取内容了。
        var pdu = RdpCliprdr.BuildFormatListResponse();

        Assert.Equal(new byte[] { 0x03, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00 }, pdu);
        Assert.True(RdpCliprdr.TryRead(pdu, out var read));
        Assert.Equal(RdpCliprdr.ResponseOk, read.MsgFlags);
        Assert.Empty(read.Data);
    }

    // ---- SC_NET 的分块上限 ----

    [Fact]
    public void ChunkSizeIsReadAfterAnEvenChannelList()
    {
        var info = RdpMcs.ParseConnectResponse(
            ConnectResponse(io: 1003, channels: [1004, 1005, 1006, 1007], chunkSize: 4227));

        Assert.Equal(4227u, info.ChannelChunkSize);
        Assert.Equal(new ushort[] { 1004, 1005, 1006, 1007 }, info.VirtualChannels);
    }

    [Fact]
    public void OddChannelListSkipsTheTwoPaddingBytes()
    {
        // 个数为奇数时通道号后面多 2 字节 PADDING。把它当长度读会得 0,
        // 分片尺寸就全错了 —— 这一条钉的就是那个坑。
        var info = RdpMcs.ParseConnectResponse(
            ConnectResponse(io: 1003, channels: [1004, 1005, 1006], chunkSize: 4096));

        Assert.Equal(4096u, info.ChannelChunkSize);
        Assert.Equal(3, info.VirtualChannels.Length);
    }

    [Fact]
    public void AbsentChunkSizeDefaultsToSixteenHundred()
    {
        // 服务端没写到分块长度那一步(老服务端的 Connect Response 更短),按规范默认走。
        var info = RdpMcs.ParseConnectResponse(TruncatedConnectResponse([1004, 1005]));

        Assert.Equal(RdpChannelChunker.DefaultChunkSize, info.ChannelChunkSize);
        Assert.Equal(2, info.VirtualChannels.Length);
    }

    private static uint ReadFlags(byte[] chunk) =>
        (uint)(chunk[4] | (chunk[5] << 8) | (chunk[6] << 16) | (chunk[7] << 24));

    /// <summary>拼一份 MCS Connect Response,SC_NET 里带上给定的通道号与分块上限。</summary>
    private static byte[] ConnectResponse(ushort io, ushort[] channels, uint chunkSize)
    {
        var data = new RdpWriter().UInt16(io).UInt16(channels.Length);
        foreach (var channel in channels)
            data.UInt16(channel);
        if ((channels.Length & 1) == 1)
            data.UInt16(0);                                     // PADDING
        data.UInt32(chunkSize);
        var scNetBody = data.ToArray();

        // SC_NET:key 0x0C03(小端就是 03 0C)+ 长度(含自身 4 字节头)+ 内容。
        var scNet = new RdpWriter()
            .UInt16(0x0C03)
            .UInt16(scNetBody.Length + 4)
            .Raw(scNetBody)
            .ToArray();

        // GCC Connect-Response 头:只要不含 03 0C,解析器扫到 SC_NET 就行。
        var userData = new RdpWriter().Raw([0x00, 0x09, 0x00, 0x00, 0x00, 0x00]).Raw(scNet).ToArray();

        var domain = new RdpWriter();
        for (var field = 0; field < 8; field++)
            domain.Byte(0x02).Byte(0x01).Byte(field == 6 ? 0x40 : 0x01);   // 第 7 个是 maxMCSPDUsize
        var domainBytes = domain.ToArray();

        var content = new RdpWriter()
            .Byte(0x0A).Byte(0x01).Byte(0x00)                  // result(ENUMERATED,真服务端就是这么编的)
            .Byte(0x02).Byte(0x01).Byte(0x00)                  // calledConnectId
            .Byte(0x30).Byte(domainBytes.Length)
            .Raw(domainBytes)
            .Byte(0x04).Byte(userData.Length)
            .Raw(userData)
            .ToArray();

        return new RdpWriter()
            .Byte(0x03).Byte(0x00).UInt16Big(4 + 3 + 2 + 1 + content.Length)
            .Byte(0x02).Byte(0xF0).Byte(0x80)
            .Byte(0x7F).Byte(0x66).Byte(content.Length)
            .Raw(content)
            .ToArray();
    }

    /// <summary>同上,但 SC_NET 在通道号之后就断了 —— 没有 channelChunkSize 字段。</summary>
    private static byte[] TruncatedConnectResponse(ushort[] channels)
    {
        var full = ConnectResponse(1003, channels, 1600);

        // 尾部砍掉 chunkSize 那 4 字节(SC_NET 的 dataLen 也随之对不上,解析器按边界收着读)。
        return full[..(full.Length - 4)];
    }

    // ---- rdpdr(MS-RDPEFS)握手报文 ----

    [Fact]
    public void RdpdrPduSplitsFourByteHeaderFromBody()
    {
        // 现行 2.0 头部只有 Type(2) + Id(2),没有长度字段(长度由 MCS 分片头带)。
        var pdu = new byte[] { 0x72, 0x44, 0x6E, 0x49, 0x01, 0x00, 0x0C, 0x00, 0xAA, 0xBB, 0xCC, 0xDD };
        Assert.True(RdpRdpdr.TryRead(pdu, out var msg));
        Assert.Equal(RdpRdpdr.TypeCore, msg.Type);
        Assert.Equal(RdpRdpdr.PktServerAnnounce, msg.Id);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x0C, 0x00, 0xAA, 0xBB, 0xCC, 0xDD }, msg.Data);
    }

    [Fact]
    public void RdpdrAnnounceReplyEchoesServerClientIdBack()
    {
        var pdu = RdpRdpdr.BuildAnnounceReply(serverMajor: 1, serverMinor: 0x000D, clientId: 0x11223344);

        // Type + Id + major(2) + minor(2) + clientid(4) = 12 字节。
        Assert.Equal(new byte[]
        {
            0x72, 0x44, 0x43, 0x43,       // RDPDR_CTYP_CORE / PAKID_CORE_CLIENTID_CONFIRM
            0x01, 0x00,                   // protocolMajorVersion = 1
            0x0C, 0x00,                   // protocolMinorVersion:封顶 0x000C,不越服务端那档
            0x44, 0x33, 0x22, 0x11,       // clientid 原样回填(小端)
        }, pdu);
    }

    [Fact]
    public void RdpdrNameRequestIsUtf16WithTrailingNull()
    {
        var pdu = RdpRdpdr.BuildNameRequest("PC");

        // UTF-16LE "PC\0" = 50 00 43 00 00 00,共 6 字节;cbComputerName 含结尾 NUL。
        Assert.Equal(new byte[]
        {
            0x72, 0x44, 0x4E, 0x43,       // CORE / PAKID_CORE_CLIENT_NAME
            0x01, 0x00, 0x00, 0x00,       // unicodeFlag = 1
            0x00, 0x00, 0x00, 0x00,       // codePage = 0
            0x06, 0x00, 0x00, 0x00,       // cbComputerName = 6
            0x50, 0x00, 0x43, 0x00, 0x00, 0x00,   // "PC\0"
        }, pdu);
    }

    [Fact]
    public void RdpdrCapabilityResponseMirrorsServerGeneral()
    {
        var server = new RdpRdpdr.General(
            Major: 1, Minor: 0x000C, IoCode1: 0x0000FFFF, IoCode2: 0,
            ExtendedPdu: 0x00000007, ExtraFlags1: 1, Version: 2);

        var pdu = RdpRdpdr.BuildCapabilityResponse(server);

        // 头(4) + 条数与补齐(4) + 能力集头(8) + 通用正文(36) = 52。
        Assert.Equal(52, pdu.Length);
        Assert.Equal(new byte[]
        {
            0x72, 0x44, 0x50, 0x43,       // CORE / PAKID_CORE_CLIENT_CAPABILITY
            0x01, 0x00, 0x00, 0x00,       // numberCapabilities = 1 + pad
            0x01, 0x00, 0x2C, 0x00,       // CAP_GENERAL_TYPE,长度 8 + 36 = 44(0x2C)
            0x02, 0x00, 0x00, 0x00,       // 通用能力集版本 2(带 specialTypeDeviceCap)
        }, pdu[..16]);

        // osType/osVersion 都 0;major=1;minor 镜像服务端;ioCode1 镜像。
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, pdu[16..20]);   // osType
        Assert.Equal(new byte[] { 0x00, 0x00, 0x00, 0x00 }, pdu[20..24]);   // osVersion
        Assert.Equal(new byte[] { 0x01, 0x00 }, pdu[24..26]);               // major
        Assert.Equal(new byte[] { 0x0C, 0x00 }, pdu[26..28]);               // minor
        Assert.Equal(new byte[] { 0xFF, 0xFF, 0x00, 0x00 }, pdu[28..32]);   // ioCode1

        // extendedPDU 只报"总是置位"那一位(0x2),不承诺服务端发后加报文。
        Assert.Equal(new byte[] { 0x02, 0x00, 0x00, 0x00 }, pdu[36..40]);
    }

    [Fact]
    public void RdpdrCapabilityResponseDropsSpecialFieldForVersionOne()
    {
        var server = new RdpRdpdr.General(
            Major: 1, Minor: 0x000A, IoCode1: 0, IoCode2: 0,
            ExtendedPdu: 0, ExtraFlags1: 0, Version: 1);

        var pdu = RdpRdpdr.BuildCapabilityResponse(server);

        // 版本 1 没有 specialTypeDeviceCap 那 4 字节:正文 32,能力集长度 8 + 32 = 40(0x28)。
        Assert.Equal(48, pdu.Length);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x28, 0x00 }, pdu[8..12]);
        Assert.Equal(new byte[] { 0x01, 0x00, 0x00, 0x00 }, pdu[12..16]);
        Assert.Equal(new byte[] { 0x0A, 0x00 }, pdu[26..28]);   // minor = 服务端那档 0x000A
    }

    [Fact]
    public void RdpdrReadGeneralPicksServerFieldsOutOfBody()
    {
        // 手搓一条版本 2 的通用能力集正文(36 字节),放在能力集头之后。
        var body = new byte[36];
        body[8] = 0x01;                            // major
        body[10] = 0x0C;                            // minor
        body[12] = 0x0F; body[13] = 0x00; body[14] = 0x00; body[15] = 0x00;  // ioCode1 = 0x0F
        body[20] = 0x07;                            // extendedPDU = 0x07
        var cap = new RdpRdpdr.Capability(RdpRdpdr.CapGeneral, (ushort)(8 + 36), 2, body);

        Assert.True(RdpRdpdr.TryReadGeneral(cap, out var g));
        Assert.Equal((ushort)1, g.Major);
        Assert.Equal((ushort)0x000C, g.Minor);
        Assert.Equal(0x0000000Fu, g.IoCode1);
        Assert.Equal(0x00000007u, g.ExtendedPdu);
        Assert.Equal(2u, g.Version);
    }

    [Fact]
    public void RdpdrReadCapabilitiesWalksEverySetByItsOwnLength()
    {
        // 两条能力集:通用(版本 2,头 8 + 正文 36 = 长度 44),驱动器(只有头 8)。
        var general = new byte[8 + 36];
        general[0] = 0x01;   // CAP_GENERAL_TYPE
        general[2] = 44;     // 长度 0x002C 低字节
        general[4] = 0x02;   // 版本 2(小端低字节)
        var drive = new byte[8];
        drive[0] = 0x04;     // CAP_DRIVE_TYPE
        drive[2] = 8;        // 长度只有头
        drive[4] = 0x02;     // DRIVE_CAPABILITY_VERSION_02

        var body = new byte[4 + general.Length + drive.Length];
        body[0] = 0x02;                                    // numberCapabilities = 2
        general.CopyTo(body, 4);
        drive.CopyTo(body, 4 + general.Length);

        var caps = RdpRdpdr.ReadCapabilities(body);
        Assert.Equal(2, caps.Count);
        Assert.Equal(RdpRdpdr.CapGeneral, caps[0].Type);
        Assert.Equal(36, caps[0].Body.Length);          // 正文按长度切,不吃下一条
        Assert.Equal(RdpRdpdr.CapDrive, caps[1].Type);
        Assert.Empty(caps[1].Body);
    }

    [Fact]
    public void RdpdrDeviceListAnnounceLaysOutHeaderCountAndDeclaration()
    {
        // 一台文件系统盘符 C:头(0x4472/0x4441)+ count(1)+ 一条声明
        // = deviceType(8)+ deviceID(1)+ 8 字节 DOS 名("C")+ dataLen(0),共 28 字节。
        var pdu = RdpRdpdr.BuildDeviceListAnnounce(new[]
        {
            new RdpRdpdr.Device(RdpRdpdr.DtypFilesystem, 1, "C", System.Array.Empty<byte>()),
        });

        Assert.Equal(28, pdu.Length);
        Assert.Equal("72444144" + "01000000" + "08000000" + "01000000"
                   + "4300000000000000" + "00000000", Convert.ToHexString(pdu));
    }

    [Fact]
    public void RdpdrDosNameTruncatesPadsAndScrubsHighBytes()
    {
        // 名字超 8 字节只留前 8;高字节(>0x7F)换成 '_';短名补 0。
        var pdu = RdpRdpdr.BuildDeviceListAnnounce(new[]
        {
            new RdpRdpdr.Device(RdpRdpdr.DtypFilesystem, 2, "ab\u00e9", System.Array.Empty<byte>()),
        });

        // 头(8)+ deviceType(4)+ deviceID(4)+ 名(8)+ dataLen(4)= 28;名从偏移 16 起。
        var name = Convert.ToHexString(pdu.AsSpan(16, 8));
        Assert.Equal("61625F0000000000", name);   // 'a' 'b' '_'(é) 再补 0
        Assert.Equal(2u, BitConverter.ToUInt32(pdu, 12));  // deviceID = 2
    }

    [Fact]
    public void RdpdrDeviceReplyReadsIdAndNtstatus()
    {
        var accepted = new byte[] { 0x01, 0, 0, 0, 0x80, 0x00, 0x00, 0xC0 };
        Assert.True(RdpRdpdr.TryReadDeviceReply(accepted, out var reply));
        Assert.Equal(1u, reply.DeviceId);
        Assert.Equal(0xC0000080u, reply.Status);   // 非 0:这台被服务端拒了

        Assert.False(RdpRdpdr.TryReadDeviceReply(new byte[7], out _));  // 正文不够
    }

    [Fact]
    public void RdpdrIoRequestSplitsFiveFixedFieldsAndExtra()
    {
        // 剥头后的正文:DeviceID FileID CompletionID Major Minor(各 4)+ 尾部 ExtraInfo。
        var body = new byte[22];
        BitConverter.GetBytes(1u).CopyTo(body, 0);    // DeviceID
        BitConverter.GetBytes(2u).CopyTo(body, 4);    // FileID
        BitConverter.GetBytes(3u).CopyTo(body, 8);    // CompletionID
        BitConverter.GetBytes(0x00000000u).CopyTo(body, 12); // IRP_MJ_CREATE
        BitConverter.GetBytes(0x0000000Au).CopyTo(body, 16); // Minor
        body[20] = 0xAA;
        body[21] = 0xBB;

        Assert.True(RdpRdpdr.TryReadIoRequest(body, out var irp));
        Assert.Equal(1u, irp.DeviceId);
        Assert.Equal(2u, irp.FileId);
        Assert.Equal(3u, irp.CompletionId);
        Assert.Equal(0u, irp.Major);
        Assert.Equal(0x0Au, irp.Minor);
        Assert.Equal(new byte[] { 0xAA, 0xBB }, irp.Extra);

        Assert.False(RdpRdpdr.TryReadIoRequest(new byte[19], out _));  // 定长头都不够
    }

    [Fact]
    public void RdpdrIoCompletionIsTwentyBytesEchoingIdsAndStatus()
    {
        // 头 4 + DeviceID + CompletionID + IoStatus + Information = 20;不回填 FileID。
        var pdu = RdpRdpdr.BuildIoCompletion(1, 7, RdpRdpdr.StatusUnsuccessful);
        Assert.Equal(20, pdu.Length);
        Assert.Equal("7244" + "4349" + "01000000" + "07000000" + "010000C0" + "00000000",
            Convert.ToHexString(pdu));
    }

    [Fact]
    public void RdpdrIoCompletionAppendsOutputBufferAfterFixedPart()
    {
        var outBuf = new byte[] { 0xDE, 0xAD };
        var pdu = RdpRdpdr.BuildIoCompletion(5, 9, RdpRdpdr.StatusSuccess,
            information: 2, output: outBuf);
        Assert.Equal(22, pdu.Length);
        Assert.Equal("02000000" + "DEAD", Convert.ToHexString(pdu.AsSpan(16, 6)));
    }

    // ---- rdpdr IRP 应答构建器(逐字节)----

    [Fact]
    public void RdpdrCreateResponseIsFileIdThenInformation()
    {
        // CREATE 的 OutputBuffer = FileId(4)+ Information(1),Information=FILE_OPENED(1)。
        var buf = RdpRdpdr.BuildCreateResponse(3, 1);
        Assert.Equal(5, buf.Length);
        Assert.Equal("03000000" + "01", Convert.ToHexString(buf));
    }

    [Fact]
    public void RdpdrReadResponsePrefixesLengthThenData()
    {
        Assert.Equal("02000000" + "ABCD",
            Convert.ToHexString(RdpRdpdr.BuildReadResponse(new byte[] { 0xAB, 0xCD })));
        // 空读也要有 Length=0 那 4 字节。
        Assert.Equal("00000000", Convert.ToHexString(RdpRdpdr.BuildReadResponse(System.Array.Empty<byte>())));
    }

    [Fact]
    public void RdpdrFileBasicInformationIsLengthPlusThirtySixBytes()
    {
        var buf = RdpRdpdr.BuildFileInformation(RdpRdpdr.FileInfoBasic,
            creationTime: 0x1122334455667788L, lastAccessTime: 0, lastWriteTime: 0,
            attributes: RdpRdpdr.FileAttrDirectory, endOfFile: 0, links: 0,
            isDirectory: true, deletePending: false);
        // Length 前缀(4)+ FILE_BASIC_INFORMATION(4×FILETIME + 属性 = 36)= 40。
        Assert.Equal(40, buf.Length);
        Assert.Equal(36u, BitConverter.ToUInt32(buf, 0));
        Assert.Equal(0x1122334455667788UL, BitConverter.ToUInt64(buf, 4));   // CreationTime
        Assert.Equal(RdpRdpdr.FileAttrDirectory, BitConverter.ToUInt32(buf, 36)); // 属性在末尾
    }

    [Fact]
    public void RdpdrVolumeInformationFsSizeLaysOutTwentyFourBytes()
    {
        var buf = RdpRdpdr.BuildVolumeInformation(RdpRdpdr.FsSizeInformation,
            totalUnits: 0x1000, freeUnits: 0x500, sectorsPerUnit: 8, bytesPerSector: 512,
            fileSystemName: "NTFS");
        Assert.Equal(28, buf.Length);   // Length(4)+ 24
        Assert.Equal(24u, BitConverter.ToUInt32(buf, 0));
        Assert.Equal(0x1000UL, BitConverter.ToUInt64(buf, 4));    // TotalUnits
        Assert.Equal(0x500UL, BitConverter.ToUInt64(buf, 12));    // FreeUnits
        Assert.Equal(8u, BitConverter.ToUInt32(buf, 20));         // SectorsPerUnit
        Assert.Equal(512u, BitConverter.ToUInt32(buf, 24));       // BytesPerSector
    }

    [Fact]
    public void RdpdrDirectoryEntryBothCarriesLengthAndFileNameLength()
    {
        var entry = new RdpRdpdr.DirEntry(0, 0, 0, 0, 0, RdpRdpdr.FileAttrNormal, "ab");
        var buf = RdpRdpdr.BuildDirectoryEntry(RdpRdpdr.DirInfoBoth, entry);
        // "ab" 的 UTF-16 = 4 字节;定长 93 + 名字 = Length 字段值 97,整块再 +4 前缀。
        Assert.Equal(4 + 93 + 4, buf.Length);
        Assert.Equal(97u, BitConverter.ToUInt32(buf, 0));
        Assert.Equal(4u, BitConverter.ToUInt32(buf, 64));         // FileNameLength(字节)
        Assert.Equal("61006200", Convert.ToHexString(buf.AsSpan(buf.Length - 4, 4))); // 名字在末尾
    }

    // ---- 请求 ExtraInfo 解析(round-trip)----

    [Fact]
    public void RdpdrParsesCreateQueryDirAndReadExtras()
    {
        Assert.True(RdpRdpdr.TryReadCreate(CreateExtra("sub\\a.txt"), out var c));
        Assert.Equal("sub\\a.txt", c.Path);

        Assert.True(RdpRdpdr.TryReadQueryDirectory(QueryDirExtra(RdpRdpdr.DirInfoBoth, 1, "*.log"), out var q));
        Assert.Equal(RdpRdpdr.DirInfoBoth, q.FsInformationClass);
        Assert.Equal(1, q.InitialQuery);
        Assert.Equal("*.log", q.Pattern);

        Assert.True(RdpRdpdr.TryReadRead(ReadExtra(0x1000, 0x20000), out var r));
        Assert.Equal(0x1000u, r.Length);
        Assert.Equal(0x20000UL, r.Offset);

        // 定长头不够一律拒。
        Assert.False(RdpRdpdr.TryReadCreate(new byte[31], out _));
    }

    // ---- RdpRdpdrDrive 集成:喂 IRP 序列断言目录/读/写保护 ----

    [Fact]
    public void DriveOpensRootEnumeratesEntriesThenReportsNoMore()
    {
        var dir = MakeTempDirWith("hello.txt", new byte[] { 1, 2, 3, 4, 5 });
        try
        {
            using var drive = new RdpRdpdrDrive(new Dictionary<uint, string> { [1] = dir });

            // CREATE 根目录(PathLength=0)→ 成功,拿到本端句柄 id。
            Assert.True(drive.TryHandle(Irp(1, 0, RdpRdpdr.MjCreate, 0, CreateExtra("")),
                out var status, out var outBuf));
            Assert.Equal(RdpRdpdr.StatusSuccess, status);
            var handleId = BitConverter.ToUInt32(outBuf, 0);
            Assert.Equal(1u, outBuf[4]);   // FILE_OPENED

            // 反复 QUERY_DIRECTORY(首轮 InitialQuery=1,后续 0),收齐条目名。
            var names = new List<string>();
            var initial = (byte)1;
            for (var guard = 0; guard < 100; guard++)
            {
                var irp = Irp(1, handleId, RdpRdpdr.MjDirectoryControl, RdpRdpdr.MnQueryDirectory,
                    QueryDirExtra(RdpRdpdr.DirInfoBoth, initial));
                Assert.True(drive.TryHandle(irp, out status, out outBuf));
                if (status == RdpRdpdr.StatusNoMoreFiles)
                    break;
                Assert.Equal(RdpRdpdr.StatusSuccess, status);
                names.Add(ReadDirName(outBuf));
                initial = 0;
            }

            Assert.Contains(".", names);
            Assert.Contains("hello.txt", names);
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DriveReadsFileBytesAtOffset()
    {
        var dir = MakeTempDirWith("data.bin", new byte[] { 0xAA, 0xBB, 0xCC, 0xDD, 0xEE });
        try
        {
            using var drive = new RdpRdpdrDrive(new Dictionary<uint, string> { [1] = dir });
            Assert.True(drive.TryHandle(Irp(1, 0, RdpRdpdr.MjCreate, 0, CreateExtra("data.bin")),
                out var status, out var outBuf));
            Assert.Equal(RdpRdpdr.StatusSuccess, status);
            var id = BitConverter.ToUInt32(outBuf, 0);

            // 从偏移 1 读 3 字节 → 应是 BB CC DD。
            Assert.True(drive.TryHandle(Irp(1, id, RdpRdpdr.MjRead, 0, ReadExtra(3, 1)),
                out status, out outBuf));
            Assert.Equal(RdpRdpdr.StatusSuccess, status);
            Assert.Equal(3u, BitConverter.ToUInt32(outBuf, 0));
            Assert.Equal("BBCCDD", Convert.ToHexString(outBuf, 4, 3));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void DriveRejectsMissingPathAndWriteRequests()
    {
        var dir = MakeTempDirWith("keep.txt", new byte[] { 0 });
        try
        {
            using var drive = new RdpRdpdrDrive(new Dictionary<uint, string> { [1] = dir });

            // 不存在的路径 → STATUS_OBJECT_NAME_NOT_FOUND。
            drive.TryHandle(Irp(1, 0, RdpRdpdr.MjCreate, 0, CreateExtra("nope.txt")),
                out var status, out _);
            Assert.Equal(RdpRdpdr.StatusObjectNameNotFound, status);

            // 越界(逃出设备根)→ 也判对象名不存在,绝不落到根外。
            drive.TryHandle(Irp(1, 0, RdpRdpdr.MjCreate, 0, CreateExtra("..\\..\\Windows")),
                out status, out _);
            Assert.Equal(RdpRdpdr.StatusObjectNameNotFound, status);

            // 写请求 → 只读导出,一律写保护。
            drive.TryHandle(Irp(1, 1, RdpRdpdr.MjWrite, 0, new byte[8]), out status, out _);
            Assert.Equal(0xC00000A2u, status);   // STATUS_MEDIA_WRITE_PROTECTED
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 测试辅助:拼 IRP 与各 ExtraInfo ----

    private static RdpRdpdr.IoRequest Irp(uint deviceId, uint fileId, uint major, uint minor, byte[] extra)
        => new(deviceId, fileId, fileId, major, minor, extra);

    private static byte[] CreateExtra(string path)
    {
        var pb = Encoding.Unicode.GetBytes(path);
        var extra = new byte[32 + pb.Length];
        BitConverter.GetBytes((uint)pb.Length).CopyTo(extra, 28);
        pb.CopyTo(extra, 32);
        return extra;
    }

    private static byte[] QueryDirExtra(uint cls, byte initial, string pattern = "")
    {
        var pb = Encoding.Unicode.GetBytes(pattern);
        var extra = new byte[32 + pb.Length];
        BitConverter.GetBytes(cls).CopyTo(extra, 0);
        extra[4] = initial;
        BitConverter.GetBytes((uint)pb.Length).CopyTo(extra, 5);
        if (pb.Length > 0) pb.CopyTo(extra, 32);
        return extra;
    }

    private static byte[] ReadExtra(uint length, ulong offset)
    {
        var extra = new byte[12];
        BitConverter.GetBytes(length).CopyTo(extra, 0);
        BitConverter.GetBytes(offset).CopyTo(extra, 4);
        return extra;
    }

    // 从 FILE_BOTH_DIR_INFORMATION 应答里取出文件名(尾部 UTF-16,长度在偏移 64)。
    private static string ReadDirName(byte[] buf)
    {
        var nameLen = (int)BitConverter.ToUInt32(buf, 64);
        return Encoding.Unicode.GetString(buf, buf.Length - nameLen, nameLen);
    }

    private static string MakeTempDirWith(string fileName, byte[] content)
    {
        var dir = Path.Combine(Path.GetTempPath(), "rdpdr_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, fileName), content);
        return dir;
    }
}
