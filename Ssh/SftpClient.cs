using System.Buffers.Binary;
using System.IO;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Net;

namespace TalosDesk.Ssh;

/// <summary>
/// 目录里的一条。大小和修改时间在部分服务端上可能是空的,所以给默认值。
/// </summary>
public sealed record SftpEntry(string Name, string FullPath, bool IsDirectory, long Size, DateTime Modified)
{
    public string SizeText => IsDirectory ? "" : HumanSize(Size);

    private static string HumanSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):0.#} MB",
        _ => $"{bytes / (1024.0 * 1024 * 1024):0.##} GB",
    };
}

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
    private const uint ChannelId = 1;
    private const uint LocalWindowSize = 2 * 1024 * 1024;
    private const uint LocalMaxPacket = 32 * 1024;
    private const int BlockSize = 32 * 1024;

    // SFTP v3 包类型
    private const byte FxpInit = 1;
    private const byte FxpVersion = 2;
    private const byte FxpOpen = 3;
    private const byte FxpClose = 4;
    private const byte FxpRead = 5;
    private const byte FxpWrite = 6;
    private const byte FxpStat = 7;
    private const byte FxpOpendir = 11;
    private const byte FxpReaddir = 12;
    private const byte FxpRemove = 13;
    private const byte FxpMkdir = 14;
    private const byte FxpRmdir = 15;
    private const byte FxpRealpath = 16;
    private const byte FxpStatus = 101;
    private const byte FxpHandle = 102;
    private const byte FxpData = 103;
    private const byte FxpName = 104;
    private const byte FxpAttrs = 105;

    private const uint OpenRead = 0x01;
    private const uint OpenWrite = 0x02;
    private const uint OpenCreate = 0x08;
    private const uint OpenTruncate = 0x10;

    private readonly HostLink _link;
    private readonly SshTransport _transport;
    private readonly Action<string>? _log;
    private readonly object _gate = new();
    private readonly MemoryStream _inbox = new();

    private long _remoteWindow;
    private uint _remoteMaxPacket = 32768;
    private uint _localWindowLeft = LocalWindowSize;
    private uint _remoteChannel;
    private uint _id;
    private bool _closed;

    /// <summary>登录后的起始目录,由 REALPATH "." 得到。</summary>
    public string Home { get; private set; } = "/";

    public string Negotiated => _transport.ServerVersion;

    private SftpClient(HostLink link, SshTransport transport, Action<string>? log)
    {
        _link = link;
        _transport = transport;
        _log = log;
    }

    /// <summary>连接 → 认证 → 开通道 → sftp 子系统 → 版本协商。同步,调用方放后台线程。</summary>
    public static SftpClient Open(SshConnectOptions options, Action<string>? log = null)
    {
        var (link, transport) = SshConnection.ConnectAuthenticated(options, _ => { }, log);
        var client = new SftpClient(link, transport, log);
        try
        {
            client.OpenSubsystem();
            client.Negotiate();
            client.Home = client.RealPath(".");
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    // ---- 通道 ----

    private void OpenSubsystem()
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(90)
            .String("session")
            .UInt32(ChannelId)
            .UInt32(LocalWindowSize)
            .UInt32(LocalMaxPacket)
            .ToArray());

        while (true)
        {
            var message = _transport.ReadMessage();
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
                    RequestSubsystem();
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
                    Pump(message);
                    break;
            }
        }
    }

    private void RequestSubsystem()
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(98)
            .UInt32(_remoteChannel)
            .String("subsystem")
            .Bool(true)
            .String("sftp")
            .ToArray());

        while (true)
        {
            var message = _transport.ReadMessage();
            if (message.Length == 0)
                continue;

            switch (message[0])
            {
                case 99: // CHANNEL_SUCCESS
                    return;
                case 100: // CHANNEL_FAILURE
                    throw new SshException("服务端没有开启 sftp 子系统 —— 这台设备可能只是网络设备,不提供文件服务");
                default:
                    Pump(message);
                    break;
            }
        }
    }

    private void Negotiate()
    {
        lock (_gate)
        {
            SendSftp(new SshWriter().Byte(FxpInit).UInt32(3).ToArray());

            while (true)
            {
                var packet = ReadSftpPacket();
                if (packet[0] != FxpVersion)
                    throw new SshException($"SFTP 协商期望 VERSION,收到类型 {packet[0]}");

                var version = BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(1, 4));
                if (version < 3)
                    throw new SshException($"服务端 SFTP 版本过低: {version}");

                _log?.Invoke($"SFTP 就绪 版本={version} 通道={_remoteChannel}");
                return;
            }
        }
    }

    // ---- 收 ----

    /// <summary>读一条 SSH 消息并处理通道层的杂项。只处理,不返回业务数据。</summary>
    private void Pump(byte[] message)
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
            case 95: // CHANNEL_EXTENDED_DATA
            {
                var reader = new SshReader(message, 1);
                reader.UInt32();
                if (message[0] == 95)
                    reader.UInt32();
                var data = reader.String();

                _inbox.Position = _inbox.Length;
                _inbox.Write(data, 0, data.Length);
                ReplenishWindow(data.Length);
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
                    _transport.WriteMessage(new SshWriter().Byte(99).UInt32(_remoteChannel).ToArray());
                break;
            }

            default:
                break;
        }
    }

    private void ReplenishWindow(int consumed)
    {
        uint adjust;
        _localWindowLeft -= (uint)consumed;
        if (_localWindowLeft >= LocalWindowSize / 2)
            return;
        adjust = LocalWindowSize - _localWindowLeft;
        _localWindowLeft = LocalWindowSize;

        try
        {
            _transport.WriteMessage(new SshWriter().Byte(93).UInt32(_remoteChannel).UInt32(adjust).ToArray());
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

    private byte[] ReadSftpPacket()
    {
        while (true)
        {
            if (TryTakePacket(out var packet))
                return packet;

            var message = _transport.ReadMessage();
            if (message.Length > 0)
                Pump(message);
        }
    }

    // ---- 发 ----

    /// <summary>把一条 SFTP 包按对端窗口切片送出去。窗口不够就先读消息等它补。</summary>
    private void SendSftp(byte[] payload)
    {
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteUInt32BigEndian(frame, (uint)payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 4, payload.Length);

        var offset = 0;
        while (offset < frame.Length)
        {
            if (_remoteWindow <= 0)
            {
                var message = _transport.ReadMessage();
                if (message.Length > 0)
                    Pump(message);
                continue;
            }

            var budget = (int)Math.Min(Math.Min(frame.Length - offset, _remoteMaxPacket), _remoteWindow);
            var chunk = new byte[budget];
            Buffer.BlockCopy(frame, offset, chunk, 0, budget);
            _transport.WriteMessage(new SshWriter().Byte(94).UInt32(_remoteChannel).String(chunk).ToArray());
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
    private byte[] Call(uint id, byte[] request, bool allowStatus = false)
    {
        lock (_gate)
        {
            SendSftp(request);

            while (true)
            {
                var packet = ReadSftpPacket();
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

    private byte[] Expect(uint id, byte[] request, byte type, string what)
    {
        var packet = Call(id, request);
        if (packet[0] != type)
            throw new SshException($"{what} 的应答类型不符: 期望 {type},收到 {packet[0]}");
        return packet;
    }

    // ---- 文件操作 ----

    public string RealPath(string path)
    {
        var id = ++_id;
        var packet = Expect(id, new SshWriter().Byte(FxpRealpath).UInt32(id).String(path).ToArray(), FxpName, "REALPATH");

        var reader = new SshReader(packet, 5);
        var count = reader.UInt32();
        if (count == 0)
            throw new SshException("REALPATH 没有返回路径");
        // REALPATH 回来的是完整路径,不能再和入参 "." 拼一遍,否则起始目录成了 ".//root"。
        return ReadEntry(reader, "").FullPath;
    }

    /// <summary>列目录。顺序按名字排,目录在前。</summary>
    public IReadOnlyList<SftpEntry> ListDirectory(string path)
    {
        var id = ++_id;
        var handle = Expect(id, new SshWriter().Byte(FxpOpendir).UInt32(id).String(path).ToArray(), FxpHandle, "OPENDIR");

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
                    allowStatus: true);
                if (packet[0] == FxpStatus)
                    break;   // 读到头:服务端用 EOF 收尾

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
            CloseHandle(handleBlob);
        }

        return entries
            .OrderByDescending(e => e.IsDirectory)
            .ThenBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();
    }

    /// <summary>
    /// STAT:查一个路径的属性。不存在时返回 null(服务端回「文件不存在」),
    /// 续传前靠它判断对面已经有多少字节。
    /// </summary>
    public SftpEntry? Stat(string path)
    {
        var id = ++_id;
        byte[] packet;
        try
        {
            packet = Expect(id, new SshWriter().Byte(FxpStat).UInt32(id).String(path).ToArray(), FxpAttrs, "STAT");
        }
        catch (SftpException ex) when (ex.Code == 2)
        {
            return null;
        }

        var attributes = ReadAttributes(new SshReader(packet, 5));
        var trimmed = path.TrimEnd('/');
        var name = trimmed[(trimmed.LastIndexOf('/') + 1)..];
        var directory = attributes.Permissions is { } mode && (mode & 0xF000) == 0x4000;
        return new SftpEntry(name, path, directory, attributes.Size ?? 0, attributes.Modified ?? DateTime.MinValue);
    }

    public void CreateDirectory(string path)
    {
        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpMkdir).UInt32(id).String(path).UInt32(0).ToArray());
    }

    public void DeleteFile(string path)
    {
        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpRemove).UInt32(id).String(path).ToArray());
    }

    public void DeleteDirectory(string path)
    {
        var id = ++_id;
        Call(id, new SshWriter().Byte(FxpRmdir).UInt32(id).String(path).ToArray());
    }

    public void Rename(string oldPath, string newPath)
    {
        var id = ++_id;
        Call(id, new SshWriter().Byte(18).UInt32(id).String(oldPath).String(newPath).ToArray());
    }

    /// <summary>
    /// 下载。每块一次往返,所以分块大小就是带宽和时延的折中。
    /// <paramref name="resume"/> 为 true 时从本机已有文件的末尾接着下:
    /// 本机长度 ≥ 远端长度视为已完成/已过期,前者直接收尾,后者从头重下。
    /// </summary>
    public void Download(string remotePath, string localPath, Action<long>? progress, CancellationToken token, bool resume = false)
    {
        lock (_gate)
        {
            var handle = OpenFile(remotePath, OpenRead, "OPEN(读)");
            try
            {
                var directory = Path.GetDirectoryName(localPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);

                long offset = 0;
                if (resume && File.Exists(localPath))
                {
                    var localLength = new FileInfo(localPath).Length;
                    var remote = Stat(remotePath);
                    if (remote is { IsDirectory: false } && localLength > 0 && remote.Size >= localLength)
                    {
                        if (remote.Size == localLength)
                        {
                            progress?.Invoke(localLength);
                            return;   // 已经下完了,一个字节都不用再拉
                        }
                        offset = localLength;
                    }
                }

                using var file = offset > 0
                    ? new FileStream(localPath, FileMode.Open, FileAccess.Write, FileShare.None)
                    : File.Create(localPath);
                file.Seek(offset, SeekOrigin.Begin);

                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    byte[] chunk;
                    try
                    {
                        chunk = ReadChunk(handle, offset, BlockSize);
                    }
                    catch (SftpException ex) when (ex.Code == 1)
                    {
                        break;   // EOF
                    }

                    if (chunk.Length == 0)
                        break;

                    file.Write(chunk, 0, chunk.Length);
                    offset += chunk.Length;
                    progress?.Invoke(offset);
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    /// <summary>
    /// 上传。<paramref name="resume"/> 为 true 时从远端已有文件的末尾接着传:
    /// 远端长度等于本机长度视为已完成;远端比本机还长说明对面是旧文件,从头重传。
    /// </summary>
    public void Upload(string localPath, string remotePath, Action<long>? progress, CancellationToken token, bool resume = false)
    {
        lock (_gate)
        {
            using var file = File.OpenRead(localPath);

            long offset = 0;
            var flags = OpenWrite | OpenCreate | OpenTruncate;
            if (resume)
            {
                var remote = Stat(remotePath);
                if (remote is { IsDirectory: false } && remote.Size > 0 && remote.Size <= file.Length)
                {
                    if (remote.Size == file.Length)
                    {
                        progress?.Invoke(file.Length);
                        return;   // 对面已经是完整的了
                    }
                    offset = remote.Size;
                    flags = OpenWrite;   // 不截断,接着写
                }
            }

            var handle = OpenFile(remotePath, flags, "OPEN(写)");
            try
            {
                var buffer = new byte[BlockSize];
                file.Seek(offset, SeekOrigin.Begin);

                while (true)
                {
                    token.ThrowIfCancellationRequested();

                    var read = file.Read(buffer, 0, buffer.Length);
                    if (read <= 0)
                        break;

                    var payload = new byte[read];
                    Buffer.BlockCopy(buffer, 0, payload, 0, read);

                    var id = ++_id;
                    var writer = new SshWriter().Byte(FxpWrite).UInt32(id).String(handle);
                    WriteUInt64(writer, (ulong)offset);
                    writer.String(payload);
                    Expect(id, writer.ToArray(), FxpStatus, "WRITE");

                    offset += read;
                    progress?.Invoke(offset);
                }
            }
            finally
            {
                CloseHandle(handle);
            }
        }
    }

    private byte[] OpenFile(string path, uint flags, string what)
    {
        var id = ++_id;
        var packet = Expect(id, new SshWriter().Byte(FxpOpen).UInt32(id).String(path).UInt32(flags).UInt32(0).ToArray(),
            FxpHandle, what);
        return new SshReader(packet, 5).String();
    }

    private byte[] ReadChunk(byte[] handle, long offset, int length)
    {
        var id = ++_id;
        var writer = new SshWriter().Byte(FxpRead).UInt32(id).String(handle);
        WriteUInt64(writer, (ulong)offset);
        writer.UInt32((uint)length);

        var packet = Expect(id, writer.ToArray(), FxpData, "READ");
        return new SshReader(packet, 5).String();
    }

    private void CloseHandle(byte[] handle)
    {
        try
        {
            var id = ++_id;
            Call(id, new SshWriter().Byte(FxpClose).UInt32(id).String(handle).ToArray());
        }
        catch (Exception ex) when (ex is SshException or SftpException or IOException or ObjectDisposedException)
        {
            // 关句柄失败不影响已经拿到的数据
        }
    }

    private static void WriteUInt64(SshWriter writer, ulong value)
    {
        var raw = new byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(raw, value);
        writer.Raw(raw);
    }

    /// <summary>NAME 包里的一条:文件名、长格式、属性。</summary>
    private static SftpEntry ReadEntry(SshReader reader, string basePath)
    {
        var name = reader.Text();
        reader.Text();   // longname(像 ls -l 那一行),界面自己拼,不用它
        var attributes = ReadAttributes(reader);

        var directory = attributes.Permissions is { } mode && (mode & 0xF000) == 0x4000;
        var fullPath = basePath.Length == 0 || basePath.EndsWith('/')
            ? basePath + name
            : basePath + "/" + name;

        return new SftpEntry(name, fullPath, directory, attributes.Size ?? 0, attributes.Modified ?? DateTime.MinValue);
    }

    private static (long? Size, uint? Permissions, DateTime? Modified) ReadAttributes(SshReader reader)
    {
        var flags = reader.UInt32();

        long? size = null;
        uint? permissions = null;
        DateTime? modified = null;

        if ((flags & 0x1) != 0)
            size = (long)reader.UInt64();
        if ((flags & 0x2) != 0)
        {
            reader.UInt32();   // uid
            reader.UInt32();   // gid
        }
        if ((flags & 0x4) != 0)
            permissions = reader.UInt32();
        if ((flags & 0x8) != 0)
        {
            reader.UInt32();   // atime
            var mtime = reader.UInt32();
            modified = DateTimeOffset.FromUnixTimeSeconds(mtime).LocalDateTime;
        }

        return (size, permissions, modified);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_closed)
            {
                _transport.Dispose();
                return;
            }

            _closed = true;
            try
            {
                _transport.WriteMessage(new SshWriter().Byte(97).UInt32(_remoteChannel).ToArray());
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
            {
                // 拆通道本来就是尽力而为
            }

            _transport.Dispose();
        }

        try
        {
            _link.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }
    }
}
