using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TalosDesk.Net;

namespace TalosDesk.Ssh;

/// <summary>
/// 目录里的一条。大小和修改时间在部分服务端上可能是空的,所以给默认值。
/// </summary>
public sealed record SftpEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime Modified,
    bool IsSymbolicLink = false, uint Permissions = 0)
{
    public uint? UserId { get; init; }
    public uint? GroupId { get; init; }

    public string SizeText => IsDirectory ? "" : HumanSize(Size);

    /// <summary>权限位文本(四位八进制,如 0644);服务端没给权限位时为空串。</summary>
    public string ModeText => Permissions == 0 ? "" : SftpMode.Format(Permissions);

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}

/// <summary>有界文本读取结果。BytesRead 是实际从远端读取的 UTF-8 字节数。</summary>
public sealed record SftpTextContent(string Text, long BytesRead, long Length, bool Truncated)
{
    internal SftpTextSnapshot? Snapshot { get; init; }
}

internal sealed record SftpTextSnapshot(SftpClient Client, SftpEntry Entry, string Sha256);

/// <summary>视图持有的客户端上下文;generation 或 token 失效后必须丢弃 client。</summary>
internal sealed record SftpClientContext(SftpClient Client, int Generation, CancellationToken Token);

/// <summary>SFTP 应答里的错误码,带服务端原文。</summary>
public sealed class SftpException : Exception
{
    public SftpException(int code, string message) : base(message.Length == 0 ? Describe(code) : $"{Describe(code)}: {message}")
        => Code = code;

    public int Code { get; }

    private static string Describe(int code) => code switch
    {
        1 => "文件结束",
        2 => "文件不存在",
        3 => "权限不足",
        4 => "服务端失败",
        5 => "文件名不合法",
        8 => "不支持该操作",
        _ => $"SFTP 错误 {code}",
    };
}

/// <summary>服务端没有提供 SFTP 子系统。能力探测只把这一种失败视为 Unsupported。</summary>
public sealed class SftpSubsystemUnavailableException : SshException
{
    public SftpSubsystemUnavailableException(string message) : base(message) { }

    public SftpSubsystemUnavailableException(string message, EndpointIdentity endpoint, string serverVersion)
        : base(message)
    {
        Endpoint = endpoint;
        ServerVersion = serverVersion;
    }

    /// <summary>本次连接实际验证过的端点;能力缓存不得用连接参数猜一个身份。</summary>
    public EndpointIdentity? Endpoint { get; }

    public string ServerVersion { get; } = "";
}

/// <summary>
/// SFTP v3 客户端:自己开一条 SSH 连接,在上面开 session 通道并请求 sftp 子系统。
///
/// 为什么另开一条连接:一个传输层只允许一个读循环,SshConnection 的读线程已经把
/// 通道消息都收走了,再在同一个连接上开第二个通道就得改那套线程模型。
/// 另开一条的代价只是多一次认证,换来的是两条通道互不干扰。
///
/// 收发是严格一问一答的(请求-应答),所以所有公开方法都串行执行,单次传输
/// 的成本是 块数 × 往返时延。要跑满带宽得改成流水线,这一版先要正确。
/// </summary>
public sealed class SftpClient : IDisposable
{
    // 发布故障注入只供测试程序集使用,生产默认仍走原子的 File.Move。
    internal Action<string, string, bool> PublishLocalFile { get; set; } = File.Move;

    private const uint ChannelId = 1;
    private const uint LocalWindowSize = 2 * 1024 * 1024;
    private const uint LocalMaxPacket = 32 * 1024;
    private const int BlockSize = 32 * 1024;
    private const int MaxTextReadBytes = 64 * 1024;
    private const int MaxTextWriteBytes = 1024 * 1024;
    private const string LstatExtension = "lstat@openssh.com";
    private const string PosixRenameExtension = "posix-rename@openssh.com";
    private const string LinkExtension = "link@openssh.com";
    private const string HardlinkExtension = "hardlink@openssh.com";
    private const string CheckFileExtension = "check-file";
    private const string EmptySha256 = "E3B0C44298FC1C149AFBF4C8996FB92427AE41E4649B934CA495991B7852B855";
    private static readonly TimeSpan RequestIdleTimeout = TimeSpan.FromSeconds(30);

    // SFTP v3 包类型
    private const byte FxpInit = 1;
    private const byte FxpVersion = 2;
    private const byte FxpOpen = 3;
    private const byte FxpClose = 4;
    private const byte FxpRead = 5;
    private const byte FxpWrite = 6;
    private const byte FxpLstat = 7;
    private const byte FxpSetstat = 9;
    private const byte FxpOpendir = 11;
    private const byte FxpReaddir = 12;
    private const byte FxpRemove = 13;
    private const byte FxpMkdir = 14;
    private const byte FxpRmdir = 15;
    private const byte FxpRealpath = 16;
    private const byte FxpStat = 17;
    private const byte FxpRename = 18;
    private const byte FxpStatus = 101;
    private const byte FxpHandle = 102;
    private const byte FxpData = 103;
    private const byte FxpName = 104;
    private const byte FxpAttrs = 105;
    private const byte FxpExtended = 200;
    private const byte FxpExtendedReply = 201;

    private const uint OpenRead = 0x01;
    private const uint OpenWrite = 0x02;
    private const uint OpenCreate = 0x08;
    private const uint OpenTruncate = 0x10;
    private const uint OpenExclusive = 0x20;

    private readonly HostLink _link;
    private readonly SshTransport _transport;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _operationGate = new(1, 1);
    private readonly MemoryStream _inbox = new();
    private readonly HashSet<string> _extensions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _extensionData = new(StringComparer.Ordinal);
    private readonly TransferTicketStore _ticketStore;

    private long _remoteWindow;
    private uint _remoteMaxPacket = 32768;
    private uint _localWindowLeft = LocalWindowSize;
    private uint _remoteChannel;
    private uint _id;
    private volatile bool _closed;
    private int _disposeStarted;

    /// <summary>登录后的起始目录,由 REALPATH "." 得到。</summary>
    public string Home { get; private set; } = "/";

    /// <summary>本次连接已验证并绑定的端点身份,用于能力缓存和续传票据。</summary>
    public EndpointIdentity Endpoint => _transport.Endpoint
        ?? throw new InvalidOperationException("SFTP 端点尚未完成主机密钥验证");

    public string Negotiated => _transport.ServerVersion;

    /// <summary>服务端在 VERSION 应答里声明的 SFTP 扩展名。</summary>
    public IReadOnlySet<string> Extensions => _extensions;

    private SftpClient(HostLink link, SshTransport transport, Action<string>? log,
        TransferTicketStore ticketStore)
    {
        _link = link;
        _transport = transport;
        _log = log;
        _ticketStore = ticketStore;
    }

    /// <summary>连接 → 认证 → 开通道 → sftp 子系统 → 版本协商。同步,调用方放后台线程。</summary>
    public static SftpClient Open(SshConnectOptions options, Action<string>? log = null) =>
        Open(options, log, CancellationToken.None);

    public static SftpClient Open(SshConnectOptions options, Action<string>? log,
        CancellationToken token) => Open(options, log, token, TransferTicketStore.Shared);

