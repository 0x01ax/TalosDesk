using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// VMess AEAD 的线格式。这里钉住的每一条都曾经写错过,而写错后的现象完全一样:
/// 服务端一句认证失败就掐断连接(本地 Xray 日志是 invalid user > user do not exist),
/// 上层只看到「TCP 连上了、握手没成功」,于是一整份订阅被判成全体不可用。
///
/// cmdKey 与 KDF 用的是 v2ray / Xray 的固定向量,不是由本实现自己算出来的期望值 ——
/// 这两处都出现过「自己验自己永远通过」的情况。
/// </summary>
public class VmessTunnelTests
{
    private const string Uuid = "436f6888-9527-3624-b544-4b3f01f7f5fb";

    [Fact]
    public void CmdKeyHashesUuidTogetherWithTheFixedSalt()
    {
        // v2ray / Xray 的 protocol.NewID:md5(uuid.Bytes() || "c48619fe-8f02-49e0-b9e9-edf763e17e21")。
        // 少了这段固定尾巴,自己写的解析器怎么验都自洽,真服务端永远认不出用户。
        var uuid = TunnelCrypto.UuidBytes(Uuid);

        var cmdKey = VmessProtocol.CmdKey(uuid);

        Assert.Equal("E9D26BE49C96BBA7B6FEBC931E168646", Convert.ToHexString(cmdKey));
        // 顺带钉住「无盐版本确实不同」,免得有人把这里改回 md5(uuid) 还以为等价。
        Assert.NotEqual(Convert.ToHexString(MD5.HashData(uuid)), Convert.ToHexString(cmdKey));
    }

    [Fact]
    public void KdfMatchesTheV2rayReferenceVector()
    {
        // 向量抄自 v2ray-core 的 proxy/vmess/aead/kdf_test.go:TestKDFValue。
        var key = Encoding.ASCII.GetBytes("Demo Key for KDF Value Test");
        var path = new[]
        {
            Encoding.ASCII.GetBytes("Demo Path for KDF Value Test"),
            Encoding.ASCII.GetBytes("Demo Path for KDF Value Test2"),
            Encoding.ASCII.GetBytes("Demo Path for KDF Value Test3"),
        };

        var derived = VmessProtocol.Kdf(key, path);

        // 这一条同时排除两种常见写法:把逐层中间结果当成待 HMAC 的消息,
        // 以及漏掉最内层的 "VMess AEAD KDF" 盐。
        Assert.Equal("53e9d7e1bd7bd25022b71ead07d8a596efc8a845c7888652fd684b4903dc8892",
            Convert.ToHexStringLower(derived));
    }

    [Fact]
    public void RequestHeaderKeepsIvBeforeKeyAndPortBeforeAddress()
    {
        var bodyKey = Enumerable.Range(1, 16).Select(i => (byte)i).ToArray();
        var bodyIv = Enumerable.Range(0xA0, 16).Select(i => (byte)i).ToArray();
        const string host = "example.com";

        var header = VmessTunnel.BuildRequestHeader(host, 443, bodyKey, bodyIv, security: 3);

        Assert.Equal((byte)1, header[0]);           // 版本
        Assert.Equal(bodyIv, header[1..17]);        // IV 在 Key 前面
        Assert.Equal(bodyKey, header[17..33]);
        Assert.Equal((byte)0, header[33]);          // 响应头认证
        Assert.Equal((byte)0x01, header[34]);       // 选项:ChunkStream
        Assert.Equal(3, header[35] & 0x0F);         // 安全方式:AES-128-GCM
        Assert.Equal((byte)0, header[36]);          // 保留字节
        Assert.Equal((byte)0x01, header[37]);       // 命令:TCP
        Assert.Equal((ushort)443, BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(38))); // 端口在前
        Assert.Equal((byte)0x02, header[40]);       // 地址类型:域名
        Assert.Equal((byte)host.Length, header[41]);
        Assert.Equal(host, Encoding.ASCII.GetString(header, 42, host.Length));

