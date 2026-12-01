using System.Text;

namespace TalosDesk.Quic;

/// <summary>
/// QPACK(RFC 9204)的最小实现:只用静态表 + 字面量字段行,不开动态表。
///
/// 【为什么敢不做动态表】Hysteria2 的认证只有一次「一发一收」,总共几个头部。
/// 动态表要维护插入/驱逐/阻塞流三套状态,做了也省不下几十字节。
/// 动它的唯一动机是长连接上的大量请求 —— 隧道场景不存在这种情况。
/// </summary>
public static class Qpack
{
    /// <summary>RFC 9204 附录 A 静态表里本实现会碰到的项。其余索引一律当未知处理。</summary>
    private static readonly Dictionary<int, (string Name, string Value)> StaticTable = new()
    {
        [0] = (":authority", ""),
        [1] = (":path", "/"),
        [15] = (":method", "CONNECT"),
        [16] = (":method", "DELETE"),
        [17] = (":method", "GET"),
        [18] = (":method", "HEAD"),
        [19] = (":method", "OPTIONS"),
        [20] = (":method", "POST"),
        [21] = (":method", "PUT"),
        [22] = (":scheme", "http"),
        [23] = (":scheme", "https"),
        [24] = (":status", "103"),
        [25] = (":status", "200"),
        [26] = (":status", "304"),
        [27] = (":status", "404"),
        [28] = (":status", "503"),
    };

    /// <summary>把一组头部编成字段块。全部走「字面量名」形式,任何 QPACK 实现都认。</summary>
    public static byte[] Encode(IEnumerable<(string Name, string Value)> headers)
    {
        var writer = new QuicWriter(128);

        // 字段段前缀(RFC 9204 §4.5.1):Required Insert Count(8 位前缀)+ Delta Base(7 位前缀)。
        // 不用动态表时两项都是 0,但**必须写** —— QPACK 和 HPACK 的形态差别就在这里:
        // 少了这两个字节,对端会把第一个字段行的首字节当成 Required Insert Count,
        // 报的是 QPACK 解压失败(0x200),完全看不出是我们少写了前缀。
        writer.WriteByte(0);
        writer.WriteByte(0);

        foreach (var (name, value) in headers)
        {
            // 001 N H:字面量名 + 字面量值,N=0、H=0(不做 huffman)。
            // 首字节同时装着「名字长度」的低位,所以标志位必须和长度一起编码 ——
            // 先单独写 0x20 再写一个长度字节,解出来名字长度就是 0。
            WriteString(writer, name, prefixBits: 3, firstByteFlags: 0x20);
            WriteString(writer, value, prefixBits: 7);
        }

        return writer.ToArray();
    }

    /// <summary>解字段块。静态索引认得的给名字,不认得的给空名(值照给,调用方只挑自己关心的)。</summary>
    public static List<(string Name, string Value)> Decode(ReadOnlySpan<byte> block)
    {
        var result = new List<(string, string)>();
        var reader = new QuicReader(block);

        if (reader.IsEmpty)
            return result;

        // 先跳过字段段前缀。Required Insert Count 超高说明对端用了动态表,
        // 我们声明了容量 0,那种块本来就不该发给我们。
        _ = ReadPrefixed(ref reader, reader.ReadByte(), prefixBits: 8);
        _ = ReadPrefixed(ref reader, reader.ReadByte(), prefixBits: 7);   // S 位不在值里

        while (!reader.IsEmpty)
        {
            var first = reader.ReadByte();

            if ((first & 0x80) != 0)
            {
                // 索引字段行:1 T Index(6+)
                var index = (int)ReadPrefixed(ref reader, first, prefixBits: 6);
                result.Add(StaticTable.TryGetValue(index, out var entry) ? entry : ("", ""));
                continue;
            }

            if ((first & 0x40) != 0)
            {
                // 带名字引用的字面量:01 N T NameIndex(4+) + 值
                var index = (int)ReadPrefixed(ref reader, first, prefixBits: 4);
                var value = ReadString(ref reader, prefixBits: 7);
                var name = StaticTable.TryGetValue(index, out var entry) ? entry.Name : "";
                result.Add((name, value));
                continue;
            }

            if ((first & 0x20) != 0)
            {
                // 字面量名 + 字面量值:001 N H NameLen(3+) name value
                var nameLength = (int)ReadPrefixed(ref reader, first, prefixBits: 3);
                var name = Encoding.ASCII.GetString(reader.Take(nameLength));
                var value = ReadString(ref reader, prefixBits: 7);
                result.Add((name, value));
                continue;
            }

            // 剩下的是 post-base 形式(0001/0000),静态表实现里不会出现;跳不过就停。
            throw new QuicException($"QPACK:不支持的字段行表示 0x{first:X2}");
        }

        return result;
    }

