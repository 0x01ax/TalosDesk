using System.IO;

namespace TalosDesk.Rdp;

/// <summary>服务端下发的一帧。</summary>
public sealed class RdpFrame
{
    /// <summary>true = FastPath(无 TPKT 头);false = 慢路径(整包 TPKT)。</summary>
    public required bool IsFastPath { get; init; }

    /// <summary>慢路径给完整 TPKT 包;快路径给去掉 fpOutputHeader 后的 fpOutputUpdates 字节。</summary>
    public required byte[] Payload { get; init; }
}

/// <summary>
/// 会话建立后服务端可能随时切到 FastPath 输出(首字节不再是 0x03),
/// 所以读帧不能只认 TPKT。这里用「先看首字节低 2 位」区分两条路:
///   0b11 = TPKT 版本 0x03,慢路径;0b00 = FASTPATH_OUTPUT_ACTION_FASTPATH,快路径。
/// 实测这台 Windows Server 只在客户端广告 FASTPATH_OUTPUT_SUPPORTED 后才开始画桌面,
/// 所以这条读路径是出画面的必经之路。
/// </summary>
public sealed class RdpFrameReader
{
    private readonly Stream _stream;
    private readonly byte[] _buffer = new byte[1 << 16];
    private int _start;
    private int _count;

    public RdpFrameReader(Stream stream) => _stream = stream;

    public int SlowPathFrames { get; private set; }

    public int FastPathFrames { get; private set; }

    public RdpFrame Read()
    {
        Ensure(2);
        var first = _buffer[_start];

        if ((first & 0x03) == 0x03)
            return ReadSlowPath();

        if ((first & 0x03) != 0x00)
            throw new RdpException($"无法识别的 RDP 帧首字节:0x{first:X2}");

        return ReadFastPath(first);
    }

    private RdpFrame ReadSlowPath()
    {
        Ensure(4);
        var length = (_buffer[_start + 2] << 8) | _buffer[_start + 3];
        if (length < 7)
            throw new RdpException($"TPKT 长度不合理:{length}");

        Ensure(length);
        var packet = new byte[length];
        Array.Copy(_buffer, _start, packet, 0, length);
        Consume(length);
        SlowPathFrames++;
        return new RdpFrame { IsFastPath = false, Payload = packet };
    }

    private RdpFrame ReadFastPath(byte header)
    {
        // fpOutputHeader: action(2 位) + reserved(4 位) + flags(2 位)。
        var flags = (header >> 6) & 0x03;
        if ((flags & 0x02) != 0)
            throw new RdpException("FastPath 帧被加密(FASTPATH_OUTPUT_ENCRYPTED),纯 TLS 方案下不该出现");

        var length1 = _buffer[_start + 1];
        int total, headerLength;
        if ((length1 & 0x80) != 0)
        {
            Ensure(3);
            total = ((length1 & 0x7F) << 8) | _buffer[_start + 2];
            headerLength = 3;
        }
        else
        {
            total = length1;
            headerLength = 2;
        }

        if (total <= headerLength)
            throw new RdpException($"FastPath 长度不合理:{total}");

        Ensure(total);
        var payload = new byte[total - headerLength];
        Array.Copy(_buffer, _start + headerLength, payload, 0, payload.Length);
        Consume(total);
        FastPathFrames++;
        return new RdpFrame { IsFastPath = true, Payload = payload };
    }

    private void Ensure(int need)
    {
        if (_count >= need)
            return;

        if (_start > 0)
        {
            Array.Copy(_buffer, _start, _buffer, 0, _count);
            _start = 0;
        }

        while (_count < need)
        {
            var read = _stream.Read(_buffer, _count, _buffer.Length - _count);
            if (read <= 0)
                throw new RdpException("服务端提前关闭了连接");
            _count += read;
        }
    }

    private void Consume(int count)
    {
        _start += count;
        _count -= count;
        if (_count == 0)
            _start = 0;
    }
}
