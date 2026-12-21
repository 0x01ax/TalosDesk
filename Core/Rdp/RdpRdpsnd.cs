using System.Buffers.Binary;
using System.Collections.Generic;
using TalosDesk.Platform;

namespace TalosDesk.Rdp;

/// <summary>
/// rdpsnd 声音重定向(MS-RDPEA)。走静态虚拟通道 rdpsnd:服务端把系统声音混成 PCM 推过来,
/// 本端经 <see cref="PlatformServices.Audio"/> 播到本机。这里只做 PCM(16bit、1-2 声道),
/// 其它编码(ADPCM/GSM/AAC 等)在格式协商时就被筛掉,服务端不会选到。
///
/// 只带协议编解码与会话状态机,不碰网络与平台 API:发送走构造时给的委托,播放走
/// <see cref="IAudioBackend"/>,时钟可注入,单测能直接喂字节验收发行为。
/// </summary>
public static class RdpRdpsnd
{
    // 报文类型(MS-RDPEA 2.2.3,PDU 头固定 4 字节:msgType + bPad + BodySize)。
    public const byte MsgClose = 1;
    public const byte MsgWave = 2;
    public const byte MsgSetVolume = 3;
    public const byte MsgSetPitch = 4;
    public const byte MsgWaveConfirm = 5;
    public const byte MsgTraining = 6;
    public const byte MsgFormats = 7;
    public const byte MsgCryptKey = 8;
    public const byte MsgWaveEncrypt = 9;
    public const byte MsgUdpWave = 10;
    public const byte MsgUdpWaveLast = 11;
    public const byte MsgQualityMode = 12;
    public const byte MsgWave2 = 13;

    /// <summary>客户端音频格式表的 dwFlags:TSSNDCAPS_ALIVE | TSSNDCAPS_VOLUME。</summary>
    public const uint ClientSoundCaps = 0x0003;

    /// <summary>CHANNEL_VERSION_WIN_7:服务端版本达到它才收 QUALITYMODE。</summary>
    public const ushort ChannelVersionWin7 = 0x0006;

    /// <summary>CHANNEL_VERSION_WIN_MAX:客户端在格式表里报的版本。</summary>
    public const ushort ChannelVersionWinMax = 0x0008;

    public const ushort WaveFormatPcm = 0x0001;

    /// <summary>读 4 字节 PDU 头(msgType + bPad + BodySize)。</summary>
    public static bool TryReadHeader(byte[] pdu, out byte msgType, out int bodySize)
    {
        msgType = 0;
        bodySize = 0;
        if (pdu.Length < 4)
            return false;
        msgType = pdu[0];
        bodySize = pdu[2] | (pdu[3] << 8);
        return true;
    }

    internal static ushort ReadU16(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(offset, 2));

