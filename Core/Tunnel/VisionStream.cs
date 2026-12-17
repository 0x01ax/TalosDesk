using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.Tunnel;

/// <summary>
/// VLESS 的 xtls-rprx-vision 流控 —— 客户端那一半。
///
/// 【它在做什么】vision 把内层流量切成「块」再塞进外层 TLS:
/// 每块 = 可选的一次性 UUID(只有首块有) + 1 字节命令 + 2 字节内容长度 + 2 字节填充长度
/// + 内容 + 零填充。填充把内层 TLS 记录的尺寸抹平,让外层看到的记录长度不再等于内层
/// 真实长度 —— 这正是 TLS-in-TLS 最容易被认出来的那个特征。
/// 内层一旦完成握手(或发现里面根本不是 TLS),双方就停止打块,恢复成裸字节。
///
/// 【为什么读方向必须实现「直连」】参考实现在内层协商到 TLS 1.3 时会切 splice:
/// 服务端直接把目标站点的字节写进 TCP,不再过外层 TLS。客户端不跟着切,就会把裸字节
/// 当成 TLS 记录去解,表现为「握手成功、数据全是乱的」。切的时候还要顺手让外层别发
/// close_notify —— 那条 TLS 会话已经名存实亡,再发就是脏记录。
///
/// 【为什么写方向不切】协议允许单向切:我们始终留在外层 TLS 里,只发命令 0/1。
/// 服务端的上行解析认「填充结束」这条命令,而少一个「撕掉加密层」的分支就少一处
/// 只能靠真机撞出来的错。代价是上行的最后一点流量没被直连加速。
///
/// 【为什么先吃掉响应头】服务端把 VLESS 响应头(version + 附加项长度)写在 vision 块
/// 之前,而且常常和第一块落在同一条记录里。先按字节吃掉它,vision 首块才会以 UUID 开头。
///
/// 【请求头里的 flow 必须声明】服务端只认「账号配了 vision 且请求也声明了 vision」;
/// 只声明一半会被当成伪装流量回落到网站:握手成功,但一个字节的数据都没有。
/// </summary>
internal sealed class VisionStream : Stream
{
    private const byte CommandContinue = 0x00;
    private const byte CommandEnd = 0x01;
    private const byte CommandDirect = 0x02;

    private const int UuidLength = 16;

    /// <summary>参考实现里一个 buf 的大小:块头 + 内容 + 填充被夹在它之内。</summary>
    private const int BlockRoom = 2048;

    /// <summary>块头的最大长度(UUID 16 + 命令 1 + 两个长度 4),参考实现用 21 做预留。</summary>
    private const int BlockHeaderRoom = 21;

    /// <summary>参考实现的默认 testseed:短内容走「长填充」(900 到 1400),其余 0 到 255。</summary>
    private const int LongPaddingBelow = 900;
    private const int LongPaddingSpread = 500;
    private const int LongPaddingBase = 900;
    private const int ShortPaddingSpread = 256;

    /// <summary>内容长度在块头里占两个字节,单块装不下就得切开。</summary>
    private const int MaxContent = 16384;

    private readonly Stream _outer;
    private readonly Stream? _raw;
    private readonly byte[] _uuid;
    private readonly object _gate = new();
    private readonly MemoryStream _readyBuffer = new();
    private readonly byte[] _incoming = new byte[16384];

    private byte[] _ready = Array.Empty<byte>();
    private int _readyLength;
    private int _readyAt;

    // 内层 TLS 识别(参考实现的 XtlsFilterTls):只用来判断「里面是不是 TLS 1.2+」。
    private int _filterRemaining = 8;
    private bool _isTls;
    private bool _isTls12OrAbove;

    // 写方向状态
    private bool _writePadding = true;
    private bool _uuidSent;

    // 读方向状态(参考实现的 XtlsUnpadding)
    private bool _readClosed;
    private bool _readDirect;
    private bool _readPadding = true;
    private bool _headerConsumed;
    private bool _disposed;
    private int _remainingCommand = -1;
    private int _remainingContent = -1;
    private int _remainingPadding = -1;
    private int _currentCommand;

    public VisionStream(Stream outer, Stream? raw, byte[] uuid)
    {
        _outer = outer;
        _raw = raw;
        _uuid = uuid;
    }

