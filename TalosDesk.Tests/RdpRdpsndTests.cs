using TalosDesk.Platform;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// rdpsnd 声音重定向(MS-RDPEA)的协议编解码与会话状态机。
/// 和 RdpChannelTests 一个路子:能逐字节的断言就逐字节写死,
/// 状态机用假后端 + 假时钟喂 PDU,只看「发了什么字节、往播放流写了什么」。
/// </summary>
public class RdpRdpsndTests
{
    private static readonly RdpAudioFormat Pcm44100Stereo =
        Pcm(44100, 2, 16);

    private static readonly RdpAudioFormat Pcm48000Mono =
        Pcm(48000, 1, 16);

    private static RdpAudioFormat Pcm(uint rate, ushort channels, ushort bits, ushort? tag = null,
        uint? avg = null, ushort? align = null, byte[]? extra = null)
    {
        var blockAlign = (ushort)(channels * bits / 8);
        return new RdpAudioFormat(
            tag ?? RdpRdpsnd.WaveFormatPcm,
            channels,
            rate,
            avg ?? rate * blockAlign,
            align ?? blockAlign,
            bits,
            extra ?? []);
    }

    // ---- 报文头 ----

    [Fact]
    public void HeaderReadsLittleEndianBodySize()
    {
        Assert.True(RdpRdpsnd.TryReadHeader([0x0D, 0, 0x14, 0x00, 0xAA], out var msgType, out var bodySize));
        Assert.Equal(RdpRdpsnd.MsgWave2, msgType);
        Assert.Equal(20, bodySize);

        Assert.False(RdpRdpsnd.TryReadHeader([0x0D, 0, 0x14], out _, out _));
    }

    // ---- 服务端格式表 ----

    [Fact]
    public void ServerFormatsPduParsesEveryFieldAndExtraData()
    {
        var extra = new byte[] { 0x11, 0x22, 0x33, 0x44 };
        var second = Pcm(22050, 1, 8, tag: 0x0002, extra: extra);
        var pdu = ServerFormats(0x000A, 0x12345678, 0xFFFFFFFF, 0, 9, 5, Pcm44100Stereo, second);

        Assert.True(RdpRdpsnd.TryParseServerFormats(pdu, out var parsed));
        Assert.NotNull(parsed);
        Assert.Equal(0x12345678u, parsed!.Flags);
        Assert.Equal(0xFFFFFFFFu, parsed.Volume);
        Assert.Equal(9, parsed.DgramPort);
        Assert.Equal(5, parsed.LastBlockConfirmed);
        Assert.Equal((ushort)0x000A, parsed.Version);
        Assert.Equal(2, parsed.Formats.Length);

        var first = parsed.Formats[0];
        Assert.Equal(RdpRdpsnd.WaveFormatPcm, first.FormatTag);
        Assert.Equal((ushort)2, first.Channels);
        Assert.Equal(44100u, first.SamplesPerSec);
        Assert.Equal(176400u, first.AvgBytesPerSec);
        Assert.Equal((ushort)4, first.BlockAlign);
        Assert.Equal((ushort)16, first.BitsPerSample);
        Assert.Empty(first.Extra);
        Assert.True(first.IsSupportedPcm);

        Assert.Equal((ushort)0x0002, parsed.Formats[1].FormatTag);
        Assert.Equal(extra, parsed.Formats[1].Extra);
    }

    [Fact]
    public void ServerFormatsRejectsWrongTypeShortOrTruncatedPayload()
    {
        // 报文类型不是 FORMATS
        var wrongType = ServerFormats(6, 0, 0xFFFFFFFF, 0, 0, 0, Pcm44100Stereo);
        wrongType[0] = RdpRdpsnd.MsgTraining;
        Assert.False(RdpRdpsnd.TryParseServerFormats(wrongType, out _));

        // 正文头都不够 20 字节
        Assert.False(RdpRdpsnd.TryParseServerFormats([RdpRdpsnd.MsgFormats, 0, 8, 0, 1, 2, 3, 4], out _));

        // 声明 1 种格式,实际一条都没带
        var headerOnly = new RdpWriter()
            .Byte(RdpRdpsnd.MsgFormats).Byte(0).UInt16(20)
            .UInt32(0).UInt32(0xFFFFFFFF).UInt32(0).UInt16(0).UInt16(1).Byte(0).UInt16(8).Byte(0)
            .ToArray();
        Assert.False(RdpRdpsnd.TryParseServerFormats(headerOnly, out _));

        // 格式的 cbSize 越界
        var badExtra = new RdpWriter()
            .Byte(RdpRdpsnd.MsgFormats).Byte(0).UInt16(20 + 18)
            .UInt32(0).UInt32(0xFFFFFFFF).UInt32(0).UInt16(0).UInt16(1).Byte(0).UInt16(8).Byte(0)
            .UInt16(1).UInt16(1).UInt32(8000).UInt32(16000).UInt16(2).UInt16(16).UInt16(640)
            .ToArray();
        Assert.False(RdpRdpsnd.TryParseServerFormats(badExtra, out _));
    }

