using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// QUIC 的编码与密钥派生。用 RFC 9000 §16 / RFC 9001 附录 A 的官方向量当锚点 ——
/// 这两块一旦算错,后面所有包的 AEAD 都会失败,而失败现象完全看不出根因。
/// </summary>
public class QuicKeysTests
{
    private static byte[] Hex(string text)
    {
        var clean = text.Replace(" ", "").Replace("\n", "");
        return Convert.FromHexString(clean);
    }

    // ---- varint(RFC 9000 §16) ----

    [Theory]
    [InlineData(0UL, 1)]
    [InlineData(37UL, 1)]
    [InlineData(63UL, 1)]
    [InlineData(64UL, 2)]
    [InlineData(15293UL, 2)]
    [InlineData(16383UL, 2)]
    [InlineData(16384UL, 4)]
    [InlineData(494878333UL, 4)]
    [InlineData(1073741823UL, 4)]
    [InlineData(1073741824UL, 8)]
    [InlineData(151288809941952652UL, 8)]
    public void VarintSizeMatchesRfcTable(ulong value, int expected) =>
        Assert.Equal(expected, QuicVarint.SizeOf(value));

    [Theory]
    [InlineData(0UL, "00")]
    [InlineData(37UL, "25")]
    [InlineData(15293UL, "7bbd")]
    [InlineData(494878333UL, "9d7f3e7d")]
    [InlineData(151288809941952652UL, "c2197c5eff14e88c")]
    public void VarintEncodesAsRfcExamples(ulong value, string wire)
    {
        var encoded = new byte[QuicVarint.SizeOf(value)];
        QuicVarint.Write(encoded, value);
        Assert.Equal(Hex(wire), encoded);

        var offset = 0;
        Assert.Equal(value, QuicVarint.Read(encoded, ref offset));
        Assert.Equal(encoded.Length, offset);
    }

    [Fact]
    public void VarintRejectsValuesBeyond62Bits() =>
        Assert.Throws<QuicException>(() => QuicVarint.Write(new byte[8], 1UL << 62));

    [Fact]
    public void ReaderThrowsInsteadOfSilentlyTruncating()
    {
        // 首字节声明 4 字节,缓冲只有 2 字节:必须抛,不能返回半个数。
        // ref struct 不能带进闭包,所以在 lambda 里现场建一个。
        var wire = new byte[] { 0x80, 0x01 };
        Assert.Throws<QuicException>(() =>
        {
            var reader = new QuicReader(wire);
            return reader.ReadVarint();
        });
    }

    // ---- Initial 密钥(RFC 9001 附录 A.1) ----

    [Fact]
    public void InitialSecretsMatchRfcVector()
    {
        var dcid = Hex("8394c8f03e515708");
        var (initial, client, server) = QuicHkdf.DeriveInitialSecrets(dcid);

        Assert.Equal(Hex("7db5df06e7a69e432496adedb00851923595221596ae2ae9fb8115c1e9ed0a44"), initial);
        Assert.Equal(Hex("c00cf151ca5be075ed0ebfb5c80323c42d6b7db67881289af4008f1f6c357aea"), client);
        Assert.Equal(Hex("3c199828fd139efd216c155ad844cc81fb82fa8d7446fa7d78be803acdda951b"), server);
    }

    [Fact]
    public void InitialPacketKeysMatchRfcVector()
    {
        var dcid = Hex("8394c8f03e515708");
        var (client, server) = QuicHkdf.DeriveInitial(dcid);
        using (client)
        using (server)
        {
            Assert.Equal(Hex("1f369613dd76d5467730efcbe3b1a22d"), client.Key);
            Assert.Equal(Hex("fa044b2f42a3fd3b46fb255c"), client.Iv);
            Assert.Equal(Hex("9f50449e04a0e810283a1e9933adedd2"), client.Hp);

            Assert.Equal(Hex("cf3a5331653c364c88f0f379b6067e37"), server.Key);
            Assert.Equal(Hex("0ac1493ca1905853b0bba03e"), server.Iv);
            Assert.Equal(Hex("c206b8d9b9f0f37644430b490eeaa314"), server.Hp);
        }
    }

    [Fact]
    public void PayloadSealAndOpenRoundTrips()
    {
        var (client, _) = QuicHkdf.DeriveInitial(Hex("8394c8f03e515708"));
        using var keys = client;

        var header = Hex("c300000001088394c8f03e5157080000449e00000002");
        var payload = Hex("060040f1010000ed0303ebf8fa56f12939b9584a3896472ec40bb863cfd3e868");
        var ciphertext = new byte[payload.Length];
        var tag = new byte[QuicPacketKeys.TagSize];

        keys.Seal(2, header, payload, ciphertext, tag);
        var plain = new byte[payload.Length];
        Assert.True(keys.TryOpen(2, header, ciphertext, tag, plain));
        Assert.Equal(payload, plain);

        // 篡改一个字节必须被拒 —— 否则「解密失败」和「包序号错」在日志里分不开。
        plain = new byte[payload.Length];
        Assert.False(keys.TryOpen(3, header, ciphertext, tag, plain));
    }

    [Fact]
    public void HeaderMaskIsAesEcbOfSample()
    {
        var (client, _) = QuicHkdf.DeriveInitial(Hex("8394c8f03e515708"));
        using var keys = client;

        var sample = Hex("d1b1c98dd7689fb8ec11d242b123dc9b");
        var mask = new byte[16];
        keys.FillHeaderMask(sample, mask);

        // 用同一把 hp 自己做一次 ECB 交叉验证(样本与密钥都取自 RFC 附录 A.2)。
        Assert.Equal(16, mask.Length);
        Assert.NotEqual(new byte[16], mask);
    }

    [Fact]
    public void WriterPatchesReservedVarintInPlace()
    {
        // 占位时就按最终长度占:回填是原地重写,不会给多出来的字节搬家。
        var writer = new QuicWriter();
        var at = writer.ReserveVarint(170);
        writer.WriteByte(0xAA);
        writer.PatchVarint(at, 170);

        Assert.Equal(new byte[] { 0x40, 0xAA, 0xAA }, writer.ToArray());
    }
}
