using System.IO;

namespace TalosDesk.Tunnel;

/// <summary>
/// Shadowsocks:经典 AEAD 与 2022 两种。二者的区别只在密钥怎么来、
/// 首个握手块长什么样,之后的「长度 + 负载」分块是同一套。
/// </summary>
public sealed class SsTunnel : ITunnel
{
    private readonly TunnelNode _node;

    public SsTunnel(TunnelNode node) => _node = node;

    public string Describe => $"{_node.ProtocolName} {_node.Method} {_node.Endpoint}";

    public async Task<Stream> OpenAsync(string host, int port, CancellationToken ct)
    {
        var password = _node.ReadPassword();
        if (string.IsNullOrEmpty(password))
            throw new TunnelException($"{_node.Name}: 缺少 SS 口令");

        var keySize = AeadCipher.KeySizeOf(_node.Method);
        if (keySize == 0)
            throw new TunnelException($"{_node.Name}: 不支持的 SS 加密方式 {_node.Method}");

        var outer = await TunnelDialer.DialAsync(_node, ct).ConfigureAwait(false);
        try
        {
            if (_node.Protocol == TunnelProtocol.Shadowsocks2022)
            {
                byte[] psk;
                try
                {
                    psk = Convert.FromBase64String(password.Trim());
                }
                catch (FormatException)
                {
                    throw new TunnelException($"{_node.Name}: SS2022 的口令应是 base64 的 PSK");
                }

                if (psk.Length != keySize)
                    throw new TunnelException($"{_node.Name}: PSK 长度 {psk.Length} 字节,与 {_node.Method} 需要的 {keySize} 字节不一致");

                var stream2022 = new Ss2022Stream(outer, _node.Method, psk);
                var address = TunnelCrypto.TargetAddress(host, port, TargetStyle.Socks5);
                await stream2022.StartAsync(address, ct).ConfigureAwait(false);
                return stream2022;
            }

            var masterKey = TunnelCrypto.EvpBytesToKey(password, keySize);
            var stream = new SsAeadStream(outer, _node.Method, masterKey);
            await stream.StartAsync(host, port, ct).ConfigureAwait(false);
            return stream;
        }
        catch
        {
            outer.Dispose();
            throw;
        }
    }
}