    // ---- 格式筛选 ----

    [Fact]
    public void ClientSelectionKeepsOnlySupportedPcmInServerOrder()
    {
        var adpcm = Pcm(22050, 1, 4, tag: 0x0002);
        var pcm8 = Pcm(8000, 1, 8);
        var pcm22050Mono = Pcm(22050, 1, 16);
        var pcm48000Stereo = Pcm(48000, 2, 16);
        var badAlign = Pcm(44100, 2, 16, align: 2);
        var badAvg = Pcm(44100, 1, 16, avg: 44100);
        var badRate = Pcm(4000, 1, 16);
        var threeChannels = Pcm(44100, 3, 16);
        var pcm96000Stereo = Pcm(96000, 2, 16);

        var picked = RdpRdpsnd.SelectClientFormats(
        [
            adpcm, pcm8, pcm22050Mono, pcm48000Stereo,
            badAlign, badAvg, badRate, threeChannels, pcm96000Stereo,
        ]);

        // 保持服务端顺序,wFormatNo 索引的就是这份子集。
        Assert.Equal([pcm22050Mono, pcm48000Stereo, pcm96000Stereo], picked);
    }

    [Fact]
    public void ClientSelectionCapsAtSixteenAndSkipsOversizedExtra()
    {
        var formats = new List<RdpAudioFormat>();
        for (var i = 0; i < 20; i++)
            formats.Add(Pcm((uint)(8000 + i * 100), 1, 16));

        // 附加数据超过 1024 字节的别让对端把回包撑爆
        var hugeExtra = Pcm(44100, 2, 16, extra: new byte[1024]);
        formats.Insert(0, hugeExtra);

        var picked = RdpRdpsnd.SelectClientFormats(formats);

        Assert.Equal(16, picked.Length);
        Assert.DoesNotContain(hugeExtra, picked);
        Assert.Equal(8000u, picked[0].SamplesPerSec);
        Assert.Equal((uint)(8000 + 15 * 100), picked[^1].SamplesPerSec);
    }

    // ---- 客户端回包(逐字节)----

    [Fact]
    public void ClientFormatListMatchesTheSpecLayout()
    {
        var pdu = RdpRdpsnd.BuildClientFormats([Pcm44100Stereo]);

        Assert.Equal(new byte[]
        {
            // msgType=7, bPad=0, BodySize=20+18=38
            0x07, 0x00, 0x26, 0x00,
            // dwFlags = TSSNDCAPS_ALIVE|VOLUME,dwVolume = 最大,dwPitch = 0,wDGramPort = 0
            0x03, 0x00, 0x00, 0x00,
            0xFF, 0xFF, 0xFF, 0xFF,
            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00,
            // wNumberOfFormats = 1,cLastBlockConfirmed = 0,wVersion = WIN_MAX(8),bPad = 0
            0x01, 0x00, 0x00, 0x08, 0x00, 0x00,
            // PCM / 2ch / 44100 / 176400 / align 4 / 16bit / cbSize 0
            0x01, 0x00, 0x02, 0x00, 0x44, 0xAC, 0x00, 0x00,
            0x10, 0xB1, 0x02, 0x00, 0x04, 0x00, 0x10, 0x00, 0x00, 0x00,
        }, pdu);
    }

    [Fact]
    public void ClientFormatListCarriesExtraDataAfterEachFormat()
    {
        var extra = new byte[] { 1, 2, 3 };
        var format = Pcm(8000, 1, 16, extra: extra);

        var pdu = RdpRdpsnd.BuildClientFormats([format]);

        Assert.Equal(20 + 18 + 3, pdu[2] | (pdu[3] << 8));
        Assert.Equal(extra, pdu[^3..]);
    }