    private static void WriteString(QuicWriter writer, string value, int prefixBits, byte firstByteFlags = 0)
    {
        var bytes = Encoding.ASCII.GetBytes(value);
        WritePrefixed(writer, (ulong)bytes.Length, prefixBits, firstByteFlags);
        writer.WriteBytes(bytes);
    }

    private static string ReadString(ref QuicReader reader, int prefixBits)
    {
        var first = reader.ReadByte();
        var huffman = (first & 0x80) != 0;
        var length = (int)ReadPrefixed(ref reader, first, prefixBits);
        var raw = reader.Take(length);

        if (!huffman)
            return Encoding.ASCII.GetString(raw);

        // 服务端(quic-go)会把值 Huffman 压缩。解不开就交空串而不是抛错:
        // 值解错本身不影响握手,只有 :status 被拿去判断认证结果。
        return DecodeHuffmanDigits(raw) ?? "";
    }

    /// <summary>
    /// HPACK Huffman( RFC 7541 附录 B )的「纯数字」子集。
    ///
    /// 【为什么只解数字】本客户端从响应里唯一要读懂的字节就是 :status(100~599),
    /// 它的字符集只有 '0'-'9'。把 257 个符号的完整码表背下来是几百行,
    /// 而背错一行就会静默解错 —— 只认数字时,解不了就明确返回 null。
    /// 数字码很短且容易核对:'0'/'1'/'2' = 5 位 0/1/2,'3'-'9' = 6 位 0x19~0x1F。
    /// </summary>
    private static string? DecodeHuffmanDigits(ReadOnlySpan<byte> raw)
    {
        var digits = new StringBuilder(raw.Length);
        var bits = 0;
        var count = 0;

        foreach (var b in raw)
        {
            for (var mask = 0x80; mask != 0; mask >>= 1)
            {
                bits = (bits << 1) | ((b & mask) != 0 ? 1 : 0);
                count++;

                // 全 1 不可能是任何数字码(数字码要么带 0 开头、要么是 011xxx),
                // 所以它只能是末尾填充 —— 攒着,最后统一校验。
                if (bits == (1 << count) - 1)
                {
                    if (count > 7)
                        return null;   // 填充最多 7 位

                    continue;
                }

                if (count == 5)
                {
                    if (bits <= 2)
                    {
                        digits.Append((char)('0' + bits));
                        bits = 0;
                        count = 0;
                    }
                    else if (bits is < 12 or > 15)
                    {
                        return null;   // 不是数字,也不是 6 位数字码的前缀
                    }
                }
                else if (count == 6)
                {
                    if (bits is < 0x19 or > 0x1F)
                        return null;

                    digits.Append((char)('0' + (bits - 0x19 + 3)));
                    bits = 0;
                    count = 0;
                }
                else if (count > 6)
                {
                    return null;
                }
            }
        }

        // 尾部剩下的只能是填充位,即全 1 且不超过 7 位 —— 否则就是解错了。
        if (count > 0 && bits != (1 << count) - 1)
            return null;

        return digits.ToString();
    }

    /// <summary>
    /// QPACK / HPACK 通用的「前缀整数」:高比特留给标志位,低位放值;
    /// 值放不下时低位填满、后续字节按 7 位一组成大端继续。
    /// </summary>
    private static void WritePrefixed(QuicWriter writer, ulong value, int prefixBits, byte firstByteFlags)
    {
        var maxPrefix = (1UL << prefixBits) - 1;
        if (value < maxPrefix)
        {
            writer.WriteByte((byte)(firstByteFlags | (byte)value));
            return;
        }

        writer.WriteByte((byte)(firstByteFlags | (byte)maxPrefix));
        value -= maxPrefix;
        while (value >= 128)
        {
            writer.WriteByte((byte)((value & 0x7F) | 0x80));
            value >>= 7;
        }

        writer.WriteByte((byte)value);
    }

    private static ulong ReadPrefixed(ref QuicReader reader, byte firstByte, int prefixBits)
    {
        var maxPrefix = (1UL << prefixBits) - 1;
        var value = (ulong)(firstByte & maxPrefix);
        if (value < maxPrefix)
            return value;

        var shift = 0;
        while (true)
        {
            var next = reader.ReadByte();
            value += (ulong)(next & 0x7F) << shift;
            if ((next & 0x80) == 0)
                return value;

            shift += 7;
            if (shift > 56)
                throw new QuicException("QPACK:前缀整数过长");
        }
    }
}