    public static SftpClient Open(SshConnectOptions options, Action<string>? log,
        CancellationToken token, TransferTicketStore? ticketStore)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15));
        token = budget.Token;

        var (link, transport) = SshConnection.ConnectAuthenticated(options, _ => { }, log, token);
        var client = new SftpClient(link, transport, log, ticketStore ?? TransferTicketStore.Shared);
        try
        {
            client.OpenSubsystem(token);
            client.Negotiate(token);
            client.Home = client.RealPathCore(".", token);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- 通道 ----

    private void OpenSubsystem(CancellationToken token)
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(90)
            .String("session")
            .UInt32(ChannelId)
            .UInt32(LocalWindowSize)
            .UInt32(LocalMaxPacket)
            .ToArray(), token);

        while (true)
        {
            var message = _transport.ReadMessage(token);
            if (message.Length == 0)
                continue;

            switch (message[0])
            {
                case 91: // OPEN_CONFIRMATION
                {
                    var reader = new SshReader(message, 1);
                    reader.UInt32();
                    _remoteChannel = reader.UInt32();
                    _remoteWindow = reader.UInt32();
                    var maxPacket = reader.UInt32();
                    _remoteMaxPacket = maxPacket is > 0 and <= 1024 * 1024 ? maxPacket : 32768;
                    RequestSubsystem(token);
                    return;
                }

                case 92: // OPEN_FAILURE
                {
                    var reader = new SshReader(message, 1);
                    reader.UInt32();
                    var reason = reader.UInt32();
                    var description = reader.Text();
                    throw new SshException($"服务端拒绝打开 SFTP 通道: {description}(原因码 {reason})");
                }

                default:
                    Pump(message, token);
                    break;
            }
        }
    }

    private void RequestSubsystem(CancellationToken token)
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(98)
            .UInt32(_remoteChannel)
            .String("subsystem")
            .Bool(true)
            .String("sftp")
            .ToArray(), token);

        while (true)
        {
            var message = _transport.ReadMessage(token);
            if (message.Length == 0)
                continue;

            switch (message[0])
            {
                case 99: // CHANNEL_SUCCESS
                    return;
                case 100: // CHANNEL_FAILURE
                    throw new SftpSubsystemUnavailableException(
                        "服务端没有开启 sftp 子系统 —— 这台设备可能只是网络设备,不提供文件服务",
                        Endpoint, _transport.ServerVersion);
                default:
                    Pump(message, token);
                    break;
            }
        }
    }

    private void Negotiate(CancellationToken token)
    {
        lock (_gate)
        {
            SendSftp(new SshWriter().Byte(FxpInit).UInt32(3).ToArray(), token);

            while (true)
            {
                var packet = ReadSftpPacket(token);
                if (packet[0] != FxpVersion)
                    throw new SshException($"SFTP 协商期望 VERSION,收到类型 {packet[0]}");

                var version = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4));
                if (version < 3)
                    throw new SshException($"服务端 SFTP 版本过低: {version}");

                _extensions.Clear();
                _extensionData.Clear();
                var reader = new SshReader(packet, 5);
                while (reader.Remaining > 0)
                {
                    var name = reader.Text();
                    var value = reader.Text();
                    if (name.Length > 0)
                    {
                        _extensions.Add(name);
                        _extensionData[name] = value;
                    }
                }

                _log?.Invoke($"SFTP 就绪 版本={version} 通道={_remoteChannel} 扩展={_extensions.Count}");
                return;
            }
        }
    }

    // ---- 收 ----

    /// <summary>读一条 SSH 消息并处理通道层的杂项。只处理,不返回业务数据。</summary>
    private void Pump(byte[] message, CancellationToken token)
    {
        switch (message[0])
        {
            case 93: // WINDOW_ADJUST
            {
                var reader = new SshReader(message, 1);
                reader.UInt32();
                _remoteWindow += reader.UInt32();
                break;
            }

            case 94: // CHANNEL_DATA
            {
                var reader = new SshReader(message, 1);
                reader.UInt32();
                var data = reader.String();

                _inbox.Position = _inbox.Length;
                _inbox.Write(data, 0, data.Length);
                ReplenishWindow(data.Length, token);
                break;
            }

            case 95: // CHANNEL_EXTENDED_DATA:通常是 stderr,绝不能混进 SFTP 二进制流
            {
                var reader = new SshReader(message, 1);
                reader.UInt32();
                var dataType = reader.UInt32();
                var data = reader.String();
                ReplenishWindow(data.Length, token);
                _log?.Invoke($"SFTP 扩展通道数据 type={dataType} bytes={data.Length}(已忽略)");
                break;
            }

            case 96:
                _closed = true;
                throw new SshException("SFTP 通道被对端关闭(EOF)");

            case 97:
                _closed = true;
                throw new SshException("SFTP 通道已关闭");

            case 98: // CHANNEL_REQUEST:一般只有 exit-status,按需回一句就行
            {
                var reader = new SshReader(message, 1);
                reader.UInt32();
                reader.Text();
                if (reader.Bool())
                    _transport.WriteMessage(new SshWriter().Byte(99).UInt32(_remoteChannel).ToArray(), token);
                break;
            }

            default:
                break;
        }
    }

    private void ReplenishWindow(int consumed, CancellationToken token)
    {
        uint adjust;
        // 饱和扣减,防止对端超额发送导致 uint 下溢回绕。
        if ((uint)consumed >= _localWindowLeft)
            _localWindowLeft = 0;
        else
            _localWindowLeft -= (uint)consumed;
        if (_localWindowLeft >= LocalWindowSize / 2)
            return;
        adjust = LocalWindowSize - _localWindowLeft;
        _localWindowLeft = LocalWindowSize;

        try
        {
            _transport.WriteMessage(new SshWriter().Byte(93).UInt32(_remoteChannel).UInt32(adjust).ToArray(), token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
        {
            // 通道正在拆,不用补
        }
    }

    /// <summary>从 inbox 里切一条完整的 SFTP 包;不够一条就等更多数据。</summary>
    private bool TryTakePacket(out byte[] packet)
    {
        packet = Array.Empty<byte>();
        var buffer = _inbox.GetBuffer();
        var available = (int)_inbox.Length;
        if (available < 4)
            return false;

        var length = (int)BinaryPrimitives.ReadUInt32BigEndian(buffer.AsSpan(0, 4));
        if (length is <= 0 or > 8 * 1024 * 1024)
            throw new SshException($"SFTP 报文长度不合法: {length}");
        if (available < 4 + length)
            return false;

        packet = new byte[length];
        Buffer.BlockCopy(buffer, 4, packet, 0, length);

        var rest = available - 4 - length;
        Buffer.BlockCopy(buffer, 4 + length, buffer, 0, rest);
        _inbox.SetLength(rest);
        _inbox.Position = rest;
        return true;
    }

    private byte[] ReadSftpPacket(CancellationToken token)
    {
        while (true)
        {
            if (TryTakePacket(out var packet))
                return packet;

            var message = _transport.ReadMessage(token);
            if (message.Length > 0)
                Pump(message, token);
        }
    }

    // ---- 发 ----

    /// <summary>把一条 SFTP 包按对端窗口切片送出去。窗口不够就先读消息等它补。</summary>
    private void SendSftp(byte[] payload, CancellationToken token)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

        var offset = 0;
        while (offset < frame.Length)
        {
            if (_remoteWindow <= 0)
            {
                var message = _transport.ReadMessage(token);
                if (message.Length > 0)
                    Pump(message, token);
                continue;
            }

            var budget = (int)Math.Min(Math.Min(frame.Length - offset, _remoteMaxPacket), _remoteWindow);
            var chunk = new byte[budget];
            Buffer.BlockCopy(frame, offset, chunk, 0, budget);
            _transport.WriteMessage(new SshWriter().Byte(94).UInt32(_remoteChannel).String(chunk).ToArray(), token);
            _remoteWindow -= budget;
            offset += budget;
        }
    }

    // ---- 请求 ----

    /// <summary>发一条请求并等到同 id 的应答。STATUS 出错在这里统一抛。</summary>
    /// <param name="allowStatus">
    /// 读到 STATUS 就原样返回、不按错误处理。READDIR 读到头时正是用 STATUS(EOF) 收尾,
    /// 那是正常结束而不是失败。
    /// </param>
    private byte[] Call(uint id, byte[] request, CancellationToken token, bool allowStatus = false)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
        idle.CancelAfter(RequestIdleTimeout);
        var requestToken = idle.Token;

        try
        {
            lock (_gate)
            {
                SendSftp(request, requestToken);

                while (true)
                {
                    var packet = ReadSftpPacket(requestToken);
                    var type = packet[0];
                    if (type == FxpVersion)
                        continue;   // VERSION 不带 id,协商完才可能出现的重复包,丢掉
                    if (packet.Length < 5)
                        throw new SshException($"SFTP 应答过短: 类型 {type}");

                    var replyId = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4));
                    if (replyId != id)
                        continue;

                    if (type != FxpStatus || allowStatus)
                        return packet;

                    if (packet.Length < 9)
                        throw new SshException("SFTP STATUS 应答过短");

                    var code = (int)BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(5, 4));
                    if (code == 0)
                        return packet;

                    var description = packet.Length > 9 ? new SshReader(packet, 9).Text() : "";
                    throw new SftpException(code, description);
                }
            }
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
    }

    private byte[] Expect(uint id, byte[] request, byte type, string what, CancellationToken token)
    {
        var packet = Call(id, request, token);
        if (packet[0] != type)
            throw new SshException($"{what} 的应答类型不符: 期望 {type},收到 {packet[0]}");
        return packet;
    }

    // ---- 文件操作 ----

    public string RealPath(string path) => RealPath(path, CancellationToken.None);

    public string RealPath(string path, CancellationToken token) =>
        RunSerialized(() => RealPathCore(path, token), token);

    private string RealPathCore(string path, CancellationToken token)
    {
        var id = ++_id;
        var packet = Expect(id, new SshWriter().Byte(FxpRealpath).UInt32(id).String(path).ToArray(), FxpName, "REALPATH", token);

        var reader = new SshReader(packet, 5);
        var count = reader.UInt32();
        if (count == 0)
            throw new SshException("REALPATH 没有返回路径");

        // REALPATH 回来的是一条**完整路径**,不是 READDIR 里那种单个条目名。
        // OpenSSH 的 sftp-server 对 "." 直接回用户家目录("/root"),里面必然带分隔符 ——
        // 拿 ValidateEntryName 校验它就会被当成「名字里有路径分隔符」拒掉,
        // 表现是起始目录取不到、整台机器的文件面板都打不开。所以这里按路径校验。
        // 同理也不能再和入参 "." 拼一遍,否则起始目录成了 ".//root"。
        var name = reader.Text();
        reader.Text();   // longname(像 ls -l 那一行),同 ReadEntry:界面自己拼,不用它
        ReadAttributes(reader);
        if (name.Length == 0 || name[0] != '/')
            throw new SshException($"REALPATH 返回的不是绝对路径: {name}");
        return SafePath.CanonicalRemotePath(name, allowRoot: true);
    }

    /// <summary>列目录。顺序按名字排,目录在前。</summary>
    public IReadOnlyList<SftpEntry> ListDirectory(string path) => ListDirectory(path, CancellationToken.None);

    public IReadOnlyList<SftpEntry> ListDirectory(string path, CancellationToken token) =>
        RunSerialized(() => ListDirectoryCore(path, token), token);

    private IReadOnlyList<SftpEntry> ListDirectoryCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path, allowRoot: true);
        var id = ++_id;
        var handle = Expect(id, new SshWriter().Byte(FxpOpendir).UInt32(id).String(path).ToArray(), FxpHandle, "OPENDIR", token);

        var handleReader = new SshReader(handle, 5);
        var handleBlob = handleReader.String();
        var basePath = path == "/" ? "" : path.TrimEnd('/');

        var entries = new List<SftpEntry>();
        try
        {
            while (true)
            {
                var readId = ++_id;
                var packet = Call(readId, new SshWriter().Byte(FxpReaddir).UInt32(readId).String(handleBlob).ToArray(),
                    token, allowStatus: true);
                if (packet[0] == FxpStatus)
                {
                    if (packet.Length < 9)
                        throw new SshException("SFTP STATUS 应答过短");
                    var code = (int)BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(5, 4));
                    if (code == 1)
                        break;   // 只有 SSH_FX_EOF 才是 READDIR 的正常收尾
                    var description = packet.Length > 9 ? new SshReader(packet, 9).Text() : "";
                    throw new SftpException(code, description);
                }

                if (packet[0] != FxpName)
                    throw new SshException($"READDIR 的应答类型不符: {packet[0]}");

                var reader = new SshReader(packet, 5);
                var count = reader.UInt32();
                for (var i = 0; i < count; i++)
                {
                    var entry = ReadEntry(reader, basePath);
                    if (entry.Name is "." or "..")
                        continue;
                    entries.Add(entry);
                }
            }
        }
        finally
        {
            CloseHandle(handleBlob, token);
        }

        return entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// STAT(SSH_FXP_STAT,17):查一个路径的属性,跟随 symlink。不存在时返回 null(服务端回「文件不存在」),
    /// 续传前靠它判断对面已经有多少字节。
    /// </summary>
    public SftpEntry? Stat(string path) => Stat(path, CancellationToken.None);

    public SftpEntry? Stat(string path, CancellationToken token) =>
        RunSerialized(() => StatCore(path, token), token);

    private SftpEntry? StatCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path, allowRoot: true);
        var id = ++_id;
        byte[] packet;
        try
        {
            packet = Expect(id, new SshWriter().Byte(FxpStat).UInt32(id).String(path).ToArray(), FxpAttrs, "STAT", token);
        }
        catch (SftpException ex) when (ex.Code == 2)
        {
            return null;
        }

        var attributes = ReadAttributes(new SshReader(packet, 5));
        var trimmed = path.TrimEnd('/');
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        var directory = attributes.Permissions is { } mode && (mode & 0xF000) == 0x4000;
        return new SftpEntry(name, path, directory, attributes.Size ?? 0, attributes.Modified ?? DateTime.MinValue,
            false, attributes.Permissions ?? 0)
        { UserId = attributes.UserId, GroupId = attributes.GroupId };
    }

    /// <summary>
    /// LSTAT:不跟随远端 symlink。服务端声明了 lstat@openssh.com 扩展就用扩展,
    /// 否则用标准 SSH_FXP_LSTAT(7)—— OpenSSH 8.x/9.x 的 sftp-server 本就只实现标准 opcode、
    /// 不再声明该扩展,拿扩展是否存在当门槛会让所有读写操作在真机上直接失败。
    /// </summary>
    public SftpEntry? LStat(string path) => LStat(path, CancellationToken.None);

    public SftpEntry? LStat(string path, CancellationToken token) =>
        RunSerialized(() => LStatCore(path, token), token);

    private SftpEntry? LStatCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path, allowRoot: true);
        var id = ++_id;
        byte[] request = _extensions.Contains(LstatExtension)
            ? new SshWriter().Byte(FxpExtended).UInt32(id).String(LstatExtension).String(path).ToArray()
            : new SshWriter().Byte(FxpLstat).UInt32(id).String(path).ToArray();
        byte[] packet;
        try
        {
            packet = Expect(id, request, FxpAttrs, "LSTAT", token);
        }
        catch (SftpException ex) when (ex.Code == 2)
        {
            return null;
        }

        var attributes = ReadAttributes(new SshReader(packet, 5));
        var trimmed = path.TrimEnd('/');
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        var mode = attributes.Permissions ?? 0;
        var directory = (mode & 0xF000) == 0x4000;
        var symlink = (mode & 0xF000) == 0xA000;
        return new SftpEntry(name, path, directory, attributes.Size ?? 0,
            attributes.Modified ?? DateTime.MinValue, symlink, mode)
        { UserId = attributes.UserId, GroupId = attributes.GroupId };
    }

    private SftpEntry? RequireRemoteRegularFile(string path, CancellationToken token)
    {
        var info = LStatCore(path, token);
        if (info is null)
            return null;
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝远端符号链接: {path}");
        if (info.IsDirectory)
            throw new IOException($"远端目标是目录,不能作为文件传输: {path}");
        return info;
    }

    private void RequireExtension(string extension)
    {
        if (!_extensions.Contains(extension))
            throw new NotSupportedException($"服务端未声明 {extension},无法安全执行该文件操作");
    }

    /// <summary>
    /// 先 STAT 再流式读取文本,最多从远端取 64KiB。增量 Decoder 保证跨块 UTF-8 字符不被截坏。
    /// </summary>
    public SftpTextContent ReadText(string path) => ReadText(path, CancellationToken.None);

    public SftpTextContent ReadText(string path, CancellationToken token) =>
        RunSerialized(() => ReadTextCore(path, token), token);

    private SftpTextContent ReadTextCore(string path, CancellationToken token)
    {
        var info = LStatCore(path, token) ?? throw new SftpException(2, $"文件不存在: {path}");
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝读取远端符号链接: {path}");
        if (info.IsDirectory)
            throw new InvalidOperationException($"不能把目录当文本读取: {path}");

        var handle = OpenFile(path, OpenRead, "OPEN(读文本)", token);
        using var hash = CreateSha256();
        var decoder = Encoding.UTF8.GetDecoder();
        var text = new StringBuilder();
        var buffer = new byte[8192];
        var chars = new char[8192];
        long total = 0;
        try
        {
            while (total < MaxTextReadBytes)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, MaxTextReadBytes - total);
                byte[] chunk;
                try
                {
                    chunk = ReadChunk(handle, total, count, token);
                }
                catch (SftpException ex) when (ex.Code == 1)
                {
                    break;
                }
                if (chunk.Length == 0)
                    break;
                if (chunk.Length > count)
                    throw new SshException("服务端 READ 返回字节数超过请求上限");

                hash.AppendData(chunk);
                total += chunk.Length;
                var written = decoder.GetChars(chunk, 0, chunk.Length, chars, 0, flush: false);
                text.Append(chars, 0, written);
            }
        }
        finally
        {
            CloseHandle(handle, token);
        }

        // 截断点可能落在多字节字符中间;flush 只处理 Decoder 自己保留的不足字节。
        var pending = decoder.GetCharCount(Array.Empty<byte>(), 0, 0, flush: true);
        if (pending > 0)
        {
            var tail = new char[pending];
            decoder.GetChars(Array.Empty<byte>(), 0, 0, tail, 0, flush: true);
            text.Append(tail);
        }

        var length = Math.Max(0, info.Size);
        var truncated = length != total;
        var current = LStatCore(path, token);
        var snapshot = !truncated && SameTextMetadata(info, current)
            ? new SftpTextSnapshot(this, info, Sha256Hex(hash.GetHashAndReset())) : null;
        return new SftpTextContent(text.ToString(), total, length, truncated) { Snapshot = snapshot };
    }

    /// <summary>
    /// SETSTAT(SSH_FXP_SETSTAT,9) 改权限位。只带 SSH_FILEXFER_ATTR_PERMISSIONS(0x4),
    /// 不碰文件类型位、时间与属主;符号链接一律拒绝,免得跟着链接改到别处。
    /// </summary>
    public void SetPermissions(string path, uint mode) => SetPermissions(path, mode, CancellationToken.None);

    public void SetPermissions(string path, uint mode, CancellationToken token) =>
        RunSerialized(() => SetPermissionsCore(path, mode, token), token);

    private void SetPermissionsCore(string path, uint mode, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path);
        if (mode > 0xFFF)
            throw new ArgumentOutOfRangeException(nameof(mode), "权限只能是 0000-7777 的八进制数");

        var info = LStatCore(path, token) ?? throw new SftpException(2, $"路径不存在: {path}");
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝修改远端符号链接权限: {path}");

        var id = ++_id;
        var writer = new SshWriter().Byte(FxpSetstat).UInt32(id).String(path);
        writer.UInt32(0x4);
        writer.UInt32(mode);
        Call(id, writer.ToArray(), token);
    }

    /// <summary>
    /// 把文本整段写回远端已有文件(截断重写),UTF-8 编码,上限 1 MiB。
    /// 只接受已存在的普通文件:不新建、不跟随符号链接、不覆盖目录。
    /// </summary>
    public void WriteText(string path, string text) => WriteText(path, text, CancellationToken.None);

    public void WriteText(string path, string text, CancellationToken token) =>
        RunSerialized(() => WriteTextCore(path, text, ReadTextSnapshotCore(path, token), token), token);

    public void WriteText(string path, string text, SftpTextContent original,
        CancellationToken token = default) =>
        RunSerialized(() => WriteTextCore(path, text, original, token), token);

    private SftpTextContent ReadTextSnapshotCore(string path, CancellationToken token)
    {
        var info = LStatCore(path, token) ?? throw new SftpException(2, $"文件不存在: {path}");
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝读取远端符号链接: {path}");
        if (info.IsDirectory)
            throw new InvalidOperationException($"不能把目录当文本读取: {path}");
        var snapshot = new SftpTextSnapshot(this, info, ReadTextHash(path, info.Size, token));
        return new SftpTextContent("", info.Size, info.Size, false) { Snapshot = snapshot };
    }

    private void WriteTextCore(string path, string text, SftpTextContent original, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(original);
        var snapshot = original.Snapshot;
        if (original.Truncated || snapshot is null || snapshot.Client != this ||
            !string.Equals(SafePath.CanonicalRemotePath(path),
                SafePath.CanonicalRemotePath(snapshot.Entry.FullPath), StringComparison.Ordinal))
            throw new IOException("缺少完整的编辑快照,请重新读取文件后保存");
        var data = Encoding.UTF8.GetBytes(text);
        if (data.Length > MaxTextWriteBytes)
            throw new InvalidOperationException($"文本超过 {MaxTextWriteBytes / 1024} KiB 上限,不能写回远端");
        RequireExtension(PosixRenameExtension);
        VerifyTextSnapshot(path, snapshot, token);
        if (snapshot.Entry.Permissions == 0)
            throw new IOException("服务端未提供原文件权限,无法安全保存");

        var temp = SafePath.CombineRemote(RemoteParent(path), $".talos-edit-{Guid.NewGuid():N}.part");
        byte[]? handle = null;
        var created = false;
        var published = false;
        try
        {
            handle = OpenFile(temp, OpenWrite | OpenCreate | OpenExclusive,
                "OPEN(文本临时文件)", token, permissions: 0x180);
            created = true;
            var offset = 0;
            while (offset < data.Length)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(BlockSize, data.Length - offset);
                var id = ++_id;
                var writer = new SshWriter().Byte(FxpWrite).UInt32(id).String(handle);
                WriteUInt64(writer, (ulong)offset);
                writer.String(data.AsSpan(offset, count));
                Expect(id, writer.ToArray(), FxpStatus, "WRITE", token);
                offset += count;
            }
            var closing = handle;
            handle = null;
            CloseHandleStrict(closing, token);
            var uploaded = RequireRemoteRegularFile(temp, token)
                ?? throw new IOException("文本临时文件不存在");
            if (uploaded.Size != data.Length ||
                !HashesEqual(ReadTextHash(temp, data.Length, token), Sha256Hex(SHA256.HashData(data))))
                throw new IOException("文本临时文件校验失败");
            PreserveTextAttributes(temp, snapshot.Entry, uploaded, token);
            VerifyTextSnapshot(path, snapshot, token);
            // SFTP v3 无 compare-and-swap;这里只做乐观校验,随后原子替换。
            token.ThrowIfCancellationRequested();
            PosixRenameCore(temp, path, token);
            published = true;
        }
        finally
        {
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            if (handle is not null)
                CloseHandle(handle, cleanup.Token);
            if (created && !published)
                TryDeleteRemote(temp, cleanup.Token);
        }
    }

    private static bool SameTextMetadata(SftpEntry expected, SftpEntry? current) =>
        current is not null && !current.IsSymbolicLink && !current.IsDirectory &&
        expected.Size == current.Size && expected.Modified == current.Modified &&
        expected.Permissions == current.Permissions && expected.UserId == current.UserId &&
        expected.GroupId == current.GroupId;

    private void VerifyTextSnapshot(string path, SftpTextSnapshot snapshot, CancellationToken token)
    {
        if (!SameTextMetadata(snapshot.Entry, LStatCore(path, token)) ||
            !HashesEqual(snapshot.Sha256, ReadTextHash(path, snapshot.Entry.Size, token)) ||
            !SameTextMetadata(snapshot.Entry, LStatCore(path, token)))
            throw new IOException("远端文件已被修改,请重新读取后再保存");
    }

    private string ReadTextHash(string path, long length, CancellationToken token)
    {
        var handle = OpenFile(path, OpenRead, "OPEN(文本校验)", token);
        try
        {
            var hash = HashRemoteRange(handle, 0, length, token);
            EnsureRemoteEnd(handle, length, token);
            return hash;
        }
        finally
        {
            CloseHandle(handle, token);
        }
    }

    private void PreserveTextAttributes(string temp, SftpEntry source, SftpEntry uploaded,
        CancellationToken token)
    {
        var changeOwner = source.UserId is not null && source.GroupId is not null &&
            (source.UserId != uploaded.UserId || source.GroupId != uploaded.GroupId);
        var id = ++_id;
        var writer = new SshWriter().Byte(FxpSetstat).UInt32(id).String(temp).UInt32(changeOwner ? 0x6u : 0x4u);
        if (changeOwner)
            writer.UInt32(source.UserId!.Value).UInt32(source.GroupId!.Value);
        writer.UInt32(source.Permissions & 0xFFF);
        Call(id, writer.ToArray(), token);
        var saved = LStatCore(temp, token);
        if (saved is null || (saved.Permissions & 0xFFF) != (source.Permissions & 0xFFF) ||
            source.UserId != saved.UserId || source.GroupId != saved.GroupId)
            throw new IOException("无法保留原文件权限或属主,已取消保存");
    }

    public void CreateDirectory(string path) => CreateDirectory(path, CancellationToken.None);

    public void CreateDirectory(string path, CancellationToken token) =>
        RunSerialized(() => CreateDirectoryCore(path, token), token);

    private void CreateDirectoryCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path);
        var existing = LStatCore(path, token);
        if (existing is { IsSymbolicLink: true })
            throw new IOException($"拒绝在远端符号链接上创建目录: {path}");
        if (existing is { IsDirectory: true })
            throw new SftpException(4, $"目录已存在: {path}");

        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpMkdir).UInt32(id).String(path).UInt32(0).ToArray(), token);
    }

    public void DeleteFile(string path) => DeleteFile(path, CancellationToken.None);

    public void DeleteFile(string path, CancellationToken token) =>
        RunSerialized(() => DeleteFileCore(path, token), token);

    private void DeleteFileCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path);
        var info = LStatCore(path, token) ?? throw new SftpException(2, $"文件不存在: {path}");
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝删除远端符号链接: {path}");
        if (info.IsDirectory)
            throw new IOException($"这是目录,请使用删除目录: {path}");

        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpRemove).UInt32(id).String(path).ToArray(), token);
    }

    public void DeleteDirectory(string path) => DeleteDirectory(path, CancellationToken.None);

    public void DeleteDirectory(string path, CancellationToken token) =>
        RunSerialized(() => DeleteDirectoryCore(path, token), token);

    private void DeleteDirectoryCore(string path, CancellationToken token)
    {
        SafePath.ValidateRemotePath(path);
        var info = LStatCore(path, token) ?? throw new SftpException(2, $"目录不存在: {path}");
        if (info.IsSymbolicLink)
            throw new IOException($"拒绝删除远端符号链接: {path}");
        if (!info.IsDirectory)
            throw new IOException($"这不是目录: {path}");

        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpRmdir).UInt32(id).String(path).ToArray(), token);
    }

    public void Rename(string oldPath, string newPath) => Rename(oldPath, newPath, CancellationToken.None);

    public void Rename(string oldPath, string newPath, CancellationToken token) =>
        Rename(oldPath, newPath, token, overwrite: true);

    public void Rename(string oldPath, string newPath, CancellationToken token, bool overwrite) =>
        RunSerialized(() => RenameCore(oldPath, newPath, token, overwrite), token);

    private void RenameCore(string oldPath, string newPath, CancellationToken token, bool overwrite)
    {
        SafePath.ValidateRemotePath(oldPath);
        SafePath.ValidateRemotePath(newPath);
        var source = LStatCore(oldPath, token) ?? throw new SftpException(2, $"原路径不存在: {oldPath}");
        if (source.IsSymbolicLink)
            throw new IOException($"拒绝重命名远端符号链接: {oldPath}");

        var target = LStatCore(newPath, token);
        if (target is { IsSymbolicLink: true })
            throw new IOException($"拒绝覆盖远端符号链接: {newPath}");
        if (!overwrite && target is not null)
            throw new IOException($"目标已存在,且未允许覆盖: {newPath}");

        if (overwrite)
        {
            RequireExtension(PosixRenameExtension);
            PosixRenameCore(oldPath, newPath, token);
            return;
        }

        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpRename).UInt32(id).String(oldPath).String(newPath).ToArray(), token);
    }

    /// <summary>
    /// 下载先写同目录 .talos-part,Flush(true) 后才原子发布。resume 只有在校验
    /// endpoint、规范路径、源 SHA256 和半成品 SHA256 全部匹配后才接续,否则安全全量重传。
    /// </summary>
    public void Download(string remotePath, string localPath, Action<long>? progress, bool resume = false) =>
        Download(remotePath, localPath, progress, CancellationToken.None, resume);

    public void Download(string remotePath, string localPath, Action<long>? progress, CancellationToken token, bool resume = false) =>
        Download(remotePath, localPath, progress, token, resume, overwrite: true, localRoot: null);

    public void Download(string remotePath, string localPath, Action<long>? progress, CancellationToken token,
        bool resume, bool overwrite, string? localRoot = null) =>
        Download(remotePath, localPath, progress, token, resume, overwrite, localRoot, checkpointChanged: null);

    public void Download(string remotePath, string localPath, Action<long>? progress, CancellationToken token,
        bool resume, bool overwrite, string? localRoot, Action<TransferTicket>? checkpointChanged) =>
        RunSerialized(() => DownloadCore(remotePath, localPath, progress, token, resume, overwrite, localRoot,
            checkpointChanged), token);

    private void DownloadCore(string remotePath, string localPath, Action<long>? progress,
        CancellationToken token, bool resume, bool overwrite, string? localRoot,
        Action<TransferTicket>? checkpointChanged)
    {
        remotePath = SafePath.CanonicalRemotePath(remotePath);
        var remote = RequireRemoteRegularFile(remotePath, token)
            ?? throw new SftpException(2, $"文件不存在: {remotePath}");
        if (remote.IsDirectory)
            throw new IOException($"不能下载目录: {remotePath}");
        if (remote.Size < 0)
            throw new IOException($"远端文件大小不合法: {remote.Size}");

        var target = SafePath.EnsureLocalTarget(localRoot, localPath);
        var temp = target + ".talos-part";
        SafePath.EnsureLocalTarget(localRoot, temp);
        var candidate = _ticketStore.Find(TransferTicket.Download, Endpoint, remotePath, target);
        byte[]? handle = null;
        TransferTicket? ticket = null;
        IncrementalHash? partialHash = null;
        string? sourceSha256 = null;
        long offset = 0;
        var published = false;
        var checkpointActive = false;

        try
        {
            handle = OpenFile(remotePath, OpenRead, "OPEN(读)", token);
            if (resume && candidate is not null)
            {
                var prepared = TryPrepareDownloadResume(candidate, handle, remote.Size, temp, token,
                    out var preparedOffset, out var preparedSourceHash, out var preparedPartialHash);
                if (prepared is not null)
                {
                    ticket = candidate with { UpdatedUtc = DateTime.UtcNow };
                    offset = preparedOffset;
                    sourceSha256 = preparedSourceHash;
                    partialHash = preparedPartialHash;
                    StoreCheckpoint(ticket, checkpointChanged);
                }
            }

            if (ticket is null)
            {
                if (candidate is not null)
                {
                    _ticketStore.Remove(candidate);
                    TryDeleteLocal(candidate.PartialPath);
                }

                offset = 0;
                sourceSha256 = null;
                partialHash = CreateSha256();
                ticket = CreateTransferTicket(TransferTicket.Download, remotePath, target, temp,
                    remote.Size, null, 0, EmptySha256);
                StoreCheckpoint(ticket, checkpointChanged);
            }

            var startedAt = offset;
            using (var file = new FileStream(temp, offset > 0 ? FileMode.Open : FileMode.Create,
                       FileAccess.Write, FileShare.None))
            {
                checkpointActive = true;
                if (offset > 0)
                    file.Position = offset;

                while (offset < remote.Size)
                {
                    token.ThrowIfCancellationRequested();
                    var count = (int)Math.Min(BlockSize, remote.Size - offset);
                    byte[] chunk;
                    try
                    {
                        chunk = ReadChunk(handle, offset, count, token);
                    }
                    catch (SftpException ex) when (ex.Code == 1)
                    {
                        throw new EndOfStreamException($"远端文件在 {offset} 字节处提前结束");
                    }

                    if (chunk.Length == 0)
                        throw new EndOfStreamException($"远端文件在 {offset} 字节处提前结束");
                    if (chunk.Length > count)
                        throw new SshException("服务端 READ 返回字节数超过请求上限");

                    file.Write(chunk, 0, chunk.Length);
                    partialHash!.AppendData(chunk, 0, chunk.Length);
                    offset += chunk.Length;
                    progress?.Invoke(offset);
                }

                // 期望长度之后多出一个字节也说明源在传输期间变化,不能发布。
                byte[] extra;
                try
                {
                    extra = ReadChunk(handle, offset, 1, token);
                }
                catch (SftpException ex) when (ex.Code == 1)
                {
                    extra = Array.Empty<byte>();
                }
                if (extra.Length > 0)
                    throw new IOException("远端文件在下载期间大小发生变化");

                if (sourceSha256 is not null &&
                    !HashesEqual(Sha256Hex(partialHash!.GetCurrentHash()), sourceSha256))
                    throw new IOException("远端文件在下载期间内容发生变化");
                file.Flush(true);
            }

            // 发布前再检查一次:传输期间目录可能被换成 junction,目标也可能被改成链接。
            token.ThrowIfCancellationRequested();
            SafePath.EnsureLocalTarget(localRoot, target);
            if (!overwrite && File.Exists(target))
                throw new IOException($"目标已存在,且未允许覆盖: {target}");
            PublishLocalFile(temp, target, overwrite);
            published = true;
            _ticketStore.Remove(ticket);
            if (offset == startedAt)
                progress?.Invoke(offset);
        }
        catch (Exception) when (!published && checkpointActive && ticket is not null && partialHash is not null)
        {
            StoreCheckpoint(ticket with
            {
                SourceSha256 = sourceSha256,
                Offset = offset,
                PartialSha256 = Sha256Hex(partialHash.GetHashAndReset()),
                UpdatedUtc = DateTime.UtcNow,
            }, checkpointChanged);
            throw;
        }
        finally
        {
            if (handle is not null)
                CloseHandle(handle, token);
        }
    }

    /// <summary>上传先写远端 ticket 绑定的临时文件,关闭后通过扩展原子发布,绝不先删目标。</summary>
    public void Upload(string localPath, string remotePath, Action<long>? progress, bool resume = false) =>
        Upload(localPath, remotePath, progress, CancellationToken.None, resume);

    public void Upload(string localPath, string remotePath, Action<long>? progress, CancellationToken token, bool resume = false) =>
        Upload(localPath, remotePath, progress, token, resume, overwrite: true);

    public void Upload(string localPath, string remotePath, Action<long>? progress, CancellationToken token,
        bool resume, bool overwrite) => Upload(localPath, remotePath, progress, token, resume, overwrite,
            checkpointChanged: null);

    public void Upload(string localPath, string remotePath, Action<long>? progress, CancellationToken token,
        bool resume, bool overwrite, Action<TransferTicket>? checkpointChanged) =>
        RunSerialized(() => UploadCore(localPath, remotePath, progress, token, resume, overwrite,
            checkpointChanged), token);

    private void UploadCore(string localPath, string remotePath, Action<long>? progress,
        CancellationToken token, bool resume, bool overwrite, Action<TransferTicket>? checkpointChanged)
    {
        SafePath.EnsureLocalSourceFile(localPath);
        localPath = Path.GetFullPath(localPath);
        remotePath = SafePath.CanonicalRemotePath(remotePath);
        var existing = RequireRemoteRegularFile(remotePath, token);
        if (!overwrite && existing is not null)
            throw new IOException($"目标已存在,且未允许覆盖: {remotePath}");
        if (overwrite)
            RequireExtension(PosixRenameExtension);
        else if (!_extensions.Contains(LinkExtension) && !_extensions.Contains(HardlinkExtension))
            throw new NotSupportedException($"服务端未声明 {LinkExtension} 或 {HardlinkExtension},无法安全执行该文件操作");

        using var source = File.OpenRead(localPath);
        var sourceLength = source.Length;
        var sourceSha256 = ComputeLocalSha256(source, sourceLength, token);
        source.Position = 0;

        var candidate = _ticketStore.Find(TransferTicket.Upload, Endpoint, remotePath, localPath);
        var parent = RemoteParent(remotePath);
        byte[]? handle = null;
        TransferTicket? ticket = null;
        IncrementalHash? partialHash = null;
        string? temp = null;
        long offset = 0;
        var published = false;
        var linked = false;
        var checkpointActive = false;

        try
        {
            if (resume && candidate is not null &&
                TryPrepareUploadResume(candidate, source, sourceLength, sourceSha256, token,
                    out var preparedOffset, out var preparedPartialHash))
            {
                ticket = candidate with { UpdatedUtc = DateTime.UtcNow };
                temp = candidate.PartialPath;
                offset = preparedOffset;
                partialHash = preparedPartialHash;
                StoreCheckpoint(ticket, checkpointChanged);
            }

            if (ticket is null)
            {
                if (candidate is not null)
                {
                    _ticketStore.Remove(candidate);
                    TryDeleteRemote(candidate.PartialPath, token);
                }

                var id = Guid.NewGuid().ToString("N");
                temp = SafePath.CombineRemote(parent, $".talos-resume-{id}.part");
                ticket = new TransferTicket(id, TransferTicket.Upload, Endpoint, remotePath, localPath, temp,
                    sourceLength, sourceSha256, 0, EmptySha256, DateTime.UtcNow);
                offset = 0;
                partialHash = CreateSha256();
                StoreCheckpoint(ticket, checkpointChanged);
            }

            if (temp is null)
                throw new InvalidOperationException("上传 ticket 缺少半成品路径");
            var startedAt = offset;
            source.Position = offset;
            handle = OpenFile(temp, OpenWrite | (offset > 0 ? 0 : OpenCreate | OpenTruncate),
                "OPEN(上传临时文件)", token);
            checkpointActive = true;
            var buffer = new byte[BlockSize];

            while (offset < sourceLength)
            {
                token.ThrowIfCancellationRequested();
                var read = source.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                    throw new EndOfStreamException($"本机源文件在 {offset} 字节处提前结束");

                var id = ++_id;
                var writer = new SshWriter().Byte(FxpWrite).UInt32(id).String(handle);
                WriteUInt64(writer, (ulong)offset);
                writer.String(buffer.AsSpan(0, read));
                Expect(id, writer.ToArray(), FxpStatus, "WRITE", token);

                partialHash!.AppendData(buffer, 0, read);
                offset += read;
                progress?.Invoke(offset);
            }

            CloseHandle(handle, token);
            handle = null;

            var uploaded = RequireRemoteRegularFile(temp, token)
                ?? throw new IOException($"上传半成品不存在: {temp}");
            if (uploaded.Size != sourceLength)
                throw new IOException("上传半成品大小与本机源文件不一致");
            if (!HashesEqual(Sha256Hex(partialHash!.GetCurrentHash()), sourceSha256))
                throw new IOException("本机源文件在上传期间内容发生变化");

            var current = RequireRemoteRegularFile(remotePath, token);
            if (!overwrite && current is not null)
                throw new IOException($"目标已存在,且未允许覆盖: {remotePath}");

            token.ThrowIfCancellationRequested();
            if (overwrite)
            {
                PosixRenameCore(temp, remotePath, token);
            }
            else
            {
                // link 是原子 no-clobber 发布;标准 rename 在部分服务端会静默覆盖。
                LinkCore(temp, remotePath, token);
                linked = true;
            }
            published = true;
            _ticketStore.Remove(ticket);
            if (offset == startedAt)
                progress?.Invoke(offset);
        }
        catch (Exception) when (!published && checkpointActive && ticket is not null &&
                                   partialHash is not null && temp is not null)
        {
            StoreCheckpoint(ticket with
            {
                Offset = offset,
                PartialSha256 = Sha256Hex(partialHash.GetHashAndReset()),
                UpdatedUtc = DateTime.UtcNow,
            }, checkpointChanged);
            throw;
        }
        finally
        {
            if (handle is not null)
                CloseHandle(handle, token);
            // 失败时保留半成品供强校验续传;只有 no-clobber 发布成功后才清理链接源。
            if (published && linked && temp is not null)
                TryDeleteRemote(temp, token);
        }
    }

    private (long Offset, string SourceSha256, IncrementalHash PartialHash)? TryPrepareDownloadResume(
        TransferTicket ticket, byte[] handle, long sourceLength, string partialPath, CancellationToken token,
        out long offset, out string sourceSha256, out IncrementalHash partialHash)
    {
        offset = 0;
        sourceSha256 = "";
        partialHash = null!;
        if (ticket.SourceLength != sourceLength ||
            !string.Equals(ticket.PartialPath, partialPath, StringComparison.Ordinal))
            return null;

        var currentSourceHash = ComputeRemoteSha256(handle, 0, sourceLength, verifyEnd: true, token);
        if (ticket.SourceSha256 is not null && !HashesEqual(ticket.SourceSha256, currentSourceHash))
            return null;

        SafePath.RejectReparsePoint(partialPath);
        if (ticket.Offset == 0)
        {
            if (File.Exists(partialPath) && new FileInfo(partialPath).Length != 0)
                return null;
            if (!HashesEqual(ticket.PartialSha256, EmptySha256))
                return null;
            offset = 0;
            sourceSha256 = currentSourceHash;
            partialHash = CreateSha256();
            return (0, currentSourceHash, partialHash);
        }

        if (!File.Exists(partialPath) || new FileInfo(partialPath).Length != ticket.Offset)
            return null;

        using var file = File.OpenRead(partialPath);
        var local = CreateLocalPrefixHash(file, ticket.Offset, token);
        try
        {
            var sourcePrefix = ComputeRemoteSha256(handle, 0, ticket.Offset, verifyEnd: false, token);
            if (!HashesEqual(ticket.PartialSha256, local.Hash) ||
                !HashesEqual(ticket.PartialSha256, sourcePrefix))
                return null;

            offset = ticket.Offset;
            sourceSha256 = currentSourceHash;
            partialHash = local.State;
            return (offset, sourceSha256, partialHash);
        }
        catch
        {
            local.State.Dispose();
            throw;
        }
        finally
        {
            if (!ReferenceEquals(partialHash, local.State))
                local.State.Dispose();
        }
    }

    private bool TryPrepareUploadResume(TransferTicket ticket, FileStream source, long sourceLength,
        string sourceSha256, CancellationToken token, out long offset, out IncrementalHash partialHash)
    {
        offset = 0;
        partialHash = CreateSha256();
        var keepHash = false;
        try
        {
            if (ticket.SourceLength != sourceLength || ticket.SourceSha256 is null ||
                !HashesEqual(ticket.SourceSha256, sourceSha256))
                return false;

            var partial = RequireRemoteRegularFile(ticket.PartialPath, token);
            if (partial is null)
            {
                if (ticket.Offset != 0 || !HashesEqual(ticket.PartialSha256, EmptySha256))
                    return false;
                keepHash = true;
                return true;
            }
            if (partial.Size != ticket.Offset)
                return false;

            byte[]? handle = null;
            try
            {
                handle = OpenFile(ticket.PartialPath, OpenRead, "OPEN(校验上传半成品)", token);
                var remoteHash = ComputeRemoteSha256(handle, 0, ticket.Offset, verifyEnd: true, token);
                var local = CreateLocalPrefixHash(source, ticket.Offset, token);
                partialHash.Dispose();
                partialHash = local.State;
                if (!HashesEqual(ticket.PartialSha256, remoteHash) ||
                    !HashesEqual(ticket.PartialSha256, local.Hash))
                    return false;

                offset = ticket.Offset;
                keepHash = true;
                return true;
            }
            finally
            {
                if (handle is not null)
                    CloseHandle(handle, token);
            }
        }
        finally
        {
            if (!keepHash)
                partialHash.Dispose();
        }
    }

    private string ComputeRemoteSha256(byte[] handle, long offset, long length, bool verifyEnd,
        CancellationToken token)
    {
        if (offset < 0 || length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        if (length == 0)
        {
            if (verifyEnd)
                EnsureRemoteEnd(handle, offset, token);
            return EmptySha256;
        }

        var hash = TryCheckFileSha256(handle, offset, length, token) ?? HashRemoteRange(handle, offset, length, token);
        if (verifyEnd)
            EnsureRemoteEnd(handle, offset + length, token);
        return hash;
    }

    private string? TryCheckFileSha256(byte[] handle, long offset, long length, CancellationToken token)
    {
        if (length > uint.MaxValue ||
            !_extensionData.TryGetValue(CheckFileExtension, out var advertised) ||
            !advertised.Split(',').Any(value => string.Equals(value.Trim(), "sha256", StringComparison.OrdinalIgnoreCase)))
            return null;

        var id = ++_id;
        var writer = new SshWriter().Byte(FxpExtended).UInt32(id).String(CheckFileExtension).String(handle);
        writer.UInt32(1).String("sha256");
        WriteUInt64(writer, (ulong)offset);
        WriteUInt64(writer, (ulong)length);
        writer.UInt32((uint)Math.Max(256, length));   // 一个 block 一个摘要,避免把分块摘要误当整文件摘要
        byte[] packet;
        try
        {
            packet = Expect(id, writer.ToArray(), FxpExtendedReply, "CHECK-FILE", token);
        }
        catch (SftpException ex) when (ex.Code == 8)
        {
            _log?.Invoke("服务端未实际支持 CHECK-FILE/SHA256,续传校验改用流式读取");
            return null;
        }

        var reader = new SshReader(packet, 5);
        if (reader.Text() != CheckFileExtension ||
            !string.Equals(reader.Text(), "sha256", StringComparison.OrdinalIgnoreCase))
            throw new SshException("CHECK-FILE 应答的扩展名或算法不符");
        var digest = reader.String();
        if (digest.Length != 32)
            throw new SshException("CHECK-FILE 没有返回单个 SHA256 摘要");
        return Sha256Hex(digest);
    }

    private string HashRemoteRange(byte[] handle, long offset, long length, CancellationToken token)
    {
        using var hash = CreateSha256();
        var position = offset;
        var remaining = length;
        var buffer = new byte[BlockSize];
        while (remaining > 0)
        {
            token.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, remaining);
            byte[] chunk;
            try
            {
                chunk = ReadChunk(handle, position, count, token);
            }
            catch (SftpException ex) when (ex.Code == 1)
            {
                throw new EndOfStreamException($"远端文件在 {position} 字节处提前结束");
            }
            if (chunk.Length == 0)
                throw new EndOfStreamException($"远端文件在 {position} 字节处提前结束");
            if (chunk.Length > count)
                throw new SshException("服务端 READ 返回字节数超过请求上限");

            hash.AppendData(chunk, 0, chunk.Length);
            position += chunk.Length;
            remaining -= chunk.Length;
        }
        return Sha256Hex(hash.GetHashAndReset());
    }

    private void EnsureRemoteEnd(byte[] handle, long offset, CancellationToken token)
    {
        byte[] extra;
        try
        {
            extra = ReadChunk(handle, offset, 1, token);
        }
        catch (SftpException ex) when (ex.Code == 1)
        {
            return;
        }
        if (extra.Length != 0)
            throw new IOException("远端文件在校验期间大小发生变化");
    }

    private static string ComputeLocalSha256(Stream stream, long length, CancellationToken token)
    {
        var local = CreateLocalPrefixHash(stream, length, token);
        try
        {
            return local.Hash;
        }
        finally
        {
            local.State.Dispose();
        }
    }

    private static (string Hash, IncrementalHash State) CreateLocalPrefixHash(Stream stream, long length,
        CancellationToken token)
    {
        if (length < 0)
            throw new ArgumentOutOfRangeException(nameof(length));
        stream.Position = 0;
        using var digest = CreateSha256();
        var state = CreateSha256();
        try
        {
            var remaining = length;
            var buffer = new byte[BlockSize];
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                var count = (int)Math.Min(buffer.Length, remaining);
                var read = stream.Read(buffer, 0, count);
                if (read <= 0)
                    throw new EndOfStreamException($"本机文件在 {length - remaining} 字节处提前结束");
                digest.AppendData(buffer, 0, read);
                state.AppendData(buffer, 0, read);
                remaining -= read;
            }
            return (Sha256Hex(digest.GetHashAndReset()), state);
        }
        catch
        {
            state.Dispose();
            throw;
        }
    }

    private static IncrementalHash CreateSha256() =>
        IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

    private static string Sha256Hex(byte[] hash) => Convert.ToHexString(hash);

    private static bool HashesEqual(string? left, string? right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private TransferTicket CreateTransferTicket(string direction, string remotePath, string localPath,
        string partialPath, long sourceLength, string? sourceSha256, long offset, string partialSha256) =>
        new(Guid.NewGuid().ToString("N"), direction, Endpoint, remotePath, localPath, partialPath,
            sourceLength, sourceSha256, offset, partialSha256, DateTime.UtcNow);

    private void StoreCheckpoint(TransferTicket ticket, Action<TransferTicket>? changed)
    {
        try
        {
            _ticketStore.Put(ticket);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"保存 SFTP 续传 ticket 失败(忽略): {ex.Message}");
        }

        if (changed is null)
            return;
        try
        {
            changed(ticket);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"更新 SFTP 续传 ticket 界面失败(忽略): {ex.Message}");
        }
    }

    private static string RemoteParent(string path)
    {
        var trimmed = path.TrimEnd('/');
        var slash = trimmed.LastIndexOf('/');
        return slash <= 0 ? "/" : trimmed[..slash];
    }

    private void PosixRenameCore(string oldPath, string newPath, CancellationToken token)
    {
        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpExtended).UInt32(id).String(PosixRenameExtension)
            .String(oldPath).String(newPath).ToArray(), token);
    }

    private void LinkCore(string oldPath, string newPath, CancellationToken token)
    {
        // OpenSSH 把同语义的扩展叫 hardlink@openssh.com,旧扩展名 link@openssh.com 只在部分实现上声明。
        var extension = _extensions.Contains(LinkExtension) ? LinkExtension : HardlinkExtension;
        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpExtended).UInt32(id).String(extension)
            .String(oldPath).String(newPath).ToArray(), token);
    }

    private void TryDeleteRemote(string path, CancellationToken token)
    {
        try
        {
            DeleteFileCore(path, token);
        }
        catch (Exception ex) when (ex is SftpException or SshException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            _log?.Invoke($"清理远端临时文件失败(忽略): {path} {ex.Message}");
        }
    }

    private static void TryDeleteLocal(string path)
    {
        try
        {
            SafePath.RejectReparsePoint(path);
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
    }

    private byte[] OpenFile(string path, uint flags, string what, CancellationToken token,
        uint? permissions = null)
    {
        var id = ++_id;
        var writer = new SshWriter().Byte(FxpOpen).UInt32(id).String(path).UInt32(flags)
            .UInt32(permissions is null ? 0u : 0x4u);
        if (permissions is { } mode)
            writer.UInt32(mode);
        var packet = Expect(id, writer.ToArray(), FxpHandle, what, token);
        return new SshReader(packet, 5).String();
    }

    private byte[] ReadChunk(byte[] handle, long offset, int length, CancellationToken token)
    {
        var id = ++_id;
        var writer = new SshWriter().Byte(FxpRead).UInt32(id).String(handle);
        WriteUInt64(writer, (ulong)offset);
        writer.UInt32((uint)length);

        var packet = Expect(id, writer.ToArray(), FxpData, "READ", token);
        return new SshReader(packet, 5).String();
    }

    private void CloseHandleStrict(byte[] handle, CancellationToken token)
    {
        var id = ++_id;
        Expect(id, new SshWriter().Byte(FxpClose).UInt32(id).String(handle).ToArray(), FxpStatus, "CLOSE", token);
    }

    private void CloseHandle(byte[] handle, CancellationToken token)
    {
        try
        {
            var id = ++_id;
            Call(id, new SshWriter().Byte(FxpClose).UInt32(id).String(handle).ToArray(), token);
        }
        catch (Exception ex) when (ex is SshException or SftpException or IOException or ObjectDisposedException or OperationCanceledException)
        {
            // 关句柄失败不影响已经拿到的数据
        }
    }

    private void RunSerialized(Action action, CancellationToken token)
    {
        if (_closed)
            throw new ObjectDisposedException(nameof(SftpClient));

        try
        {
            _operationGate.Wait(token);
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            action();
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private T RunSerialized<T>(Func<T> action, CancellationToken token)
    {
        if (_closed)
            throw new ObjectDisposedException(nameof(SftpClient));

        try
        {
            _operationGate.Wait(token);
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }

        try
        {
            token.ThrowIfCancellationRequested();
            return action();
        }
        catch (OperationCanceledException)
        {
            Abort();
            throw;
        }
        finally
        {
            _operationGate.Release();
        }
    }

    private static void WriteUInt64(SshWriter writer, ulong value)
    {
        var raw = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(raw, value);
        writer.Raw(raw);
    }

    /// <summary>READDIR 包里的一条:条目名、长格式、属性。只用于相对条目名,完整路径走 RealPathCore。</summary>
    private static SftpEntry ReadEntry(SshReader reader, string basePath)
    {
        var name = reader.Text();
        // 【★ 远端名只按远端规则校验,不能套本机 Windows 那一套】
        //
        // READDIR 会把 "." 和 ".." 一起送回来(由 ListDirectoryCore 过滤),
        // 远端还可能有 backup:2026、report?、CON 这类名字 —— 这些在本机非法,
        // 在 Linux 上却是正经文件名。以前在这里调 ValidateEntryName,
        // 结果只要目录里出现 "." 或 ".."(几乎每个服务端都会给),
        // 整个目录就列不出来,界面报「不安全的文件或目录名」。
        // 本机写入时的文件名规则另在 CombineLocal/EnsureLocalTarget 里守。
        SafePath.ValidateRemoteEntryName(name);
        reader.Text();   // longname(像 ls -l 那一行),界面自己拼,不用它
        var attributes = ReadAttributes(reader);

        var mode = attributes.Permissions ?? 0;
        var directory = (mode & 0xF000) == 0x4000;
        var symlink = (mode & 0xF000) == 0xA000;
        var fullPath = basePath.Length == 0 || basePath.EndsWith('/')
            ? basePath + name
            : basePath + "/" + name;
        if (basePath.Length == 0 && fullPath[0] != '/')
            fullPath = "/" + fullPath;

        return new SftpEntry(name, fullPath, directory, attributes.Size ?? 0,
            attributes.Modified ?? DateTime.MinValue, symlink, mode)
        { UserId = attributes.UserId, GroupId = attributes.GroupId };
    }

    private static (long? Size, uint? Permissions, DateTime? Modified, uint? UserId, uint? GroupId)
        ReadAttributes(SshReader reader)
    {
        var flags = reader.UInt32();

        long? size = null;
        uint? permissions = null;
        DateTime? modified = null;
        uint? userId = null;
        uint? groupId = null;

        if ((flags & 0x1) != 0)
            size = (long)reader.UInt64();
        if ((flags & 0x2) != 0)
        {
            userId = reader.UInt32();
            groupId = reader.UInt32();
        }
        if ((flags & 0x4) != 0)
            permissions = reader.UInt32();
        if ((flags & 0x8) != 0)
        {
            reader.UInt32();   // atime
            var mtime = reader.UInt32();
            modified = DateTimeOffset.FromUnixTimeSeconds(mtime).LocalDateTime;
        }

        return (size, permissions, modified, userId, groupId);
    }

    private void Abort()
    {
        _closed = true;
        if (Interlocked.Exchange(ref _disposeStarted, 1) != 0)
            return;

        _transport.Abort(TimeSpan.FromSeconds(2));
        try
        {
            _link.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public void Dispose() => Abort();
}

/// <summary>SFTP 权限位的解析与显示:只接受 1-4 位八进制,范围 0000-7777。</summary>
public static class SftpMode
{
    public static bool TryParse(string? text, out uint mode)
    {
        mode = 0;
        var trimmed = (text ?? "").Trim();
        if (trimmed.Length is 0 or > 4)
            return false;

        foreach (var ch in trimmed)
        {
            if (ch is < '0' or > '7')
                return false;
        }

        mode = Convert.ToUInt32(trimmed, 8);
        return true;
    }

    public static string Format(uint permissions) =>
        Convert.ToString((int)(permissions & 0xFFF), 8).PadLeft(4, '0');
}

/// <summary>
/// 文件传输共用的路径边界。名字按 Windows 与远端都要安全的交集校验,
/// 目录链上的 reparse point 一律拒绝,避免 symlink/junction 把写入引到根目录外。
/// </summary>
internal static class SafePath
{
    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
        "COM¹", "COM²", "COM³", "LPT¹", "LPT²", "LPT³",
    };

    /// <summary>校验一个单独名称;不接受分隔符、根路径、ADS、控制字符和 Windows 保留名。</summary>
    public static void ValidateEntryName(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("文件或目录名不能为空", nameof(name));
        if (name is "." or "..")
            throw new ArgumentException($"不安全的文件或目录名: {name}", nameof(name));
        if (Path.IsPathRooted(name) || name.Contains('/') || name.Contains('\\'))
            throw new ArgumentException($"文件或目录名不能包含路径分隔符: {name}", nameof(name));
        if (name.Any(char.IsControl))
            throw new ArgumentException("文件或目录名不能包含控制字符", nameof(name));
        if (name.IndexOfAny(['<', '>', ':', '"', '|', '?', '*']) >= 0)
            throw new ArgumentException($"文件或目录名包含非法字符: {name}", nameof(name));
        if (name.EndsWith(' ') || name.EndsWith('.'))
            throw new ArgumentException($"文件或目录名不能以空格或点结尾: {name}", nameof(name));
        if (name.Length > 255)
            throw new ArgumentException("文件或目录名超过 255 个字符", nameof(name));

        var baseName = name.Split('.')[0];
        if (ReservedNames.Contains(baseName))
            throw new ArgumentException($"文件或目录名是 Windows 保留名: {name}", nameof(name));
    }

    /// <summary>
    /// 远端名字落到本机时要过的最后一道:按 Windows 规则校验,
    /// 不过就明说「本机不接受这个名字」—— 不能让人以为是远端坏了。
    /// </summary>
    public static string ToLocalName(string remoteName)
    {
        try
        {
            ValidateEntryName(remoteName);
        }
        catch (ArgumentException ex)
        {
            throw new IOException($"本机不接受这个文件名: {remoteName}({ex.Message})");
        }

        return remoteName;
    }

    /// <summary>
    /// 校验一个**远端**名字(POSIX 规则):只拦会让路径失去意义的字符。
    ///
    /// Why 不套 <see cref="ValidateEntryName"/>:冒号、问号、星号、结尾的点、
    /// CON 这类名字在 Linux 上完全合法,拿 Windows 的规则去拦它们,
    /// 结果是「远端有这么一个文件,整个目录就打不开」。本机落盘时另按 Windows 规则校验。
    /// </summary>
    public static void ValidateRemoteEntryName(string name)
    {
        if (string.IsNullOrEmpty(name))
            throw new SshException("READDIR 条目名为空");
        if (name.Contains('/') || name.Contains('\\') || name.Contains('\0'))
            throw new SshException($"READDIR 条目名含路径分隔符: {name}");
        if (name.Any(char.IsControl))
            throw new SshException($"READDIR 条目名含控制字符: {name}");
    }

    /// <summary>远端路径里的一段:"." 与 ".." 仍拒绝,其余按远端规则放行。</summary>
    private static void ValidateRemoteSegment(string segment)
    {
        ValidateRemoteEntryName(segment);
        if (segment is "." or "..")
            throw new ArgumentException($"不安全的文件或目录名: {segment}", "name");
    }

    /// <summary>校验远端绝对路径,并逐段拒绝可被本机误解释的名称。</summary>
    public static string ValidateRemotePath(string path, bool allowRoot = false)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("远端路径不能为空", nameof(path));
        if (path[0] != '/' || path.Contains('\\') || path.Any(char.IsControl))
            throw new ArgumentException($"远端路径必须是不含控制字符和反斜杠的绝对路径: {path}", nameof(path));

        var segments = path.Split('/');
        foreach (var segment in segments)
        {
            if (segment.Length > 0)
                ValidateRemoteSegment(segment);
        }

        if (!allowRoot && segments.All(string.IsNullOrEmpty))
            throw new ArgumentException("不能把根路径当作文件目标", nameof(path));
        return path;
    }

    /// <summary>折叠重复分隔符,让 ticket 绑定到同一个规范远端路径。</summary>
    public static string CanonicalRemotePath(string path, bool allowRoot = false)
    {
        ValidateRemotePath(path, allowRoot);
        var segments = path.Split('/').Where(segment => segment.Length > 0);
        var canonical = "/" + string.Join('/', segments);
        if (!allowRoot && canonical == "/")
            throw new ArgumentException("不能把根路径当作文件目标", nameof(path));
        return canonical;
    }

    public static string CombineRemote(string directory, string name)
    {
        ValidateRemotePath(directory, allowRoot: true);
        // 新建目录/重命名也是写给远端的,按远端规则放行 —— 在 Linux 上建一个
        // 带冒号的目录是正经需求,不该被本机的命名规则挡住。
        ValidateRemoteSegment(name);
        return directory.EndsWith('/') ? directory + name : directory + "/" + name;
    }

    public static string CombineLocal(string directory, string name)
    {
        ValidateEntryName(name);
        return Path.Combine(directory, name);
    }

    /// <summary>拒绝文件、目录或悬空链接上的 reparse point。</summary>
    public static void RejectReparsePoint(string path)
    {
        var file = new FileInfo(path);
        if (file.LinkTarget is not null)
            throw new IOException($"拒绝链接或 junction 路径: {path}");

        var directory = new DirectoryInfo(path);
        if (directory.LinkTarget is not null)
            throw new IOException($"拒绝链接或 junction 路径: {path}");

        try
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"拒绝链接或 junction 路径: {path}");
        }
        catch (FileNotFoundException)
        {
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    public static void EnsureLocalSourceFile(string path)
    {
        ValidateEntryName(Path.GetFileName(path));
        RejectReparsePoint(path);
        if (!File.Exists(path))
            throw new FileNotFoundException("本机源文件不存在", path);
    }

    public static void EnsureLocalSourceDirectory(string path)
    {
        RejectReparsePoint(path);
        if (!Directory.Exists(path))
            throw new DirectoryNotFoundException($"本机源目录不存在: {path}");
    }

    /// <summary>
    /// 规范化本机目标并确认它仍在下载根内。父目录不存在时可创建,
    /// 但创建前后都会检查目录链,发布前还应再次调用本方法。
    /// </summary>
    public static string EnsureLocalTarget(string? root, string target, bool createParent = true)
    {
        ValidateEntryName(Path.GetFileName(target));
        var full = Path.GetFullPath(target);
        var parent = Path.GetDirectoryName(full) ?? throw new ArgumentException("本机目标没有父目录", nameof(target));

        string scanRoot;
        if (root is null)
        {
            scanRoot = Path.GetPathRoot(full) ?? throw new ArgumentException("无法确定本机路径根", nameof(target));
        }
        else
        {
            scanRoot = Path.GetFullPath(root);
            RejectReparsePoint(scanRoot);
            if (!Directory.Exists(scanRoot))
                throw new DirectoryNotFoundException($"下载根目录不存在: {scanRoot}");

            var relative = Path.GetRelativePath(scanRoot, full);
            if (Path.IsPathRooted(relative) || relative == "." ||
                relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
                throw new IOException($"本机目标越出下载根目录: {target}");
        }

        EnsureDirectoryChain(scanRoot, parent);
        if (createParent)
            Directory.CreateDirectory(parent);
        EnsureDirectoryChain(scanRoot, parent);

        RejectReparsePoint(full);
        if (Directory.Exists(full))
            throw new IOException($"本机目标是目录,不能作为文件发布: {full}");
        return full;
    }

    public static void EnsureLocalDirectoryTarget(string path, string? root = null)
    {
        var trimmed = path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(trimmed);
        var name = Path.GetFileName(full);
        if (name.Length > 0)
            ValidateEntryName(name);

        var scanRoot = root is null
            ? Path.GetPathRoot(full) ?? throw new ArgumentException("无法确定本机路径根", nameof(path))
            : Path.GetFullPath(root);
        if (root is not null)
        {
            RejectReparsePoint(scanRoot);
            if (!Directory.Exists(scanRoot))
                throw new DirectoryNotFoundException($"下载根目录不存在: {scanRoot}");
            var relative = Path.GetRelativePath(scanRoot, full);
            if (Path.IsPathRooted(relative) || relative == "." ||
                relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar).Contains(".."))
                throw new IOException($"本机目录目标越出下载根目录: {path}");
        }

        var parent = Path.GetDirectoryName(full) ?? throw new ArgumentException("本机目录目标没有父目录", nameof(path));
        EnsureDirectoryChain(scanRoot, parent);
        RejectReparsePoint(full);
        if (File.Exists(full))
            throw new IOException($"本机目录目标是文件: {full}");
        Directory.CreateDirectory(full);
        RejectReparsePoint(full);
    }

    public static IEnumerable<string> EnumerateDirectories(string directory)
    {
        EnsureLocalSourceDirectory(directory);
        foreach (var path in Directory.EnumerateDirectories(directory))
        {
            ValidateEntryName(Path.GetFileName(path));
            RejectReparsePoint(path);
            yield return path;
        }
    }

    public static IEnumerable<string> EnumerateFiles(string directory)
    {
        EnsureLocalSourceDirectory(directory);
        foreach (var path in Directory.EnumerateFiles(directory))
        {
            ValidateEntryName(Path.GetFileName(path));
            RejectReparsePoint(path);
            yield return path;
        }
    }

    private static void EnsureDirectoryChain(string root, string directory)
    {
        var current = root;
        var relative = Path.GetRelativePath(root, directory);
        if (Path.IsPathRooted(relative))
            throw new IOException($"目录链越出根目录: {directory}");

        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar))
        {
            if (segment.Length == 0 || segment == ".")
                continue;
            if (segment == "..")
                throw new IOException($"目录链越出根目录: {directory}");
            current = Path.Combine(current, segment);
            RejectReparsePoint(current);
        }
    }
}