    [Fact]
    public void QualityModeIsEightBytesWithTwoUInt16()
    {
        Assert.Equal(new byte[] { 0x0C, 0x00, 0x04, 0x00, 0x00, 0x00, 0x00, 0x00 },
            RdpRdpsnd.BuildQualityMode());

        Assert.Equal(new byte[] { 0x0C, 0x00, 0x04, 0x00, 0x02, 0x00, 0x00, 0x00 },
            RdpRdpsnd.BuildQualityMode(2));
    }

    [Fact]
    public void TrainingConfirmEchoesTimestampAndPackSize()
    {
        Assert.Equal(new byte[] { 0x06, 0x00, 0x04, 0x00, 0x34, 0x12, 0x00, 0x01 },
            RdpRdpsnd.BuildTrainingConfirm(0x1234, 0x0100));
    }

    [Fact]
    public void WaveConfirmCarriesTimestampAndBlockNumber()
    {
        Assert.Equal(new byte[] { 0x05, 0x00, 0x04, 0x00, 0xCD, 0xAB, 0x07, 0x00 },
            RdpRdpsnd.BuildWaveConfirm(0xABCD, 7));
    }

    // ---- 会话状态机 ----

    [Fact]
    public void SessionAnswersFormatsAndSendsQualityModeOnlyOnNewServerVersions()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);

        session.Handle(ServerFormats(0x000A, 0, 0xFFFFFFFF, 0, 0, 0, Pcm44100Stereo, Pcm48000Mono));

        Assert.Equal((ushort)0x000A, session.ServerVersion);
        Assert.Equal(2, session.ClientFormatCount);
        // 新版本服务端:先回格式表,再发 QUALITYMODE
        Assert.Equal(2, sent.Count);
        Assert.Equal(RdpRdpsnd.MsgFormats, sent[0][0]);
        Assert.Equal(RdpRdpsnd.BuildClientFormats([Pcm44100Stereo, Pcm48000Mono]), sent[0]);
        Assert.Equal(RdpRdpsnd.BuildQualityMode(), sent[1]);

        // 老版本服务端(0x05 < WIN7):只回格式表,不发 QUALITYMODE
        sent.Clear();
        session.Handle(ServerFormats(0x0005, 0, 0xFFFFFFFF, 0, 0, 0, Pcm44100Stereo));
        Assert.Single(sent);
        Assert.Equal(RdpRdpsnd.MsgFormats, sent[0][0]);
        Assert.Equal(1, session.ClientFormatCount);
    }

    [Fact]
    public void SessionWithNoCompatibleFormatsStillRepliesEmptyList()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);

        session.Handle(ServerFormats(0x0008, 0, 0xFFFFFFFF, 0, 0, 0, Pcm(22050, 1, 4, tag: 0x0002)));

        Assert.Equal(0, session.ClientFormatCount);
        // 格式表还是要回(空表),否则服务端一直等协商收尾。
        Assert.Equal(RdpRdpsnd.MsgFormats, sent[0][0]);
        Assert.Equal(0, sent[0][18]);   // wNumberOfFormats = 0
        Assert.Equal(RdpRdpsnd.MsgQualityMode, sent[1][0]);
    }

    [Fact]
    public void SessionEchoesTrainingPdu()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);

        session.Handle(Training(0xBEEF, 0x0200));

        Assert.Single(sent);
        Assert.Equal(new byte[] { 0x06, 0x00, 0x04, 0x00, 0xEF, 0xBE, 0x00, 0x02 }, sent[0]);
    }

    [Fact]
    public void SessionPlaysWaveInfoThenContinuationReplacingPlaceholderBytes()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        // 10 字节音频:前 4 字节搭 WAVE_INFO 的末班车,其余 6 字节在续片里。
        byte[] audio = [0x10, 0x11, 0x12, 0x13, 0x20, 0x21, 0x22, 0x23, 0x30, 0x31];
        session.Handle(WaveInfo(0x0102, 0, 7, audio[..4], audio.Length));
        Assert.True(session.ExpectingWave);

        // 续片前 4 字节是占位(全 0xFF),必须被 WAVE_INFO 带来的 4 字节顶掉。
        session.Handle(Continuation([0xFF, 0xFF, 0xFF, 0xFF], audio[4..]));
        Assert.False(session.ExpectingWave);

        var opened = Assert.Single(backend.Opened);
        Assert.Equal((44100, 2, 16), (opened.Rate, opened.Channels, opened.Bits));
        var written = Assert.Single(opened.Stream.Writes);
        Assert.Equal(audio, written);
        Assert.Equal(audio.Length, session.PlayedBytes);

        // 两条确认:第一条立刻回;第二条带推进后的时间戳(没延迟没耗时 = 原值)。
        Assert.Equal(2, sent.Count);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(0x0102, 7), sent[0]);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(0x0102, 7), sent[1]);
    }

    [Fact]
    public void SessionPlaysWave2InlineAudio()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        byte[] audio = [1, 2, 3, 4, 5, 6, 7, 8];
        session.Handle(Wave2(0x2222, 0, 3, audio));
        Assert.False(session.ExpectingWave);

        var opened = Assert.Single(backend.Opened);
        Assert.Equal(audio, Assert.Single(opened.Stream.Writes));
        Assert.Equal(8, session.PlayedBytes);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(0x2222, 3), sent[0]);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(0x2222, 3), sent[1]);
    }

    [Fact]
    public void SecondConfirmTimestampAddsElapsedAndLatencyModulo65535()
    {
        long now = 1_000;
        var backend = new FakeBackend { LatencyMs = 40 };
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent, () => now);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        // 首帧:发送时时钟往前走了 30ms(模拟处理耗时)
        backend.OnNextWrite = () => now += 30;
        session.Handle(Wave2(65500, 0, 1, new byte[8]));
        Assert.Equal(2, sent.Count);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(65500, 1), sent[0]);
        // (65500 + 30 + 40) % 65535 = 35 —— 取模是 65535,不是 65536
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(35, 1), sent[1]);

        // 第二帧:不推进时钟,只加延迟 40 → 65540 % 65535 = 5
        backend.Last.OnWrite = null;
        sent.Clear();
        now = 2_000;
        session.Handle(Wave2(65500, 0, 2, new byte[8]));
        Assert.Equal(2, sent.Count);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(65500, 2), sent[0]);
        Assert.Equal(RdpRdpsnd.BuildWaveConfirm(5, 2), sent[1]);
    }

    [Fact]
    public void SessionDropsOverrunBlocksButStillSendsBothConfirms()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent, () => 1_000);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        // 44100Hz/2ch/16bit → 176400 字节/秒。每块 17640 字节 = 100ms,
        // 上限 = 100×2 + max(0,200) = 400ms → 前 4 块收下,第 5 块起超限丢弃。
        var block = new byte[17640];
        for (var i = 0; i < 8; i++)
            session.Handle(Wave2(100, 0, (byte)i, block));

        Assert.Equal(4, session.DroppedOverruns);
        Assert.Equal(4 * block.Length, session.PlayedBytes);
        Assert.Equal(4, backend.Last.Writes.Count);

        // 丢弃的块也得回两条确认(时间戳照算),不然服务端发送窗口卡死。
        Assert.Equal(8 * 2, sent.Count);
        for (var i = 0; i < 8; i++)
        {
            Assert.Equal(RdpRdpsnd.BuildWaveConfirm(100, (byte)i), sent[i * 2]);
            Assert.Equal(RdpRdpsnd.BuildWaveConfirm(100, (byte)i), sent[i * 2 + 1]);
        }
    }

    [Fact]
    public void SessionSkipsWaveThatReferencesUnknownFormatNumber()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        var logs = new List<string>();
        using var session = NewSession(backend, sent, log: logs.Add);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        session.Handle(Wave2(1, 5, 1, new byte[8]));

        Assert.Empty(backend.Opened);
        Assert.Empty(sent);
        Assert.Equal(0, session.PlayedBytes);
        Assert.Contains(logs, l => l.Contains("未协商的格式号 5"));
    }

    [Fact]
    public void SessionDoesNotPlayOrConfirmWhenBackendOpenFails()
    {
        var backend = new FakeBackend { FailOpen = true };
        var sent = new List<byte[]>();
        var logs = new List<string>();
        using var session = NewSession(backend, sent, log: logs.Add);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        session.Handle(Wave2(1, 0, 1, new byte[8]));

        Assert.Empty(sent);
        Assert.Equal(0, session.PlayedBytes);
        Assert.Contains(logs, l => l.Contains("打不开本机音频输出"));
    }

    [Fact]
    public void SessionReopensStreamWhenFormatIndexOrFormatListChanges()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);
        session.Handle(ServerFormats(0x0008, 0, 0xFFFFFFFF, 0, 0, 0, Pcm44100Stereo, Pcm48000Mono));
        sent.Clear();

        session.Handle(Wave2(1, 0, 1, new byte[4]));
        Assert.Single(backend.Opened);
        var first = backend.Opened[0];
        Assert.Equal((44100, 2, 16), (first.Rate, first.Channels, first.Bits));

        // 同一格式号复用播放流,不重开
        session.Handle(Wave2(2, 0, 2, new byte[4]));
        Assert.Single(backend.Opened);
        Assert.Equal(2, first.Stream.Writes.Count);

        // 换格式号:老流关掉,按新格式重开
        session.Handle(Wave2(3, 1, 3, new byte[4]));
        Assert.Equal(2, backend.Opened.Count);
        Assert.True(first.Stream.Disposed);
        var second = backend.Opened[1];
        Assert.Equal((48000, 1, 16), (second.Rate, second.Channels, second.Bits));

        // 服务端重发格式表:播放流一并作废,下一条按新协商结果重开
        session.Handle(ServerFormats(0x0008, 0, 0xFFFFFFFF, 0, 0, 0, Pcm44100Stereo));
        Assert.True(second.Stream.Disposed);

        session.Handle(Wave2(4, 0, 4, new byte[4]));
        Assert.Equal(3, backend.Opened.Count);
        Assert.Equal((44100, 2, 16), (backend.Opened[2].Rate, backend.Opened[2].Channels, backend.Opened[2].Bits));
    }

    [Fact]
    public void SessionClosesStreamOnCloseAndDispose()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        var session = NewSession(backend, sent);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        session.Handle(Wave2(1, 0, 1, new byte[4]));
        var stream = backend.Last;

        // MSG_CLOSE:关播放流,不恢复
        session.Handle(new RdpWriter().Byte(RdpRdpsnd.MsgClose).Byte(0).UInt16(0).ToArray());
        Assert.True(stream.Disposed);

        session.Handle(Wave2(2, 0, 2, new byte[4]));
        Assert.Equal(2, backend.Opened.Count);

        // Dispose 关掉最后一条流,之后的报文一律不理
        sent.Clear();
        session.Dispose();
        Assert.True(backend.Last.Disposed);
        session.Handle(Wave2(3, 0, 3, new byte[4]));
        Assert.Equal(2, backend.Opened.Count);
        Assert.Empty(sent);
    }

    [Fact]
    public void SessionIgnoresVolumePitchAndUnsupportedMessages()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        using var session = NewSession(backend, sent);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        session.Handle(new RdpWriter().Byte(RdpRdpsnd.MsgSetVolume).Byte(0).UInt16(4).UInt32(0x8000).ToArray());
        session.Handle(new RdpWriter().Byte(RdpRdpsnd.MsgSetPitch).Byte(0).UInt16(4).UInt32(100).ToArray());
        session.Handle(new RdpWriter().Byte(RdpRdpsnd.MsgWaveEncrypt).Byte(0).UInt16(4).UInt32(0).ToArray());
        session.Handle(new RdpWriter().Byte(RdpRdpsnd.MsgUdpWave).Byte(0).UInt16(4).UInt32(0).ToArray());

        Assert.Empty(sent);
        Assert.Empty(backend.Opened);
    }

    [Fact]
    public void SessionToleratesShortWaveContinuationAndGarbagePackets()
    {
        var backend = new FakeBackend();
        var sent = new List<byte[]>();
        var logs = new List<string>();
        using var session = NewSession(backend, sent, log: logs.Add);
        Negotiate(session, sent, 0x0008, Pcm44100Stereo);

        // 短于 4 字节的垃圾:记日志不抛
        session.Handle([0x01, 0x02]);
        Assert.Contains(logs, l => l.Contains("报文不足 4 字节"));

        // WAVE_INFO 声明 10 字节,续片只到 6 字节:按实际收到的 6 字节播,不越界
        session.Handle(WaveInfo(0x55, 0, 9, [1, 2, 3, 4], 10));
        session.Handle(Continuation([0xFF, 0xFF, 0xFF, 0xFF], [9, 9]));
        Assert.Equal(6, session.PlayedBytes);
        Assert.Equal(new byte[] { 1, 2, 3, 4, 9, 9 }, Assert.Single(backend.Last.Writes));
    }

    // ---- 辅助:构造服务端 PDU 与假后端 ----

    private static RdpRdpsndSession NewSession(FakeBackend backend, List<byte[]> sent,
        Func<long>? clock = null, Action<string>? log = null) =>
        new(pdu => sent.Add(pdu), backend, log ?? (_ => { }), clock ?? (() => 1_000));

    private static void Negotiate(RdpRdpsndSession session, List<byte[]> sent, ushort version,
        params RdpAudioFormat[] formats)
    {
        session.Handle(ServerFormats(version, 0, 0xFFFFFFFF, 0, 0, 0, formats));
        sent.Clear();
    }

    private static byte[] ServerFormats(ushort version, uint flags, uint volume, uint pitch,
        ushort dgramPort, byte lastConfirmed, params RdpAudioFormat[] formats)
    {
        var body = new RdpWriter()
            .UInt32(flags).UInt32(volume).UInt32(pitch).UInt16(dgramPort)
            .UInt16((ushort)formats.Length).Byte(lastConfirmed).UInt16(version).Byte(0);
        foreach (var format in formats)
        {
            body.UInt16(format.FormatTag).UInt16(format.Channels)
                .UInt32(format.SamplesPerSec).UInt32(format.AvgBytesPerSec)
                .UInt16(format.BlockAlign).UInt16(format.BitsPerSample)
                .UInt16((ushort)format.Extra.Length).Raw(format.Extra);
        }

        var payload = body.ToArray();
        return new RdpWriter()
            .Byte(RdpRdpsnd.MsgFormats).Byte(0).UInt16((ushort)payload.Length)
            .Raw(payload).ToArray();
    }

    private static byte[] Training(ushort timeStamp, ushort packSize) =>
        new RdpWriter()
            .Byte(RdpRdpsnd.MsgTraining).Byte(0).UInt16(4)
            .UInt16(timeStamp).UInt16(packSize).ToArray();

    private static byte[] WaveInfo(ushort timeStamp, ushort formatNo, byte blockNo,
        byte[] firstFour, int totalAudioSize) =>
        new RdpWriter()
            .Byte(RdpRdpsnd.MsgWave).Byte(0).UInt16((ushort)(8 + totalAudioSize))
            .UInt16(timeStamp).UInt16(formatNo).Byte(blockNo).Byte(0).Byte(0).Byte(0)
            .Raw(firstFour).ToArray();

    private static byte[] Continuation(byte[] placeholder, byte[] rest) =>
        new RdpWriter().Raw(placeholder).Raw(rest).ToArray();

    private static byte[] Wave2(ushort timeStamp, ushort formatNo, byte blockNo, byte[] audio)
    {
        var body = new RdpWriter()
            .UInt16(timeStamp).UInt16(formatNo).Byte(blockNo).Byte(0).Byte(0).Byte(0)
            .UInt32(0).Raw(audio).ToArray();
        return new RdpWriter()
            .Byte(RdpRdpsnd.MsgWave2).Byte(0).UInt16((ushort)body.Length)
            .Raw(body).ToArray();
    }

    private sealed class FakeStream : IAudioStream
    {
        public readonly List<byte[]> Writes = [];
        public bool Disposed;
        public int LatencyMs;
        public Action? OnWrite;

        public int QueuedBytes => 0;

        public int Write(byte[] buffer, int offset, int count)
        {
            Writes.Add(buffer[offset..(offset + count)]);
            OnWrite?.Invoke();
            return LatencyMs;
        }

        public void Reset() { }

        public void Dispose() => Disposed = true;
    }

    private sealed class FakeBackend : IAudioBackend
    {
        public readonly List<(int Rate, int Channels, int Bits, FakeStream Stream)> Opened = [];
        public bool FailOpen;
        public int LatencyMs;
        public Action? OnNextWrite;

        public bool IsAvailable => true;

        public FakeStream Last => Opened[^1].Stream;

        public IAudioStream? Open(int sampleRate, int channels, int bitsPerSample)
        {
            if (FailOpen)
                return null;
            var stream = new FakeStream { LatencyMs = LatencyMs, OnWrite = OnNextWrite };
            OnNextWrite = null;
            Opened.Add((sampleRate, channels, bitsPerSample, stream));
            return stream;
        }
    }
}