        var addressEnd = 42 + host.Length;
        var fnvAt = header.Length - 4;
        Assert.Equal(header[35] >> 4, fnvAt - addressEnd); // 填充写在地址之后
        Assert.Equal(VmessProtocol.Fnv1a32(header.AsSpan(0, fnvAt)),
            BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(fnvAt)));
    }

    [Theory]
    [InlineData("auto", 3)]
    [InlineData("aes-128-gcm", 3)]
    [InlineData("chacha20-poly1305", 3)] // body 一律按 AES 发,但绝不能填 AUTO(2)
    [InlineData("none", 5)]
    [InlineData("zero", 5)]
    public void SecurityNibbleNeverSendsAutoOrZero(string method, int expected)
    {
        // 服务端按这个半字节选 body 解密方式:AUTO(2) 它自己再判一次就会走 chacha;
        // ZERO(6) 在 DecodeRequestBody 里根本没有分支,落到 default 直接报错。
        Assert.Equal((byte)expected, VmessTunnel.SecurityNibbleFor(method));
    }

    [Fact]
    public async Task ChunkLengthCountsPayloadPlusAeadTag()
    {
        var (bodyKey, bodyIv) = RepeatKeys(0x2A, 0x51);
        using var wire = new MemoryStream();
        await using var stream = new VmessStream(wire, bodyKey, bodyIv, "aes-128-gcm");

        await stream.WriteAsync(new byte[] { 0x47, 0x45, 0x54 });

        var bytes = wire.ToArray();
        // 长度字段是明文,值是「载荷 + 16 字节 tag」。只写裸载荷长度,服务端会少读 16 字节,
        // 表现是「隧道通了但每个请求都超时」。
        Assert.Equal((ushort)(3 + AeadCipher.TagSize), BinaryPrimitives.ReadUInt16BigEndian(bytes));
        Assert.Equal(2 + 3 + AeadCipher.TagSize, bytes.Length);

        // 再用同一套派生解回来:nonce 的「计数在前、IV 尾巴在后」排列也一起钉住。
        using var cipher = new AeadCipher("aes-128-gcm", bodyKey);
        var nonce = new byte[AeadCipher.NonceSize];
        VmessProtocol.WriteBodyNonce(nonce, bodyIv, 0);
        var plain = new byte[3];
        cipher.Decrypt(nonce, bytes.AsSpan(2, 3), bytes.AsSpan(5), plain);
        Assert.Equal("GET", Encoding.ASCII.GetString(plain));
    }

    [Fact]
    public async Task ResponseHeaderIsConsumedBeforeTheFirstDataBytes()
    {
        var (bodyKey, bodyIv) = RepeatKeys(0x2A, 0x51);
        using var wire = new MemoryStream();
        WriteResponseHeader(wire, bodyKey, bodyIv);
        // 收方向的分块不是用请求那套 key/IV,而是各自 SHA256 后的前 16 字节。
        WriteDataChunk(wire, SHA256.HashData(bodyKey)[..16], SHA256.HashData(bodyIv)[..16],
            "HTTP/1.1"u8, counter: 0);
        wire.Position = 0;

        await using var stream = new VmessStream(wire, bodyKey, bodyIv, "aes-128-gcm");
        var buffer = new byte[16];
        var read = await stream.ReadAsync(buffer);

        // 不读掉那段响应头,上层看到的第一字节会是响应头里的 0,HTTP 变成 "\0...",
        // TLS 记录头被读成 0x0000,报出来的是「帧长度非法」。
        Assert.Equal("HTTP/1.1", Encoding.ASCII.GetString(buffer, 0, read));
    }

    [Fact]
    public async Task EmptyChunkMeansEndOfStream()
    {
        var (bodyKey, bodyIv) = RepeatKeys(0x2A, 0x51);
        using var wire = new MemoryStream();
        WriteResponseHeader(wire, bodyKey, bodyIv);
        // 服务端用「长度 = 16、只有 tag」的空块表示正文结束,不是长度 0。
        wire.Write(new byte[] { 0x00, (byte)AeadCipher.TagSize });
        wire.Write(new byte[AeadCipher.TagSize]);
        wire.Position = 0;

        await using var stream = new VmessStream(wire, bodyKey, bodyIv, "aes-128-gcm");

        Assert.Equal(0, await stream.ReadAsync(new byte[8]));
    }

    private static (byte[] Key, byte[] Iv) RepeatKeys(byte key, byte iv) =>
        (Enumerable.Repeat(key, 16).ToArray(), Enumerable.Repeat(iv, 16).ToArray());

    /// <summary>
    /// 按 v2ray 的 EncodeResponseHeader 写出合法响应头:18 字节加密长度块 + 加密的头负载,
    /// 负载明文的第一个字节必须是请求里那个响应头认证值(0)。
    /// </summary>
    private static void WriteResponseHeader(Stream wire, byte[] bodyKey, byte[] bodyIv)
    {
        var responseKey = SHA256.HashData(bodyKey)[..16];
        var responseIv = SHA256.HashData(bodyIv)[..16];

        using var lengthCipher = new AeadCipher("aes-128-gcm",
            VmessProtocol.KdfText(responseKey, VmessProtocol.SaltResponseLengthKey)[..16]);
        using var payloadCipher = new AeadCipher("aes-128-gcm",
            VmessProtocol.KdfText(responseKey, VmessProtocol.SaltResponsePayloadKey)[..16]);
        var lengthNonce = VmessProtocol.KdfText(responseIv, VmessProtocol.SaltResponseLengthNonce)[..12];
        var payloadNonce = VmessProtocol.KdfText(responseIv, VmessProtocol.SaltResponsePayloadNonce)[..12];

        // 明文 = 响应头认证(0) + 选项 + 命令 + 命令追加数据长度。
        var payload = new byte[] { 0, 0, 1, 0, 0 };
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)payload.Length);

        var lengthBlock = new byte[2 + AeadCipher.TagSize];
        lengthCipher.Encrypt(lengthNonce, length, lengthBlock.AsSpan(0, 2), lengthBlock.AsSpan(2));
        wire.Write(lengthBlock);

        var block = new byte[payload.Length + AeadCipher.TagSize];
        payloadCipher.Encrypt(payloadNonce, payload, block.AsSpan(0, payload.Length), block.AsSpan(payload.Length));
        wire.Write(block);
    }

    private static void WriteDataChunk(Stream wire, byte[] recvKey, byte[] recvIv, ReadOnlySpan<byte> payload, int counter)
    {
        var length = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(length, (ushort)(payload.Length + AeadCipher.TagSize));
        wire.Write(length);

        using var cipher = new AeadCipher("aes-128-gcm", recvKey);
        var nonce = new byte[AeadCipher.NonceSize];
        VmessProtocol.WriteBodyNonce(nonce, recvIv, counter);

        var block = new byte[payload.Length + AeadCipher.TagSize];
        cipher.Encrypt(nonce, payload, block.AsSpan(0, payload.Length), block.AsSpan(payload.Length));
        wire.Write(block);
    }
}