    internal static uint ReadU32(byte[] data, int offset) =>
        BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset, 4));

    /// <summary>
    /// 服务端 Audio Formats and Version PDU(MSG_FORMATS)的正文。
    /// 注意:dwFlags/dwVolume/dwPitch/wDGramPort/wNumberOfFormats/cLastBlockConfirmed/wVersion/bPad,
    /// 再接格式表;每个格式 18 字节 + cbSize 字节附加数据。
    /// </summary>
    public sealed record ServerFormats(
        uint Flags, uint Volume, uint Pitch, ushort DgramPort,
        byte LastBlockConfirmed, ushort Version, RdpAudioFormat[] Formats);

    public static bool TryParseServerFormats(byte[] pdu, out ServerFormats? result)
    {
        result = null;
        if (!TryReadHeader(pdu, out var msgType, out var bodySize) || msgType != MsgFormats)
            return false;
        if (bodySize < 20 || pdu.Length < 4 + 20)
            return false;

        var end = 4 + Math.Min(bodySize, pdu.Length - 4);
        if (end < 24)
            return false;

        var flags = ReadU32(pdu, 4);
        var volume = ReadU32(pdu, 8);
        var pitch = ReadU32(pdu, 12);
        var dgramPort = ReadU16(pdu, 16);
        var count = ReadU16(pdu, 18);
        var lastConfirmed = pdu[20];
        var version = ReadU16(pdu, 21);
        // 23 是 bPad

        var formats = new RdpAudioFormat[count];
        var offset = 24;
        for (var i = 0; i < count; i++)
        {
            if (offset + 18 > end)
                return false;
            var tag = ReadU16(pdu, offset);
            var channels = ReadU16(pdu, offset + 2);
            var rate = ReadU32(pdu, offset + 4);
            var avg = ReadU32(pdu, offset + 8);
            var align = ReadU16(pdu, offset + 12);
            var bits = ReadU16(pdu, offset + 14);
            var cbSize = ReadU16(pdu, offset + 16);
            offset += 18;
            if (offset + cbSize > end)
                return false;
            var extra = pdu.AsSpan(offset, cbSize).ToArray();
            offset += cbSize;
            formats[i] = new RdpAudioFormat(tag, channels, rate, avg, align, bits, extra);
        }

        result = new ServerFormats(flags, volume, pitch, dgramPort, lastConfirmed, version, formats);
        return true;
    }

    /// <summary>
    /// 从服务端给的格式表里挑出本端能播的 PCM 子集(保持服务端顺序)。
    /// 客户端回给服务端的格式表就是这份子集,WAVE/WAVE2 里的 wFormatNo 索引的也是它。
    /// </summary>
    public static RdpAudioFormat[] SelectClientFormats(IReadOnlyList<RdpAudioFormat> serverFormats)
    {
        var list = new List<RdpAudioFormat>();
        foreach (var format in serverFormats)
        {
            if (list.Count >= 16)
                break;
            // 附加数据原样带回(格式一致性),但别让对端用超大 cbSize 把回包撑爆。
            if (format.WireLength > 1024)
                continue;
            if (format.IsSupportedPcm)
                list.Add(format);
        }
        return list.ToArray();
    }

    /// <summary>客户端格式表(MSG_FORMATS)。dwVolume 取 0xFFFFFFFF 表示最大音量。</summary>
    public static byte[] BuildClientFormats(IReadOnlyList<RdpAudioFormat> formats, uint volume = 0xFFFFFFFF)
    {
        var bodySize = 20;
        foreach (var format in formats)
            bodySize += format.WireLength;

        var writer = new RdpWriter()
            .Byte(MsgFormats).Byte(0).UInt16(bodySize)
            .UInt32(ClientSoundCaps)
            .UInt32(volume)          // dwVolume
            .UInt32(0)               // dwPitch
            .UInt16(0)               // wDGramPort(不走 UDP)
            .UInt16(formats.Count)
            .Byte(0)                 // cLastBlockConfirmed
            .UInt16(ChannelVersionWinMax)
            .Byte(0);                // bPad

        foreach (var format in formats)
        {
            writer
                .UInt16(format.FormatTag)
                .UInt16(format.Channels)
                .UInt32(format.SamplesPerSec)
                .UInt32(format.AvgBytesPerSec)
                .UInt16(format.BlockAlign)
                .UInt16(format.BitsPerSample)
                .UInt16(format.Extra.Length)
                .Raw(format.Extra);
        }

        return writer.ToArray();
    }

    /// <summary>QUALITYMODE(仅服务端版本 >= WIN_7 时发)。0 = 动态自适应。</summary>
    public static byte[] BuildQualityMode(ushort qualityMode = 0) =>
        new RdpWriter()
            .Byte(MsgQualityMode).Byte(0).UInt16(4)
            .UInt16(qualityMode)
            .UInt16(0)               // Reserved
            .ToArray();

    /// <summary>TRAINING 回包:时间戳与包长原样还给服务端。</summary>
    public static byte[] BuildTrainingConfirm(ushort timeStamp, ushort packSize) =>
        new RdpWriter()
            .Byte(MsgTraining).Byte(0).UInt16(4)
            .UInt16(timeStamp)
            .UInt16(packSize)
            .ToArray();

    /// <summary>WAVECONFIRM:时间戳 + 已确认的块号。</summary>
    public static byte[] BuildWaveConfirm(ushort timeStamp, byte confirmedBlockNo) =>
        new RdpWriter()
            .Byte(MsgWaveConfirm).Byte(0).UInt16(4)
            .UInt16(timeStamp)
            .Byte(confirmedBlockNo)
            .Byte(0)                 // bPad
            .ToArray();
}

/// <summary>一个 AUDIO_FORMAT(MS-RDPEA 2.2.2.1,线上 18 字节 + cbSize 字节附加数据)。</summary>
public sealed record RdpAudioFormat(
    ushort FormatTag, ushort Channels, uint SamplesPerSec, uint AvgBytesPerSec,
    ushort BlockAlign, ushort BitsPerSample, byte[] Extra)
{
    public int WireLength => 18 + Extra.Length;

    /// <summary>
    /// 本端只播未压缩的 16bit PCM(1-2 声道,常见采样率)。
    /// 其余格式在协商时不报给服务端,服务端就不会选中它们。
    /// </summary>
    public bool IsSupportedPcm =>
        FormatTag == RdpRdpsnd.WaveFormatPcm &&
        BitsPerSample == 16 &&
        Channels is 1 or 2 &&
        SamplesPerSec is >= 8000 and <= 96000 &&
        BlockAlign == Channels * BitsPerSample / 8 &&
        AvgBytesPerSec == SamplesPerSec * BlockAlign;

    public override string ToString() => $"{SamplesPerSec}Hz/{Channels}ch/{BitsPerSample}bit";
}

