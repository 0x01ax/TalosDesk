using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

internal enum TalosPacket : byte
{
    Challenge = 1, Authenticate, Permission, Frame, Key, Text, Pointer, Wheel,
    ModeRequest, Refresh, Clipboard, Ping, Close, Capabilities, Acknowledge, KeyFrameRequest, UdpOffer, Cursor, FrameChunk,
    DesktopState, Resize
}

/// <summary>TLK v5/v6/v7：固定版本头 + 类型 + 大端长度。TLS 内严格限制包长及消息类型。v6 增加桌面状态消息，v7 增加远端画幅跟随 Resize。</summary>
internal sealed class TalosWire(Stream stream, int version = 5) : IDisposable
{
    internal static readonly SslApplicationProtocol V5 = new("taloslink/5");
    internal static readonly SslApplicationProtocol V6 = new("taloslink/6");
    internal static readonly SslApplicationProtocol V7 = new("taloslink/7");
    internal const string VersionMismatchMessage = "TalosLink 版本不兼容，需要 v5 或 v6，请更新连接双方";
    internal static List<SslApplicationProtocol> Protocols => [V7, V6, V5];
    internal static int NegotiatedVersion(SslApplicationProtocol protocol) => protocol == V7 ? 7 : protocol == V6 ? 6 : protocol == V5 ? 5
        : throw new InvalidDataException(VersionMismatchMessage);
    internal static bool IsSupportedVersion(int version) => version is 5 or 6 or 7;
    public int Version { get; internal set; } = version;
    private static TalosPacket LastPacketFor(int version) => version >= 7 ? TalosPacket.Resize : TalosPacket.DesktopState;
    private static int PayloadLimit(TalosPacket type) => type == TalosPacket.Frame ? MaxPayload
        : type == TalosPacket.Cursor ? TalosCursorPacket.MaxPayload : 65536;
    internal const int MaxPayload = 64 * 1024 * 1024;
    private readonly SemaphoreSlim _write = new(1, 1);
    private const int SmallPayload = 4096;
    private readonly byte[] _writeBuffer = new byte[9 + SmallPayload];
    public async Task Send(TalosPacket type, byte[] payload, CancellationToken token)
    {
        if (!IsSupportedVersion(Version) || type < TalosPacket.Challenge || type > LastPacketFor(Version)
            || payload.Length > PayloadLimit(type))
            throw new InvalidDataException("TalosLink 报文过大或类型非法");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await _write.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            _writeBuffer[0] = 0x54; _writeBuffer[1] = 0x4c; _writeBuffer[2] = 0x4b;
            _writeBuffer[3] = (byte)Version; _writeBuffer[4] = (byte)type;
            BinaryPrimitives.WriteInt32BigEndian(_writeBuffer.AsSpan(5, 4), payload.Length);
            if (payload.Length <= SmallPayload)
            {
                // 键鼠、ACK、心跳合并为一次 TLS 写入；锁内复用缓冲，不改变线上字节。
                payload.CopyTo(_writeBuffer, 9);
                await stream.WriteAsync(_writeBuffer.AsMemory(0, 9 + payload.Length), timeout.Token).ConfigureAwait(false);
            }
            else
            {
                // 大帧不为合并报文再复制一次完整负载。
                await stream.WriteAsync(_writeBuffer.AsMemory(0, 9), timeout.Token).ConfigureAwait(false);
                await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
            }
        }
        finally { _write.Release(); }
    }
    public async Task<(TalosPacket Type, byte[] Data)> Read(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var header = new byte[9];
        await stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
        if (!IsSupportedVersion(Version) || header[0] != 0x54 || header[1] != 0x4c || header[2] != 0x4b || header[3] != Version
            || header[4] < 1 || header[4] > (byte)LastPacketFor(Version))
            throw new InvalidDataException("TalosLink 版本或消息类型不支持");
        var count = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
        // 帧以外的所有消息都不能迫使受控端分配大块内存。
        var limit = PayloadLimit((TalosPacket)header[4]);
        if (count < 0 || count > limit) throw new InvalidDataException("TalosLink 报文长度非法");
        var data = new byte[count];
        await stream.ReadExactlyAsync(data, timeout.Token).ConfigureAwait(false);
        return ((TalosPacket)header[4], data);
    }
    public void Dispose() => stream.Dispose();
    public static byte[] Pack(Action<BinaryWriter> action)
    {
        using var memory = new MemoryStream();
        using (var writer = new BinaryWriter(memory, Encoding.UTF8, true)) action(writer);
        return memory.ToArray();
    }
    public static BinaryReader Reader(byte[] data) => new(new MemoryStream(data, false), new UTF8Encoding(false, true));
    public static string ReadText(BinaryReader reader, int maxBytes)
    {
        var count = reader.ReadInt32();
        if (count < 0 || count > maxBytes || count > reader.BaseStream.Length - reader.BaseStream.Position)
            throw new InvalidDataException("TalosLink 文本长度非法");
        return new UTF8Encoding(false, true).GetString(reader.ReadBytes(count));
    }
    public static void Text(BinaryWriter writer, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        writer.Write(bytes.Length);
        writer.Write(bytes);
    }
    public static void End(BinaryReader reader)
    {
        if (reader.BaseStream.Position != reader.BaseStream.Length) throw new InvalidDataException("TalosLink 消息含多余数据");
    }
    public static TalosMode Mode(byte value) => value <= 1 ? (TalosMode)value : throw new InvalidDataException("TalosLink 模式非法");
    public static byte[] Proof(string password, byte[] nonce, TalosMode mode, string clientFingerprint, string serverFingerprint, int version = 5)
    {
        if (!IsSupportedVersion(version) || nonce.Length != 32) throw new InvalidDataException("TalosLink 认证版本非法");
        var key = Rfc2898DeriveBytes.Pbkdf2(password, nonce, 100000, HashAlgorithmName.SHA256, 32);
        try
        {
            return HMACSHA256.HashData(key, Pack(w =>
            {
                Text(w, $"taloslink/{version} authentication");
                w.Write(nonce); w.Write((byte)mode);
                Text(w, clientFingerprint); Text(w, serverFingerprint);
            }));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
    /// <summary>会话续期凭据:由首条 TLS 内随机挑战派生的 256 位密钥,双方各自计算,不经网络传输,也不等于短期验证码。</summary>
    public static string ResumeKey(byte[] nonce)
    {
        if (nonce.Length != 32) throw new InvalidDataException("TalosLink 会话续期参数非法");
        return Convert.ToHexString(HMACSHA256.HashData(nonce, Encoding.UTF8.GetBytes("taloslink/session-resume/1")));
    }
    public static bool IsLan(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        var b = address.GetAddressBytes();
        return b.Length == 4
            ? b[0] == 10 || b[0] == 172 && b[1] is >= 16 and <= 31 || b[0] == 192 && b[1] == 168 || b[0] == 169 && b[1] == 254
            : address.IsIPv6LinkLocal || (b[0] & 0xfe) == 0xfc;
    }
}
