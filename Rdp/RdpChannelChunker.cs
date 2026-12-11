using System.IO;

namespace TalosDesk.Rdp;

/// <summary>
/// 静态虚拟通道的分块与重组(MS-RDPBCGR 2.2.6.1.1 + 3.1.5.2.2)。
///
/// 每条静态通道(rdpdr / cliprdr / rdpsnd / drdynvc)的数据前面都有一层
/// 8 字节 CHANNEL_PDU_HEADER:<c>length</c> 是**整条数据**的总长(不是本片长度),
/// <c>flags</c> 里的 FIRST / LAST 说明这片的位子。超过分块上限就得拆开多条 MCS 报文发。
///
/// 上限从哪来:服务端在 Connect Response 的 SC_NET 里写 <c>channelChunkSize</c>,
/// 客户端往服务端发就按它拆(读不到按规范默认 1600)。服务端往客户端拆多少由本端
/// 广告的能力集定,但我们没广告虚拟通道能力集,它按默认 1600 拆 —— 收的一侧无所谓,
/// 重组器按 FIRST..LAST 攒,来多大一片都接得住。
///
/// SHOW_PROTOCOL(0x10)这一位是拿真实的系统自带远程桌面的报文对出来的:它在 CS_NET 里给 cliprdr 声明的是
/// <c>0xC0A00000</c>(含 CHANNEL_OPTION_SHOW_PROTOCOL 0x00200000),发出来的每一片 cliprdr 帧
/// 的 flags 都是 <b>0x13</b>(FIRST|LAST|SHOW_PROTOCOL);而 rdpdr/drdynvc 声明里没有这一位,
/// 它们发出来就是 0x03。我们过去声明了却从不打这一位,结果服务端能写给我们、我们发过去的
/// 报文 rdpclip 一条都不处理 —— 声明与帧上的位必须一致。
/// </summary>
public static class RdpChannelChunker
{
    /// <summary>CHANNEL_PDU_HEADER 的字节数(length 4 + flags 4)。</summary>
    public const int HeaderLength = 8;

    public const uint FlagFirst = 0x00000001;
    public const uint FlagLast = 0x00000002;

    /// <summary>与 CS_NET 的 CHANNEL_OPTION_SHOW_PROTOCOL(0x00200000)配套的那一位。</summary>
    public const uint FlagShowProtocol = 0x00000010;

    /// <summary>SC_NET 里读不到 channelChunkSize 时的规范默认值。</summary>
    public const uint DefaultChunkSize = 1600;

    /// <summary>一条重组缓冲的上限。对端把总长写歪了不该把内存吃光(剪贴板文本远不到这个量)。</summary>
    public const int MaxTotalLength = 32 * 1024 * 1024;

    /// <summary>
    /// 把一段通道数据拆成若干条「头 + 分片」。每片的 length 字段都填**整条数据的总长**,
    /// 这是规范要求的写法(服务端按它建重组缓冲,填成分片长度会让它按小缓冲收,后面越界)。
    /// 数据不超过一片时只出一条,头部的标志是 FIRST|LAST —— 和没分片时逐字节一致。
    /// <paramref name="showProtocol"/> 为真时每片再加 SHOW_PROTOCOL,与 CS_NET 里的声明对齐。
    /// </summary>
    public static List<byte[]> Split(byte[] payload, uint chunkSize, bool showProtocol = false)
    {
        var size = chunkSize is >= 1 and <= int.MaxValue ? (int)chunkSize : (int)DefaultChunkSize;
        var chunks = new List<byte[]>();
        var total = payload.Length;
        var extra = showProtocol ? FlagShowProtocol : 0u;

        // 空数据也要发一条:有些通道(比如能力协商的应答)本来就是零长载荷,
        // 不发的话对端等不到任何一片,状态机卡在原地。
        if (total == 0)
        {
            chunks.Add(BuildChunk(payload, 0, 0, 0, FlagFirst | FlagLast | extra));
            return chunks;
        }

        for (var offset = 0; offset < total;)
        {
            var take = Math.Min(size, total - offset);
            var flags = (offset == 0 ? FlagFirst : 0u) | (offset + take >= total ? FlagLast : 0u);
            chunks.Add(BuildChunk(payload, offset, take, (uint)total, flags | extra));
            offset += take;
        }

        return chunks;
    }

    /// <summary>整条数据一条发完(不分片)。短报文用的就是这条捷径。</summary>
    public static byte[] Wrap(byte[] payload, bool showProtocol = false)
    {
        var flags = FlagFirst | FlagLast | (showProtocol ? FlagShowProtocol : 0u);
        return BuildChunk(payload, 0, payload.Length, (uint)payload.Length, flags);
    }

    private static byte[] BuildChunk(byte[] payload, int offset, int length, uint total, uint flags)
    {
        var writer = new RdpWriter().UInt32(total).UInt32(flags);
        if (length > 0)
            writer.Raw(payload.AsSpan(offset, length));
        return writer.ToArray();
    }

    /// <summary>
    /// 从一条通道分片里读出头。<paramref name="data"/> 是剥掉 MCS 信封之后的字节,
    /// 含 8 字节头。<paramref name="body"/> 是这一片实际带来的数据(按剩余字节算,不看头部长度)。
    /// </summary>
    public static bool TryReadHeader(byte[] data, out uint total, out uint flags, out byte[] body)
    {
        total = 0;
        flags = 0;
        body = [];
        if (data.Length < HeaderLength)
            return false;

        total = (uint)(data[0] | (data[1] << 8) | (data[2] << 16) | (data[3] << 24));
        flags = (uint)(data[4] | (data[5] << 8) | (data[6] << 16) | (data[7] << 24));
        body = data[HeaderLength..];
        return true;
    }

    /// <summary>
    /// 接收侧的重组器:一条静态通道配一个,喂进分片就攒着,凑齐 LAST 把整条交出去。
    /// 只在接收线程上摸,不用加锁。
    /// </summary>
    public sealed class Assembler
    {
        private readonly MemoryStream _buffer = new();

        /// <summary>攒到一半的字节数。排查「服务端只发了首片」时用。</summary>
        public int Buffered => (int)_buffer.Length;

        /// <summary>喂一条通道分片(含 8 字节头)。返回 true 表示一条完整数据已经凑齐。</summary>
        public bool Push(byte[] chunk, out byte[] complete)
        {
            complete = [];
            if (!TryReadHeader(chunk, out var total, out var flags, out var body))
                return false;

            // 首片(或不分片)一律从头开始攒。丢掉中间的 CONTINUE 不会错乱,
            // 因为没有 FIRST 的半截数据本来就不该往上报。
            if ((flags & FlagFirst) != 0)
                _buffer.SetLength(0);

            if (_buffer.Length + body.Length > MaxTotalLength || total > MaxTotalLength)
            {
                Reset();
                return false;
            }

            _buffer.Write(body);

            if ((flags & FlagLast) == 0)
                return false;

            complete = _buffer.ToArray();
            _buffer.SetLength(0);
            return complete.Length > 0;
        }

        /// <summary>丢掉攒了一半的数据(会话重激活、通道要重来时用)。</summary>
        public void Reset() => _buffer.SetLength(0);
    }
}