/// <summary>
/// 一路 rdpsnd 会话:收服务端报文、回确认、把 PCM 交给音频后端播放。
/// 只在 RDP 读线程上调用(与剪贴板/设备通道同一线程),内部不加锁。
/// </summary>
public sealed class RdpRdpsndSession : IDisposable
{
    /// <summary>积压判定的余量(毫秒):突发到达的几块数据别当积压丢掉。</summary>
    private const int OverrunSlackMs = 200;

    /// <summary>构建确认用:时间戳按 65535 取模(与 FreeRDP 实现一致,不是 65536)。</summary>
    private const int TimestampModulus = 65535;

    private readonly Action<byte[]> _send;
    private readonly IAudioBackend _backend;
    private readonly Action<string> _log;
    private readonly Func<long> _clockMs;

    private RdpAudioFormat[] _clientFormats = [];
    private ushort _serverVersion;

    private IAudioStream? _stream;
    private int _openFormatNo = -1;
    private bool _formatUpdatedSinceOpened;

    // ---- WAVE/WAVE2 当前块 ----
    private bool _expectingWave;
    private readonly byte[] _waveFirstBytes = new byte[4];
    private int _waveDataSize;
    private ushort _waveTimeStamp;
    private byte _waveBlockNo;
    private long _waveArrivalMs;
    private bool _waveUnplayable;

    // ---- 积压/延迟统计 ----
    private bool _playStarted;
    private long _playStartMs;
    private long _totalPlayBytes;
    private int _latencyMs;
    private int _playedBytes;
    private bool _loggedPlayback;
    private int _badPackets;
    private bool _disposed;

    public RdpRdpsndSession(Action<byte[]> send, IAudioBackend backend, Action<string> log, Func<long>? clockMs = null)
    {
        _send = send;
        _backend = backend;
        _log = log;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
    }

    /// <summary>本端已宣告给服务端的格式数(WAVE 的 wFormatNo 必须小于它)。</summary>
    public int ClientFormatCount => _clientFormats.Length;

    /// <summary>服务端在格式表里报的版本号。</summary>
    public ushort ServerVersion => _serverVersion;

    /// <summary>实际写进音频后端的 PCM 字节数。</summary>
    public int PlayedBytes => _playedBytes;

    /// <summary>因积压被丢弃的音频块数。</summary>
    public int DroppedOverruns { get; private set; }

    /// <summary>是否正等服务端的一条 WAVE 音频续片(WAVE PDU 不带协议头)。</summary>
    public bool ExpectingWave => _expectingWave;

    public void Handle(byte[] payload)
    {
        if (_disposed || payload.Length == 0)
            return;

        // WAVE 音频续片没有协议头:上一条 WAVE_INFO 已经打过招呼,这条整条都是音频数据。
        if (_expectingWave)
        {
            HandleWaveData(payload);
            return;
        }

        if (!RdpRdpsnd.TryReadHeader(payload, out var msgType, out var bodySize))
        {
            LogBad("报文不足 4 字节");
            return;
        }

        switch (msgType)
        {
            case RdpRdpsnd.MsgFormats:
                HandleFormats(payload);
                break;
            case RdpRdpsnd.MsgTraining:
                HandleTraining(payload, bodySize);
                break;
            case RdpRdpsnd.MsgWave:
                HandleWaveInfo(payload, bodySize);
                break;
            case RdpRdpsnd.MsgWave2:
                HandleWave2(payload, bodySize);
                break;
            case RdpRdpsnd.MsgSetVolume:
                // 本端不做远端音量控制,读掉即可。
                break;
            case RdpRdpsnd.MsgSetPitch:
                break;
            case RdpRdpsnd.MsgClose:
                CloseStream();
                break;
            default:
                // 加密/UDP 变体等本端不支持,静默忽略。
                break;
        }
    }

