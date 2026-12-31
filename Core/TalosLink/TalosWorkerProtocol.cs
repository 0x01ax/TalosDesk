using System.Buffers.Binary;

namespace TalosDesk.TalosLink;

/// <summary>服务进程与桌面工作进程之间的本机管道消息类型。服务进程负责网络/认证/权限，工作进程负责捕获/编码/光标/输入。</summary>
internal enum TalosWorkerMessage : byte
{
    Hello = 1, Frame = 2, Cursor = 3, DesktopState = 4, ClipboardChanged = 5, Performance = 6, Log = 7,
    Configure = 10, StopPeer = 11, Ack = 12, Refresh = 13, KeyFrameRequest = 14, Permission = 15, ReleaseAll = 16, Input = 17, Resize = 18, Shutdown = 19,
}

/// <summary>本机管道帧格式：[1B 类型][4B 小端负载长度][负载]。管道为字节流，负载边界由长度字段保证。</summary>
internal static class TalosWorkerWire
{
    internal const int Version = 1;
    internal const int HeaderLength = 5;
    /// <summary>帧消息负载为 8 字节原生画幅前缀 + 最多 MaxPayload 的视频帧。</summary>
    internal const int MaxPayload = TalosWire.MaxPayload + 8;
    private const int CombinedLimit = 4096;

    internal static async Task SendAsync(Stream stream, TalosWorkerMessage type, byte[] payload, CancellationToken token)
    {
        if (payload.Length > MaxPayload) throw new InvalidDataException("工作进程消息过大");
        var header = new byte[HeaderLength];
        header[0] = (byte)type;
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1), payload.Length);
        if (payload.Length <= CombinedLimit)
        {
            var buffer = new byte[HeaderLength + payload.Length];
            header.CopyTo(buffer, 0);
            payload.CopyTo(buffer, HeaderLength);
            await stream.WriteAsync(buffer, token).ConfigureAwait(false);
        }
        else
        {
            await stream.WriteAsync(header, token).ConfigureAwait(false);
            await stream.WriteAsync(payload, token).ConfigureAwait(false);
        }
        // 不能 Flush：Windows 命名管道的 FlushFileBuffers 会阻塞到对端把数据读走；
        // 服务进程与工作进程各自先发首条消息（Configure/Hello）时双方同时卡在 Flush 形成死锁（5 秒超时后管道被丢弃、工作进程重建循环）。
    }

    /// <summary>读取一条完整消息；管道正常关闭返回 null，半条消息或非法长度抛异常使连接重建。</summary>
    internal static async Task<(TalosWorkerMessage Type, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken token)
    {
        var header = new byte[HeaderLength];
        var read = await ReadAtLeastAsync(stream, header, token).ConfigureAwait(false);
        if (read == 0) return null;
        if (read != HeaderLength) throw new EndOfStreamException("工作进程消息头不完整");
        if (header[0] < (byte)TalosWorkerMessage.Hello || header[0] > (byte)TalosWorkerMessage.Shutdown)
            throw new InvalidDataException("工作进程消息类型非法");
        var length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1));
        if (length < 0 || length > MaxPayload) throw new InvalidDataException("工作进程消息长度非法");
        if (length == 0) return ((TalosWorkerMessage)header[0], []);
        var payload = new byte[length];
        var body = await ReadAtLeastAsync(stream, payload, token).ConfigureAwait(false);
        if (body != length) throw new EndOfStreamException("工作进程消息体不完整");
        return ((TalosWorkerMessage)header[0], payload);
    }

    internal static string Clip(string text, int maxBytes)
    {
        if (text.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(text) <= maxBytes) return text;
        var builder = new System.Text.StringBuilder();
        var bytes = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            var size = rune.Utf8SequenceLength;
            if (bytes + size > maxBytes) break;
            builder.Append(rune.ToString()); bytes += size;
        }
        return builder.ToString();
    }

    private static async Task<int> ReadAtLeastAsync(Stream stream, byte[] buffer, CancellationToken token)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), token).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
        }
        return total;
    }
}

/// <summary>工作进程启动握手：上报协议版本、所在会话、进程与首个显示器信息（显示器暂不可得时尺寸为 0）。</summary>
internal sealed record TalosWorkerHello(int Version, int SessionId, int Pid, string MonitorId, string Name, int Width, int Height)
{
    internal byte[] Pack() => TalosWire.Pack(w =>
    {
        w.Write(Version); w.Write(SessionId); w.Write(Pid);
        TalosWire.Text(w, MonitorId); TalosWire.Text(w, Name);
        w.Write(Width); w.Write(Height);
    });