    /// <summary>
    /// 请求头里的附加项:protobuf <c>Addons{ flow = "xtls-rprx-vision" }</c>
    /// 前面再挂一个长度字节(VLESS 的附加项是按长度前缀写的)。
    /// </summary>
    internal static byte[] RequestAddons { get; } = BuildRequestAddons();

    /// <summary>已经切到裸字节直连(读方向)。诊断与测试用。</summary>
    internal bool SwitchedToDirect => _readDirect;

    public override bool CanRead => !_disposed;
    public override bool CanSeek => false;
    public override bool CanWrite => !_disposed;
    public override long Length => throw new NotSupportedException();

    public override long Position
    {
        get => throw new NotSupportedException();
        set => throw new NotSupportedException();
    }

    public override void Flush() => _outer.Flush();

    public override Task FlushAsync(CancellationToken ct) => _outer.FlushAsync(ct);

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        if (buffer.Length == 0)
            return 0;

        while (_readyAt >= _readyLength)
        {
            if (_readClosed)
                return 0;

            if (_readDirect)
            {
                if (_raw is null)
                    throw new TunnelException("vision 需要直连,但这条连路拿不到裸 TCP");

                var direct = _raw.Read(buffer);
                if (direct == 0)
                    _readClosed = true;
                return direct;
            }

            Fill();
        }