    private void HandleFormats(byte[] pdu)
    {
        if (!RdpRdpsnd.TryParseServerFormats(pdu, out var formats) || formats is null)
        {
            LogBad("服务端格式表解析失败");
            return;
        }

        _serverVersion = formats.Version;
        _clientFormats = RdpRdpsnd.SelectClientFormats(formats.Formats);

        // 格式集变了:已打开的播放设备作废,下一条 WAVE 按新格式重开。
        CloseStream();
        _formatUpdatedSinceOpened = true;

        _send(RdpRdpsnd.BuildClientFormats(_clientFormats));
        if (_serverVersion >= RdpRdpsnd.ChannelVersionWin7)
            _send(RdpRdpsnd.BuildQualityMode());

        _log($"RDP rdpsnd 格式协商:服务端 {formats.Formats.Length} 种(版本 0x{formats.Version:X2}," +
            $"确认块 {formats.LastBlockConfirmed}),本端采用 {_clientFormats.Length} 种" +
            (_clientFormats.Length > 0 ? $",首选 {_clientFormats[0]}" : "(无兼容 PCM 格式,声音将被丢弃)"));
    }

    private void HandleTraining(byte[] pdu, int bodySize)
    {
        if (bodySize < 4 || pdu.Length < 8)
        {
            LogBad("TRAINING 长度不足");
            return;
        }

        _send(RdpRdpsnd.BuildTrainingConfirm(RdpRdpsnd.ReadU16(pdu, 4), RdpRdpsnd.ReadU16(pdu, 6)));
    }

    private void HandleWaveInfo(byte[] pdu, int bodySize)
    {
        // WAVE_INFO: wTimeStamp2 + wFormatNo2 + cBlockNo1 + bPad3 + 音频前 4 字节。
        if (bodySize < 8 || pdu.Length < 16)
        {
            LogBad("WAVE_INFO 长度不足");
            return;
        }

        var timeStamp = RdpRdpsnd.ReadU16(pdu, 4);
        var formatNo = RdpRdpsnd.ReadU16(pdu, 6);
        var blockNo = pdu[8];
        // 9..12 是 bPad
        Buffer.BlockCopy(pdu, 12, _waveFirstBytes, 0, 4);
        BeginWave(timeStamp, formatNo, blockNo, bodySize - 8);
        _expectingWave = true;
    }

    private void HandleWaveData(byte[] pdu)
    {
        _expectingWave = false;
        if (pdu.Length < 4)
        {
            LogBad("WAVE 续片不足 4 字节");
            return;
        }

        var size = _waveDataSize;
        if (size <= 0)
            return;

        // 续片的前 4 字节是占位,真正的内容是上一条 WAVE_INFO 末尾带来的那 4 个字节。
        var first = Math.Min(4, size);
        var audio = new byte[size];
        Buffer.BlockCopy(_waveFirstBytes, 0, audio, 0, first);

        var rest = size - first;
        if (rest > 0)
        {
            var available = Math.Min(rest, pdu.Length - 4);
            if (available > 0)
                Buffer.BlockCopy(pdu, 4, audio, first, available);
            if (available < rest)
                Array.Resize(ref audio, first + available);
        }

        TreatWave(audio, audio.Length);
    }

    private void HandleWave2(byte[] pdu, int bodySize)
    {
        // WAVE2: wTimeStamp2 + wFormatNo2 + cBlockNo1 + bPad3 + dwAudioTimeStamp4,后面紧跟音频。
        if (bodySize < 12 || pdu.Length < 16)
        {
            LogBad("WAVE2 长度不足");
            return;
        }

        var timeStamp = RdpRdpsnd.ReadU16(pdu, 4);
        var formatNo = RdpRdpsnd.ReadU16(pdu, 6);
        var blockNo = pdu[8];
        BeginWave(timeStamp, formatNo, blockNo, bodySize - 12);

        var length = Math.Min(bodySize - 12, pdu.Length - 16);
        if (length <= 0 || _waveUnplayable)
            return;

        var audio = new byte[length];
        Buffer.BlockCopy(pdu, 16, audio, 0, length);
        TreatWave(audio, length);
    }

    private void BeginWave(ushort timeStamp, ushort formatNo, byte blockNo, int dataSize)
    {
        _waveTimeStamp = timeStamp;
        _waveBlockNo = blockNo;
        _waveDataSize = dataSize;
        _waveArrivalMs = _clockMs();
        _waveUnplayable = false;

        if (formatNo >= _clientFormats.Length)
        {
            _waveUnplayable = true;
            LogBad($"服务端引用了未协商的格式号 {formatNo}(本端 {_clientFormats.Length} 种)");
            return;
        }

        if (!EnsureDeviceOpen(formatNo))
        {
            _waveUnplayable = true;
            LogBad($"打不开本机音频输出({_clientFormats[formatNo]})");
        }
    }