    internal static TalosWorkerHello Parse(byte[] data)
    {
        using var r = TalosWire.Reader(data);
        var version = r.ReadInt32(); var session = r.ReadInt32(); var pid = r.ReadInt32();
        var monitorId = TalosWire.ReadText(r, 256); var name = TalosWire.ReadText(r, 256);
        var width = r.ReadInt32(); var height = r.ReadInt32();
        TalosWire.End(r);
        if (version != TalosWorkerWire.Version || session < 0 || pid < 0 || width < 0 || height < 0)
            throw new InvalidDataException("工作进程握手非法");
        return new(version, session, pid, monitorId, name, width, height);
    }
}

/// <summary>服务进程下发给工作进程的对端会话参数：对端解码能力、质量档位、最小视频代次与权限快照。</summary>
internal sealed record TalosWorkerConfigure(int Width, int Height, int FramesPerSecond, bool CanDecodeH264,
    TalosQuality Quality, TalosRoute Route, int MinGeneration, string MonitorId, TalosMode Mode, int PermissionEpoch, bool Clipboard)
{
    internal byte[] Pack() => TalosWire.Pack(w =>
    {
        w.Write(Width); w.Write(Height); w.Write(FramesPerSecond); w.Write(CanDecodeH264);
        w.Write((int)Quality); w.Write((int)Route); w.Write(MinGeneration); TalosWire.Text(w, MonitorId);
        w.Write((byte)Mode); w.Write(PermissionEpoch); w.Write(Clipboard);
    });

    internal static TalosWorkerConfigure Parse(byte[] data)
    {
        using var r = TalosWire.Reader(data);
        var width = r.ReadInt32(); var height = r.ReadInt32(); var fps = r.ReadInt32(); var canDecode = r.ReadBoolean();
        var quality = (TalosQuality)r.ReadInt32(); var route = (TalosRoute)r.ReadInt32();
        var minGeneration = r.ReadInt32(); var monitorId = TalosWire.ReadText(r, 256);
        var mode = TalosWire.Mode(r.ReadByte()); var epoch = r.ReadInt32(); var clipboard = r.ReadBoolean();
        TalosWire.End(r);
        if (width < 2 || height < 2 || fps is < 1 or > 240 || minGeneration < 0 || monitorId.Any(char.IsControl))
            throw new InvalidDataException("工作进程配置非法");
        if (!Enum.IsDefined(quality) || !Enum.IsDefined(route)) throw new InvalidDataException("工作进程配置非法");
        if (epoch < 1 || mode == TalosMode.View && clipboard) throw new InvalidDataException("工作进程权限非法");
        return new(width, height, fps, canDecode, quality, route, minGeneration, monitorId, mode, epoch, clipboard);
    }
}

internal sealed record TalosWorkerPermission(TalosMode Mode, int Epoch, bool Clipboard)
{
    internal byte[] Pack() => TalosWire.Pack(w => { w.Write((byte)Mode); w.Write(Epoch); w.Write(Clipboard); });

    internal static TalosWorkerPermission Parse(byte[] data)
    {
        using var r = TalosWire.Reader(data);
        var mode = TalosWire.Mode(r.ReadByte()); var epoch = r.ReadInt32(); var clipboard = r.ReadBoolean();
        TalosWire.End(r);
        if (epoch < 1 || mode == TalosMode.View && clipboard) throw new InvalidDataException("工作进程权限非法");
        return new(mode, epoch, clipboard);
    }
}

/// <summary>工作进程每秒上报的编码统计；服务进程据此刷新 TalosPerformance 与当前编码器状态。</summary>
internal sealed record TalosWorkerPerformance(int TargetRate, TalosCodec Codec, string EncoderBackend, string FallbackReason,
    int TargetBitrate, int Pending, long Captured, long Sent, long Bytes, long Replaced)
{
    internal byte[] Pack() => TalosWire.Pack(w =>
    {
        w.Write(TargetRate); w.Write((byte)Codec);
        TalosWire.Text(w, TalosWorkerWire.Clip(EncoderBackend, 512));
        TalosWire.Text(w, TalosWorkerWire.Clip(FallbackReason, 512));
        w.Write(TargetBitrate); w.Write(Pending); w.Write(Captured); w.Write(Sent); w.Write(Bytes); w.Write(Replaced);
    });

    internal static TalosWorkerPerformance Parse(byte[] data)
    {
        using var r = TalosWire.Reader(data);
        var rate = r.ReadInt32(); var codec = (TalosCodec)r.ReadByte();
        var backend = TalosWire.ReadText(r, 1024); var fallback = TalosWire.ReadText(r, 1024);
        var bitrate = r.ReadInt32(); var pending = r.ReadInt32();
        var captured = r.ReadInt64(); var sent = r.ReadInt64(); var bytes = r.ReadInt64(); var replaced = r.ReadInt64();
        TalosWire.End(r);
        if (rate is < 1 or > 240 || codec is not (TalosCodec.Bgra or TalosCodec.H264) || bitrate < 0 || pending < 0
            || captured < 0 || sent < 0 || bytes < 0 || replaced < 0)
            throw new InvalidDataException("工作进程统计非法");
        return new(rate, codec, backend, fallback, bitrate, pending, captured, sent, bytes, replaced);
    }
}

