using System.Text;
using Org.BouncyCastle.Crypto.Engines;
using Org.BouncyCastle.Crypto.Parameters;

namespace TalosDesk.Vnc;

/// <summary>
/// VNC 认证(RFB 里的 security type 2):服务端给 16 字节挑战,
/// 客户端拿口令当 DES 密钥加密后回传。
///
/// 两个容易踩的点:
/// 1) 口令只取前 8 字节,不足的补 0;
/// 2) 每个字节的位序要反过来 —— VNC 是把字节的 LSB 当 DES 密钥的最高位用的,
///    不反转的话错误口令和正确口令都会「认证通过」在半数机器上,实际是废的。
/// </summary>
public static class VncAuth
{
    public static byte[] Respond(string password, ReadOnlySpan<byte> challenge16)
    {
        if (challenge16.Length != 16)
            throw new VncException($"VNC 挑战长度不对: {challenge16.Length}");

        var key = BuildKey(password);
        var engine = new DesEngine();
        engine.Init(true, new KeyParameter(key));

        var response = new byte[16];
        engine.ProcessBlock(challenge16[..8].ToArray(), 0, response, 0);
        engine.ProcessBlock(challenge16[8..].ToArray(), 0, response, 8);
        return response;
    }

    /// <summary>口令 → 8 字节 DES 密钥(截断补零 + 位序反转)。</summary>
    public static byte[] BuildKey(string password)
    {
        var raw = Encoding.Latin1.GetBytes(password ?? string.Empty);
        var key = new byte[8];
        for (var i = 0; i < 8 && i < raw.Length; i++)
            key[i] = Reverse(raw[i]);
        return key;
    }

    private static byte Reverse(byte value)
    {
        var result = 0;
        for (var bit = 0; bit < 8; bit++)
            if ((value & (1 << bit)) != 0)
                result |= 1 << (7 - bit);
        return (byte)result;
    }
}