    private bool EnsureDeviceOpen(int formatNo)
    {
        if (_stream is not null && _openFormatNo == formatNo && !_formatUpdatedSinceOpened)
            return true;

        CloseStream();
        var format = _clientFormats[formatNo];
        var stream = _backend.Open((int)format.SamplesPerSec, format.Channels, format.BitsPerSample);
        if (stream is null)
            return false;

        _stream = stream;
        _openFormatNo = formatNo;
        _formatUpdatedSinceOpened = false;
        _playStarted = false;
        _playStartMs = 0;
        _totalPlayBytes = 0;
        _latencyMs = 0;
        return true;
    }

    private void CloseStream()
    {
        _openFormatNo = -1;
        _formatUpdatedSinceOpened = false;
        _playStarted = false;
        _totalPlayBytes = 0;
        _latencyMs = 0;

        var stream = _stream;
        _stream = null;
        if (stream is null)
            return;
        try
        {
            stream.Dispose();
        }
        catch
        {
            // 关闭播放设备失败不影响通道
        }
    }

    private void TreatWave(byte[] audio, int size)
    {
        if (_waveUnplayable || _openFormatNo < 0 || _openFormatNo >= _clientFormats.Length)
            return;

        // 第一条 WAVECONFIRM 立刻回:服务端用它测网络往返延迟。
        _send(RdpRdpsnd.BuildWaveConfirm(_waveTimeStamp, _waveBlockNo));

        var format = _clientFormats[_openFormatNo];
        var latency = 0;

        // 积压超限时只丢不播,但两条确认照发 —— 否则服务端的发送窗口会卡住。
        if (_stream is not null && !DetectOverrun(format, size))
        {
            latency = _stream.Write(audio, 0, size);
            if (latency >= 0)
            {
                _playedBytes += size;
                if (!_loggedPlayback)
                {
                    _loggedPlayback = true;
                    _log($"RDP rdpsnd 开始播放声音:{format},每块 {size} 字节");
                }
            }
            else
            {
                latency = 0;
            }
        }

        if (latency > 0)
            _latencyMs = latency;

        // 第二条 WAVECONFIRM 带时间戳推进量:服务端据此算实际渲染延迟。
        var elapsed = Math.Max(0, _clockMs() - _waveArrivalMs);
        var ts = (ushort)((_waveTimeStamp + elapsed + Math.Max(0, latency)) % TimestampModulus);
        _send(RdpRdpsnd.BuildWaveConfirm(ts, _waveBlockNo));
    }

    /// <summary>
    /// 积压保护(与 FreeRDP 同思路):老服务端不限制发送缓冲,暂停播放后客户端会越积越多。
    /// 估算当前排队时长,超过「本块时长×2 + max(延迟, 200ms)」就丢这一块。
    /// </summary>
    private bool DetectOverrun(RdpAudioFormat format, int size)
    {
        var bytesPerSecond = (long)format.Channels * format.BitsPerSample * format.SamplesPerSec / 8;
        if (bytesPerSecond <= 0 || size <= 0)
            return false;

        var duration = 1000.0 * size / bytesPerSecond;
        var totalDuration = 1000.0 * _totalPlayBytes / bytesPerSecond;
        var now = _clockMs();

        if (!_playStarted)
        {
            _playStarted = true;
            _playStartMs = now;
            _totalPlayBytes = size;
            return false;
        }

        var elapsed = now - _playStartMs;
        if (elapsed < 0 || elapsed > totalDuration + 10)
        {
            // 时钟回拨、欠载或静默了很久:重新起算。
            _playStartMs = now;
            _totalPlayBytes = size;
            return false;
        }

        var remaining = totalDuration - elapsed;
        var maxDuration = duration * 2 + Math.Max(_latencyMs, OverrunSlackMs);
        if (remaining + duration > maxDuration)
        {
            DroppedOverruns++;
            if (DroppedOverruns == 1)
                _log($"RDP rdpsnd 丢弃积压音频块(排队约 {remaining:F0}ms + 本块 {duration:F0}ms 超过上限 {maxDuration:F0}ms)");
            return true;
        }

        _totalPlayBytes += size;
        return false;
    }

    private void LogBad(string reason)
    {
        if (++_badPackets <= 3)
            _log($"RDP rdpsnd 丢弃异常报文: {reason}");
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        CloseStream();
    }
}
