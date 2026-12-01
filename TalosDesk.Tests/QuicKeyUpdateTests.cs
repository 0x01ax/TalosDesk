using TalosDesk.Quic;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 1-RTT 密钥更新(RFC 9001 §6)。真机上大流量时服务端会换一次密钥并把
/// 短头的相位位翻转,客户端不会换就会从那一个包起全部 AEAD 失败 ——
/// 现象是「正文读到几十 KB 后彻底断流」。这里钉住两件事:下一把密钥
/// 只能从 secret 派生,以及相位位确实写在包头里、能原样读回来。
/// </summary>
public class QuicKeyUpdateTests
{
    private static byte[] Secret(byte start)
    {
        var secret = new byte[32];
        for (var i = 0; i < secret.Length; i++)
            secret[i] = (byte)(start + i);
        return secret;
    }

    [Fact]
    public void TheNextSecretIsDerivedFromTheOldOneAndDiffers()
    {
        var current = Secret(0);
        var next = QuicHkdf.NextTrafficSecret(current);

        Assert.Equal(32, next.Length);
        Assert.NotEqual(current, next);

        // 再派生一次结果必须稳定(同样输入同样输出),否则双方永远对不上。
        Assert.Equal(next, QuicHkdf.NextTrafficSecret(current));
        Assert.NotEqual(next, QuicHkdf.NextTrafficSecret(next));
    }

    [Fact]
    public void TheNextKeysCannotOpenAPacketSealedWithTheOldKeys()
    {
        var currentKeys = QuicHkdf.DerivePacketKeys(Secret(0));
        var nextKeys = QuicHkdf.DerivePacketKeys(QuicHkdf.NextTrafficSecret(Secret(0)));

        var dcid = new byte[8];
        var packet = QuicPacket.BuildShort(dcid, 7, new byte[8], nextKeys, 2, keyPhase: 1);

        Assert.False(QuicPacket.TryParse(packet, currentKeys, 8, out _, out _, out _));
        Assert.True(QuicPacket.TryParse(packet, nextKeys, 8, out _, out _, out _));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void TheKeyPhaseBitSurvivesTheHeaderProtection(int keyPhase)
    {
        var keys = QuicHkdf.DerivePacketKeys(Secret(0));
        var dcid = new byte[8];
        // 载荷不能太短:包头保护要从「包号起点 + 4」取 16 字节样本。
        var frames = new byte[8];
        frames[0] = 0x01;   // PING
        var packet = QuicPacket.BuildShort(dcid, 3, frames, keys, 2, keyPhase);

        Assert.True(QuicPacket.TryParse(packet, keys, 8, out var header, out var plain, out var error),
            error?.Message);

        Assert.Equal(keyPhase, header!.KeyPhase);
        Assert.Equal(frames, plain);
    }

    /// <summary>
    /// 真机上的 Hysteria2 节点换密钥时只换载荷密钥,包头保护继续用旧的。
    /// 按 RFC 9001 的「三件套一起换」去试就会全部失败,且失败的包用旧 hp
    /// 解掩码后包号完全正确 —— 这就是当初看不透的那个现场。
    /// </summary>
    [Fact]
    public void APeerThatRotatesOnlyThePayloadKeysIsStillUnderstood()
    {
        var currentSecret = Secret(0);
        var current = QuicHkdf.DerivePacketKeys(currentSecret);
        var nextSecret = QuicHkdf.NextTrafficSecret(currentSecret);
        var next = QuicHkdf.DerivePacketKeys(nextSecret);

        // 对端:载荷用新钥、包头保护还用旧钥。
        var peer = new QuicPacketKeys(next.Key, next.Iv, current.Hp);
        var frames = new byte[8];
        frames[0] = 0x01;   // PING
        var packet = QuicPacket.BuildShort(new byte[8], 9, frames, peer, 2, keyPhase: 1);

        // 旧密钥当然打不开。
        Assert.False(QuicPacket.TryParse(packet, current, 8, out _, out _, out _));

        var matched = false;
        foreach (var candidate in QuicConnection.BuildNextPhaseCandidates(currentSecret, current.Hp))
        {
            if (!QuicPacket.TryParse(packet, candidate.Keys, 8, out _, out var plain, out _))
            {
                candidate.Keys.Dispose();
                continue;
            }

            matched = true;
            Assert.True(candidate.KeepsHeaderProtection, "应该命中「仅载荷」的候选");
            Assert.Equal(nextSecret, candidate.Secret);
            Assert.Equal(frames, plain);
            candidate.Keys.Dispose();
            break;
        }

        Assert.True(matched, "候选集里必须包含「载荷新/包头旧」这种组合");
        current.Dispose();
        next.Dispose();
        peer.Dispose();
    }

    [Fact]
    public void TheStandardCandidateIsTriedBeforeTheHalfRotatedOne()
    {
        var currentSecret = Secret(0);
        using var current = QuicHkdf.DerivePacketKeys(currentSecret);
        var nextSecret = QuicHkdf.NextTrafficSecret(currentSecret);

        var candidates = QuicConnection.BuildNextPhaseCandidates(currentSecret, current.Hp).Take(2).ToList();

        Assert.False(candidates[0].KeepsHeaderProtection);
        Assert.True(candidates[1].KeepsHeaderProtection);
        Assert.Equal(nextSecret, candidates[0].Secret);
        Assert.Equal(nextSecret, candidates[1].Secret);

        // 两把的载荷密钥相同;差别只在包头保护有没有跟着换。
        Assert.Equal(candidates[0].Keys.Key, candidates[1].Keys.Key);
        Assert.NotEqual(current.Hp, candidates[0].Keys.Hp);
        Assert.Equal(current.Hp, candidates[1].Keys.Hp);

        foreach (var candidate in candidates)
            candidate.Keys.Dispose();
    }
}