        var take = Math.Min(buffer.Length, _readyLength - _readyAt);
        _ready.AsSpan(_readyAt, take).CopyTo(buffer);
        _readyAt += take;
        return take;
    }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled<int>(ct);

        // 与记录层同样的取舍:取消不了已经阻塞在 socket 上的 Read,靠调用方 Dispose 顶出来。
        return new ValueTask<int>(Task.Run(() => Read(buffer.Span), CancellationToken.None));
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            var take = Math.Min(buffer.Length, MaxContent);
            lock (_gate)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);

                if (_writePadding)
                {
                    FilterTls(buffer[..take]);
                    var frame = Frame(buffer[..take], NextWriteCommand(buffer[..take]));
                    _outer.Write(frame, 0, frame.Length);
                }
                else
                {
                    _outer.Write(buffer[..take]);
                }
            }

            buffer = buffer[take..];
        }
    }

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested)
            return ValueTask.FromCanceled(ct);

        return new ValueTask(Task.Run(() => Write(buffer.Span), CancellationToken.None));
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
        WriteAsync(buffer.AsMemory(offset, count), ct).AsTask();

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing && !_disposed)
        {
            _disposed = true;
            try { _outer.Dispose(); } catch (Exception) { /* 已经断了 */ }
        }

        base.Dispose(disposing);
    }

    private static byte[] BuildRequestAddons()
    {
        // Addons 是单字段的 protobuf 消息:0A <len> "xtls-rprx-vision"。
        const string Flow = "xtls-rprx-vision";
        var message = new byte[2 + Flow.Length];
        message[0] = 0x0A;
        message[1] = (byte)Flow.Length;
        Encoding.ASCII.GetBytes(Flow, 0, Flow.Length, message, 2);

        var addons = new byte[1 + message.Length];
        addons[0] = (byte)message.Length;
        message.CopyTo(addons, 1);
        return addons;
    }

    /// <summary>读一块外层数据,吃掉响应头、解掉填充,把结果放进 <see cref="_ready"/>。</summary>
    private void Fill()
    {
        if (!_headerConsumed)
        {
            ConsumeResponseHeader();
            _headerConsumed = true;
        }

        var got = _outer.Read(_incoming, 0, _incoming.Length);
        if (got == 0)
        {
            _readClosed = true;
            return;
        }

        _readyBuffer.SetLength(0);
        var source = _incoming.AsSpan(0, got);

        lock (_gate)
        {
            if (_readPadding)
            {
                Unpad(source, _readyBuffer);

                // 只有还没认出内层协议时才看:判断出来就不再逐个包"读"了。
                var unpadded = _readyBuffer.GetBuffer().AsSpan(0, (int)_readyBuffer.Length);
                FilterTls(unpadded);
            }
            else
            {
                _readyBuffer.Write(source);
            }
        }

        _ready = _readyBuffer.GetBuffer();
        _readyLength = (int)_readyBuffer.Length;
        _readyAt = 0;
    }

    /// <summary>
    /// 吃掉 VLESS 响应头。vision 节点上它一定存在:参考实现的客户端也是先解它再解填充,
    /// 不认这 2 个字节,首块就会被当成「不以 UUID 开头」而整段透传。
    /// </summary>
    private void ConsumeResponseHeader()
    {
        Span<byte> head = stackalloc byte[2];
        FillExactly(head);

        if (head[0] != 0)
            throw new TunnelException($"vision:对端回的不是 VLESS 响应头(首字节 0x{head[0]:X2})");

        var addons = head[1];
        if (addons > 0)
            FillExactly(new byte[addons]);
    }

    /// <summary>
    /// 从外层流里填满一段缓冲。名字不能叫 ReadExactly —— 那会遮住 Stream 的同名成员,
    /// 而本项目把这类警告当成错误处理。
    /// </summary>
    private void FillExactly(Span<byte> target)
    {
        var at = 0;
        while (at < target.Length)
        {
            var read = _outer.Read(target[at..]);
            if (read == 0)
                throw new TunnelException("vision:等响应头时连接被关闭");
            at += read;
        }
    }

    /// <summary>下一条命令:填充到此结束(1),还是后面还有块(0)。</summary>
    private byte NextWriteCommand(ReadOnlySpan<byte> content)
    {
        // 内层握手结束。这一块之后就不再打帧 —— 参考实现在这里还能直接切 splice,
        // 我们保守留在外层 TLS 里。
        if (_isTls && content.Length >= 6 && IsApplicationData(content) && IsCompleteRecord(content))
        {
            _writePadding = false;
            return CommandEnd;
        }

        // 认不出是 TLS(内层是明文 HTTP 之类):过滤够次数就收尾,别一直打块。
        if (!_isTls12OrAbove && _filterRemaining <= 1)
        {
            _writePadding = false;
            return CommandEnd;
        }

        return CommandContinue;
    }

    /// <summary>
    /// 组一块:[UUID(仅首块)][命令][内容长度][填充长度][内容][零填充]。
    /// </summary>
    private byte[] Frame(ReadOnlySpan<byte> content, byte command)
    {
        var padding = PaddingLength(content.Length);
        var size = (_uuidSent ? 0 : UuidLength) + 5 + content.Length + padding;
        var frame = new byte[size];

        var at = 0;
        if (!_uuidSent)
        {
            _uuid.CopyTo(frame, 0);
            at = UuidLength;
            _uuidSent = true;
        }

        frame[at++] = command;
        frame[at++] = (byte)(content.Length >> 8);
        frame[at++] = (byte)content.Length;
        frame[at++] = (byte)(padding >> 8);
        frame[at++] = (byte)padding;
        content.CopyTo(frame.AsSpan(at));

        // 尾部保持 0:参考实现的填充就是「Extend 出来的空白」。
        return frame;
    }

    /// <summary>填充长度:握手期把块整体补到 900 字节以上,应用数据期随机 0 到 255。</summary>
    private int PaddingLength(int contentLength)
    {
        var padding = contentLength < LongPaddingBelow && _isTls
            ? RandomNumberGenerator.GetInt32(LongPaddingSpread) + LongPaddingBase - contentLength
            : RandomNumberGenerator.GetInt32(ShortPaddingSpread);

        // 块头 + 内容 + 填充要装进 2048;内容本身就比这大时不填充(参考实现在同样的位置截断)。
        var room = BlockRoom - BlockHeaderRoom - contentLength;
        if (padding > room)
            padding = Math.Max(0, room);

        return padding;
    }

    /// <summary>解填充:把 vision 块拆成裸字节,必要时切到直连。</summary>
    private void Unpad(ReadOnlySpan<byte> data, MemoryStream output)
    {
        if (_remainingCommand < 0 && _remainingContent < 0 && _remainingPadding < 0)
        {
            if (data.Length < BlockHeaderRoom || !data[..UuidLength].SequenceEqual(_uuid))
            {
                // 对端没按 vision 打帧:原样透传,由上层自己判断(空会话就是这样结束的)。
                output.Write(data);
                return;
            }

            data = data[UuidLength..];
            _remainingCommand = 5;
        }

        while (data.Length > 0)
        {
            if (_remainingCommand > 0)
            {
                var value = data[0];
                data = data[1..];
                switch (_remainingCommand)
                {
                    case 5: _currentCommand = value; break;
                    case 4: _remainingContent = value << 8; break;
                    case 3: _remainingContent |= value; break;
                    case 2: _remainingPadding = value << 8; break;
                    case 1: _remainingPadding |= value; break;
                }

                _remainingCommand--;
            }
            else if (_remainingContent > 0)
            {
                var take = Math.Min(_remainingContent, data.Length);
                output.Write(data[..take]);
                data = data[take..];
                _remainingContent -= take;
            }
            else
            {
                var take = Math.Min(_remainingPadding, data.Length);
                data = data[take..];
                _remainingPadding -= take;
            }

            if (_remainingCommand > 0 || _remainingContent > 0 || _remainingPadding > 0)
                continue;   // 这一块还没处理完,等下一段

            if (_currentCommand == CommandContinue)
            {
                _remainingCommand = 5;   // 下一块紧跟着
                continue;
            }

            // 命令 1(填充结束)/ 2(填充结束且切直连):之后都是裸字节。
            _remainingCommand = -1;
            _remainingContent = -1;
            _remainingPadding = -1;
            if (_currentCommand == CommandDirect)
            {
                _readDirect = true;
                (_outer as Tls13RecordStream)?.SuppressCloseNotify();
            }

            if (data.Length > 0)
                output.Write(data);
            break;
        }

        // 还没解完就继续解;解完了就按最后那条命令决定后面还要不要解。
        if (_readDirect)
            _readPadding = false;
        else if (_remainingCommand > 0 || _remainingContent > 0 || _remainingPadding > 0
            || _currentCommand == CommandContinue)
            _readPadding = true;
        else
            _readPadding = false;
    }

    /// <summary>是不是内层 TLS 的应用数据记录(0x17 03 03)。</summary>
    private static bool IsApplicationData(ReadOnlySpan<byte> data) =>
        data[0] == 0x17 && data[1] == 0x03 && data[2] == 0x03;

    /// <summary>
    /// 这段字节是不是若干条完整的 TLS 应用数据记录。参考实现只在「完整」时才收尾填充,
    /// 否则半条记录被填充切开,对端就拼不回去了。
    /// </summary>
    private static bool IsCompleteRecord(ReadOnlySpan<byte> data)
    {
        var headerLeft = 5;
        var recordLength = 0;
        var at = 0;

        while (at < data.Length)
        {
            if (headerLeft > 0)
            {
                var value = data[at++];
                switch (headerLeft)
                {
                    case 5:
                        if (value != 0x17)
                            return false;
                        break;
                    case 4:
                        if (value != 0x03)
                            return false;
                        break;
                    case 3:
                        if (value != 0x03)
                            return false;
                        break;
                    case 2:
                        recordLength = value << 8;
                        break;
                    case 1:
                        recordLength |= value;
                        break;
                }

                headerLeft--;
            }
            else if (recordLength > 0)
            {
                if (data.Length - at < recordLength)
                    return false;

                at += recordLength;
                recordLength = 0;
                headerLeft = 5;
            }
            else
            {
                return false;
            }
        }

        return headerLeft == 5 && recordLength == 0;
    }

    /// <summary>
    /// 认内层协议:ServerHello 说明是 TLS 1.2+,ClientHello 只说明是 TLS。
    /// 判断出来就能知道填充该按「握手期」铺多长。
    /// </summary>
    private void FilterTls(ReadOnlySpan<byte> data)
    {
        if (_filterRemaining <= 0)
            return;

        _filterRemaining--;

        if (data.Length >= 6)
        {
            if (data[0] == 0x16 && data[1] == 0x03 && data[2] == 0x03 && data[5] == 0x02)
            {
                _isTls = true;
                _isTls12OrAbove = true;
                _filterRemaining = 0;
                return;
            }

            if (data[0] == 0x16 && data[1] == 0x03 && data[5] == 0x01)
                _isTls = true;
        }
    }
}