/// <summary>HTTP/3 的帧类型(RFC 9114 §7.2)。</summary>
public static class Http3FrameType
{
    public const ulong Data = 0x00;
    public const ulong Headers = 0x01;
    public const ulong Settings = 0x04;
    public const ulong GoAway = 0x07;
}

/// <summary>
/// QUIC 可变长整数(RFC 9000 §16)的首字节约定。
///
/// 【为什么单独抽出来】HTTP/3 帧头用的是这一套(2 位长度前缀),
/// 和 QPACK 的 7 位续字节是两种东西。它们在小数值上字节完全一致,
/// 所以类型能读对、长度一超过 63 就静默错位 —— 这正是以前那个
/// 「响应流提前结束」的真因。抽成函数是为了能被测试钉住。
/// </summary>
public static class Http3Varint
{
    /// <summary>首字节的 2 位前缀决定的续字节个数:0 / 1 / 3 / 7。</summary>
    public static int ExtraBytes(byte first) => (first >> 6) switch
    {
        0 => 0,
        1 => 1,
        2 => 3,
        _ => 7,
    };
}

/// <summary>Hysteria2 认证的返回。</summary>
public sealed class Http3Response
{
    public required int Status { get; init; }

    public required List<(string Name, string Value)> Headers { get; init; }

    public byte[] Body { get; init; } = Array.Empty<byte>();

    public string? Header(string name) =>
        Headers.Where(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(h => h.Value)
            .FirstOrDefault();
}

/// <summary>
/// 一个够用的 HTTP/3 客户端:发 SETTINGS 与 QPACK 流,再跑一次「请求 → 响应」。
///
/// 【为什么需要它】Hysteria2 的认证不走自定义帧,而是 QUIC 里的一个 HTTP/3 请求
/// (POST https://hysteria/auth)。不实现这一层就连不上服务器 —— 这不是可选项。
/// </summary>
public sealed class Http3Client
{
    private readonly QuicConnection _connection;

    public Http3Client(QuicConnection connection) => _connection = connection;

    /// <summary>建控制流与两条 QPACK 流。必须在第一个请求之前完成。</summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        // 控制流:流类型 0x00 + SETTINGS。
        var control = _connection.OpenUniStream();
        var settingsWriter = new QuicWriter(32);
        // QPACK 最大动态表容量 = 0(我们不支持动态表,如实声明)。
        settingsWriter.WriteVarint(0x01);
        settingsWriter.WriteVarint(0);
        // QPACK 阻塞流上限 = 0。
        settingsWriter.WriteVarint(0x07);
        settingsWriter.WriteVarint(0);

        var controlWriter = new QuicWriter(64);
        controlWriter.WriteVarint(0x00);
        controlWriter.WriteVarint(Http3FrameType.Settings);
        controlWriter.WriteVarint((ulong)settingsWriter.Length);
        controlWriter.WriteBytes(settingsWriter.Span);

        await control.WriteAsync(controlWriter.ToArray(), ct).ConfigureAwait(false);

        // QPACK 编码器流(0x02)与解码器流(0x03):内容为空即可 —— 容量为 0 时
        // 没有任何必须发的基础指令。
        var encoder = _connection.OpenUniStream();
        var encoderWriter = new QuicWriter(8);
        encoderWriter.WriteVarint(0x02);
        await encoder.WriteAsync(encoderWriter.ToArray(), ct).ConfigureAwait(false);

        var decoder = _connection.OpenUniStream();
        var decoderWriter = new QuicWriter(8);
        decoderWriter.WriteVarint(0x03);
        await decoder.WriteAsync(decoderWriter.ToArray(), ct).ConfigureAwait(false);
    }

