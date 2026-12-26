using System.Buffers.Binary;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

internal enum TalosPacket : byte
{
    Challenge = 1, Authenticate, Permission, Frame, Key, Text, Pointer, Wheel,
    ModeRequest, Refresh, Clipboard, Ping, Close
}

/// <summary>TLK1：固定版本头 + 类型 + 大端长度。TLS 内仍严格限制包长及消息类型。</summary>
internal sealed class TalosWire(Stream stream) : IDisposable
{
    internal const int MaxPayload = 10 * 1024 * 1024;
    private readonly SemaphoreSlim _write = new(1, 1);
    public async Task Send(TalosPacket type, byte[] payload, CancellationToken token)
    {
        if (type is < TalosPacket.Challenge or > TalosPacket.Close
            || payload.Length > (type == TalosPacket.Frame ? MaxPayload : 65536))
            throw new InvalidDataException("TalosLink 报文过大或类型非法");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await _write.WaitAsync(timeout.Token).ConfigureAwait(false);
        try
        {
            byte[] header = [0x54, 0x4c, 0x4b, 1, (byte)type, 0, 0, 0, 0];
            BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(5), payload.Length);
            await stream.WriteAsync(header, timeout.Token).ConfigureAwait(false);
            await stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
        }
        finally { _write.Release(); }
    }
    public async Task<(TalosPacket Type, byte[] Data)> Read(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var header = new byte[9];
        await stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
        if (!header.AsSpan(0, 4).SequenceEqual(new byte[] { 0x54, 0x4c, 0x4b, 1 })
            || header[4] is < 1 or > (byte)TalosPacket.Close)
            throw new InvalidDataException("TalosLink 版本或消息类型不支持");
        var count = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5));
        // 帧以外的所有消息都不能迫使受控端分配大块内存。
        var limit = header[4] == (byte)TalosPacket.Frame ? MaxPayload : 65536;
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
    public static byte[] Proof(string password, byte[] nonce, TalosMode mode, string clientFingerprint, string serverFingerprint)
    {
        var key = Rfc2898DeriveBytes.Pbkdf2(password, nonce, 100000, HashAlgorithmName.SHA256, 32);
        try
        {
            return HMACSHA256.HashData(key, Pack(w =>
            {
                w.Write(nonce); w.Write((byte)mode);
                Text(w, clientFingerprint); Text(w, serverFingerprint);
            }));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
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
