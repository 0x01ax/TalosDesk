using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Digests;

namespace TalosDesk.Tunnel;

/// <summary>
/// Trojan:在 TLS 里先报一串口令哈希,再照 SOCKS5 的地址格式说出目标。
///
/// 请求头: hex(SHA224(口令)) + CRLF + 命令(0x01 CONNECT) + 目标地址 + CRLF
/// 之后就是纯字节透传,加密全靠 TLS —— 所以它必须 UseTls。
/// </summary>
public sealed class TrojanTunnel : ITunnel
{
    private readonly TunnelNode _node;

    public TrojanTunnel(TunnelNode node) => _node = node;

    public string Describe => $"Trojan {_node.Endpoint}";

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken ct)
    {
        if (!_node.UseTls)
            throw new TunnelException($"{_node.Name}: Trojan 必须启用 TLS");

        var password = _node.ReadPassword();
        if (string.IsNullOrEmpty(password))
            throw new TunnelException($"{_node.Name}: 缺少 Trojan 口令");

        var outer = await TunnelDialer.DialAsync(_node, ct).ConfigureAwait(false);
        try
        {
            var hash = Convert.ToHexString(Sha224(Encoding.UTF8.GetBytes(password))).ToLowerInvariant();

            var address = TunnelCrypto.TargetAddress(host, port, TargetStyle.Socks5);
            var header = new byte[hash.Length + 2 + 1 + address.Length + 2];

            var at = 0;
            Encoding.ASCII.GetBytes(hash).CopyTo(header, at);
            at += hash.Length;
            header[at++] = (byte)'\r';
            header[at++] = (byte)'\n';
            header[at++] = 0x01; // CONNECT
            address.CopyTo(header, at);
            at += address.Length;
            header[at++] = (byte)'\r';
            header[at] = (byte)'\n';

            await outer.WriteAsync(header, ct).ConfigureAwait(false);
            await outer.FlushAsync(ct).ConfigureAwait(false);
            return outer;
        }
        catch
        {
            outer.Dispose();
            throw;
        }
    }

    /// <summary>SHA-224:.NET 只集成了 256/384/512,这一份直接用 BouncyCastle(项目已引)。</summary>
    internal static byte[] Sha224(byte[] input)
    {
        var digest = new Sha224Digest();
        digest.BlockUpdate(input, 0, input.Length);
        var result = new byte[digest.GetDigestSize()];
        digest.DoFinal(result, 0);
        return result;
    }
}
