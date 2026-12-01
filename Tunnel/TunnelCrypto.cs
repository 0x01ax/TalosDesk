using System.Buffers.Binary;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.Tunnel;

/// <summary>
/// 目标地址的编码风格。两套标准的类型值不一样,传错能编出语法合法但语义完全错的报文。
/// </summary>
internal enum TargetStyle
{
    /// <summary>SOCKS5:1=IPv4、3=域名、4=IPv6;端口在后。SS / Trojan 用。</summary>
    Socks5,

    /// <summary>VLESS / VMess:1=IPv4、2=域名、3=IPv6;端口在前。</summary>
    Vless,
}

/// <summary>
/// 各协议共用的密钥派生与地址编码。全部是纯函数,可以脱离网络钉单测。
/// </summary>
internal static class TunnelCrypto
{
    /// <summary>
    /// SS 经典口令 → 主密钥。规范沿用 OpenSSL 的 EVP_BytesToKey:
    /// 反复 md5(previous + password) 拼到够长为止。
    /// </summary>
    public static byte[] EvpBytesToKey(string password, int keySize)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        var key = new List<byte>(keySize + 16);
        byte[] previous = Array.Empty<byte>();

        while (key.Count < keySize)
        {
            var input = new byte[previous.Length + passwordBytes.Length];
            previous.CopyTo(input, 0);
            passwordBytes.CopyTo(input, previous.Length);
            previous = MD5.HashData(input);
            key.AddRange(previous);
        }

        return key.GetRange(0, keySize).ToArray();
    }

    /// <summary>SS AEAD 的子密钥:HKDF-SHA1(主密钥, salt, "ss-subkey")。</summary>
    public static byte[] HkdfSha1(byte[] masterKey, byte[] salt, string info, int length)
    {
        var output = new byte[length];
        HKDF.DeriveKey(HashAlgorithmName.SHA1, masterKey, output, salt, Encoding.ASCII.GetBytes(info));
        return output;
    }

    public static byte[] HmacSha256(byte[] key, byte[] data) => HMACSHA256.HashData(key, data);

    public static byte[] HmacSha256(byte[] key, string text) =>
        HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// 目标地址的编码。这里有两种互不兼容的「同一件事」:
    /// SOCKS5 用 1=IPv4、3=域名、4=IPv6,端口在后;
    /// VLESS / VMess 用 1=IPv4、2=域名、3=IPv6,端口在前。
    ///
    /// 【为什么必须分开】它们的域名与 IPv6 类型值是交叉的:按 SOCKS5 把域名写成 3,
    /// VLESS 那头会当成 IPv6 去读 16 字节地址 —— 地址被吃掉,后续字节全被当成要转发
    /// 的载荷,服务端立刻关掉连接(实际上是 1000 正常关闭,一点线索都不给)。
    /// </summary>
    public static byte[] TargetAddress(string host, int port, TargetStyle style)
    {
        var portFirst = style == TargetStyle.Vless;
        var (atyp, address) = EncodeHost(host, style);
        var result = new byte[1 + address.Length + 2];
        var at = 0;

        if (portFirst)
        {
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at), (ushort)port);
            at += 2;
        }

        result[at++] = atyp;
        address.CopyTo(result, at);
        at += address.Length;

        if (!portFirst)
        {
            BinaryPrimitives.WriteUInt16BigEndian(result.AsSpan(at), (ushort)port);
        }

        return result;
    }

    private static (byte Atyp, byte[] Address) EncodeHost(string host, TargetStyle style)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return (style == TargetStyle.Socks5 ? (byte)0x04 : (byte)0x03, ip.GetAddressBytes());

            return ((byte)0x01, ip.GetAddressBytes());
        }

        // 国际化域名要走 punycode,否则服务端会找一个不存在的名字。
        string ascii;
        try
        {
            ascii = new IdnMapping().GetAscii(host);
        }
        catch (ArgumentException)
        {
            ascii = host;
        }

        var bytes = Encoding.ASCII.GetBytes(ascii);
        if (bytes.Length > 255)
            throw new TunnelException($"域名过长:{host}");

        var address = new byte[1 + bytes.Length];
        address[0] = (byte)bytes.Length;
        bytes.CopyTo(address, 1);
        return (style == TargetStyle.Socks5 ? (byte)0x03 : (byte)0x02, address);
    }

    /// <summary>UUID 的 16 字节表示(接受带连字符的写法)。</summary>
    public static byte[] UuidBytes(string uuid)
    {
        var hex = uuid.Replace("-", "", StringComparison.Ordinal);
        if (hex.Length != 32)
            throw new TunnelException($"用户 id 不是合法的 UUID:{uuid}");
        return Convert.FromHexString(hex);
    }
}