    /// <summary>发一个请求并读完响应头(响应体按需再读)。</summary>
    public async Task<Http3Response> SendAsync(
        IReadOnlyList<(string Name, string Value)> headers,
        byte[]? body,
        CancellationToken ct)
    {
        var stream = _connection.OpenStream();

        var request = new QuicWriter(256);
        var block = Qpack.Encode(headers);
        request.WriteVarint(Http3FrameType.Headers);
        request.WriteVarint((ulong)block.Length);
        request.WriteBytes(block);

        if (body is { Length: > 0 })
        {
            request.WriteVarint(Http3FrameType.Data);
            request.WriteVarint((ulong)body.Length);
            request.WriteBytes(body);
        }

        await stream.WriteAsync(request.ToArray(), ct).ConfigureAwait(false);

        // 请求一次性发完就关发送半边:HTTP/3 服务端要看到 EOF 才把这次请求当成完整的。
        // 响应走的是同一条流的另一半,关发送不影响读。
        stream.CloseSend();

        var reader = new Http3FrameReader(stream);
        while (true)
        {
            var (type, length) = await reader.ReadFrameHeaderAsync(ct).ConfigureAwait(false);
            if (type == Http3FrameType.Headers)
            {
                var payload = await reader.ReadPayloadAsync(length, ct).ConfigureAwait(false);
                var decoded = Qpack.Decode(payload);
                var statusText = decoded
                    .Where(h => h.Name == ":status")
                    .Select(h => h.Value)
                    .FirstOrDefault();

                return new Http3Response
                {
                    // 解不出来就是 0,不抛 FormatException —— 认证失败的错得说人话。
                    Status = int.TryParse(statusText, out var status) ? status : 0,
                    Headers = decoded,
                };
            }

            // 除 HEADERS 之外的帧(SETTINGS 之类)在这里没有意义,直接跳过。
            await reader.SkipAsync(length, ct).ConfigureAwait(false);
        }
    }

    /// <summary>在 QUIC 流上按 HTTP/3 帧格式读数据。</summary>
    private sealed class Http3FrameReader
    {
        private readonly QuicStream _stream;
        private readonly byte[] _buffer = new byte[4096];
        private int _buffered;
        private int _position;

        public Http3FrameReader(QuicStream stream) => _stream = stream;

        public async Task<(ulong Type, ulong Length)> ReadFrameHeaderAsync(CancellationToken ct)
        {
            var type = await ReadVarintAsync(ct).ConfigureAwait(false);
            var length = await ReadVarintAsync(ct).ConfigureAwait(false);
            return (type, length);
        }

        public async Task<byte[]> ReadPayloadAsync(ulong length, CancellationToken ct)
        {
            if (length > 1 << 20)
                throw new QuicException($"HTTP/3 帧过大:{length}");

            var payload = new byte[(int)length];
            var filled = 0;
            while (filled < payload.Length)
            {
                if (_position >= _buffered)
                    await FillAsync(ct).ConfigureAwait(false);

                var chunk = Math.Min(payload.Length - filled, _buffered - _position);
                if (chunk <= 0)
                    throw new QuicException("HTTP/3 响应在帧中途结束");

                Buffer.BlockCopy(_buffer, _position, payload, filled, chunk);
                _position += chunk;
                filled += chunk;
            }

            return payload;
        }

        public async Task SkipAsync(ulong length, CancellationToken ct)
        {
            var remaining = (long)length;
            while (remaining > 0)
            {
                if (_position >= _buffered)
                    await FillAsync(ct).ConfigureAwait(false);

                var chunk = (int)Math.Min(remaining, _buffered - _position);
                _position += chunk;
                remaining -= chunk;
            }
        }

        private async Task<ulong> ReadVarintAsync(CancellationToken ct)
        {
            // HTTP/3 的帧头用的是 **QUIC varint**(首字节 2 个比特表示后面还跟几个字节),
            // 不是 QPACK 那种 7 位续字节。两者在值小于 64 时字节完全一样,
            // 所以帧类型能读对、长度一超过 63 就全错位 —— 表现成「响应流提前结束」。
            var first = await ReadByteAsync(ct).ConfigureAwait(false);

            var value = (ulong)(first & 0x3F);
            for (var i = 0; i < Http3Varint.ExtraBytes(first); i++)
                value = (value << 8) | await ReadByteAsync(ct).ConfigureAwait(false);

            return value;
        }

        private async Task<byte> ReadByteAsync(CancellationToken ct)
        {
            if (_position >= _buffered)
                await FillAsync(ct).ConfigureAwait(false);

            return _buffer[_position++];
        }

        private async Task FillAsync(CancellationToken ct)
        {
            _buffered = await _stream.ReadAsync(_buffer, ct).ConfigureAwait(false);
            _position = 0;

            if (_buffered == 0)
            {
                // 被 RESET 时把错误码带出来:HTTP/3 的 0x10D 是「请求不完整」,
                // 跟「服务端根本不要这条流」(0x100) 是两种完全不同的故障。
                var reset = _stream.ResetErrorCode;
                throw new QuicException(reset >= 0
                    ? $"HTTP/3 响应流提前结束(对端重置,错误码 0x{reset:X})"
                    : "HTTP/3 响应流提前结束");
            }
        }
    }
}