/// <summary>服务进程转发给工作进程的输入消息：负载为 [1B 报文类型][4B epoch][与原线上消息一致的字段]。</summary>
internal static class TalosWorkerInput
{
    internal static byte[] Pack(TalosPacket type, int epoch, Action<BinaryWriter> fields) =>
        TalosWire.Pack(w => { w.Write((byte)type); w.Write(epoch); fields(w); });
}

/// <summary>工作进程发往服务进程的编码帧：负载为 [4B 原生宽][4B 原生高][完整 TalosVideoFrame 字节]。</summary>
internal static class TalosWorkerFrame
{
    internal const int PrefixLength = 8;

    /// <summary>把编码结果拼成一条帧消息负载；保留完整 TalosVideoFrame 位于偏移 8，服务进程转发时零拷贝发送。</summary>
    internal static byte[] Pack(TalosVideoFrame frame, int nativeWidth, int nativeHeight)
    {
        var payload = new byte[PrefixLength + TalosVideoFrame.HeaderLength + frame.Payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(payload, nativeWidth);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4), nativeHeight);
        var header = payload.AsSpan(PrefixLength);
        header[0] = (byte)frame.Codec;
        BinaryPrimitives.WriteInt32LittleEndian(header[1..], frame.Generation);
        BinaryPrimitives.WriteInt64LittleEndian(header[5..], frame.Sequence);
        BinaryPrimitives.WriteInt64LittleEndian(header[13..], frame.CapturedMicroseconds);
        BinaryPrimitives.WriteInt32LittleEndian(header[21..], frame.Width);
        BinaryPrimitives.WriteInt32LittleEndian(header[25..], frame.Height);
        header[29] = (byte)(frame.KeyFrame ? 1 : 0);
        header[30] = 1; header[31] = 1; // BT.709，limited；与 TalosVideoFrame.Pack 一致。
        BinaryPrimitives.WriteInt32LittleEndian(header[32..], frame.Payload.Length);
        frame.Payload.CopyTo(payload, PrefixLength + TalosVideoFrame.HeaderLength);
        return payload;
    }

    internal static (int NativeWidth, int NativeHeight, TalosCodec Codec, int Generation, long Sequence, int Width, int Height, bool KeyFrame, int PayloadLength) ReadHeader(byte[] payload)
    {
        if (payload.Length < PrefixLength + TalosVideoFrame.HeaderLength) throw new InvalidDataException("工作进程视频帧不完整");
        var nativeWidth = BinaryPrimitives.ReadInt32LittleEndian(payload);
        var nativeHeight = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4));
        var frame = payload.AsSpan(PrefixLength);
        var codec = (TalosCodec)frame[0];
        var generation = BinaryPrimitives.ReadInt32LittleEndian(frame[1..]);
        var sequence = BinaryPrimitives.ReadInt64LittleEndian(frame[5..]);
        var width = BinaryPrimitives.ReadInt32LittleEndian(frame[21..]);
        var height = BinaryPrimitives.ReadInt32LittleEndian(frame[25..]);
        var key = frame[29];
        var payloadLength = BinaryPrimitives.ReadInt32LittleEndian(frame[32..]);
        TalosFrames.ValidateSize(width, height);
        if (nativeWidth < 2 || nativeHeight < 2 || nativeWidth > TalosFrames.MaxDimension || nativeHeight > TalosFrames.MaxDimension
            || (long)nativeWidth * nativeHeight > TalosFrames.MaxPixels
            || codec is not (TalosCodec.Bgra or TalosCodec.H264) || generation < 1 || sequence < 1 || key > 1
            || payloadLength < 1 || payloadLength != payload.Length - PrefixLength - TalosVideoFrame.HeaderLength
            || codec == TalosCodec.H264 && ((width | height) & 1) != 0)
            throw new InvalidDataException("工作进程视频帧字段非法");
        return (nativeWidth, nativeHeight, codec, generation, sequence, width, height, key == 1, payloadLength);
    }
}
