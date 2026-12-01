using System.IO;
using System.Net;
using System.Text;
using TalosDesk.Hosts;

namespace TalosDesk.Ssh;

/// <summary>
/// SOCKS5 的握手与地址编码(RFC 1928)。CONNECT 和 UDP ASSOCIATE 共用同一套:
/// 方法协商、用户名密码子协商、请求封装、应答解析。
/// 提到一处是为了避免两份实现漂移 —— 一处认 IPv6、一处不认,排查时最费神。
/// </summary>
internal static class Socks5
{
    public const byte CommandConnect = 0x01;
    public const byte CommandUdpAssociate = 0x03;

    /// <summary>方法协商 + 需要时做用户名密码认证。成功返回时流上只剩业务字节。</summary>
    public static void Negotiate(Stream stream, ProxyRecord proxy, string where, CancellationToken token)
    {
        var hasUser = !string.IsNullOrEmpty(proxy.User);
        WriteExactly(stream, hasUser ? new byte[] { 5, 2, 0, 2 } : new byte[] { 5, 1, 0 }, token);
        var greeting = ReadExactly(stream, 2, token);
        if (greeting[0] != 5)
            throw new SshException($"SOCKS5 代理 {where} 回的版本是 {greeting[0]},不是 5");

        switch (greeting[1])
        {
            case 0x00:
                return;

            case 0x02 when hasUser:
                Authenticate(stream, where, proxy.User, proxy.ReadPassword() ?? "", token);
                return;

            case 0xFF:
                throw new SshException(hasUser
                    ? $"SOCKS5 代理 {where} 不接受无认证,也不接受用户名密码"
                    : $"SOCKS5 代理 {where} 要求认证,请在这条代理设置里填用户名和密码");

            default:
                throw new SshException($"SOCKS5 代理 {where} 选了不支持的认证方法 0x{greeting[1]:X2}");
        }
    }

    private static void Authenticate(Stream stream, string where, string user, string password, CancellationToken token)
    {
        var userBytes = Encoding.UTF8.GetBytes(user);
        var passBytes = Encoding.UTF8.GetBytes(password);
        if (userBytes.Length > 255 || passBytes.Length > 255)
            throw new SshException("SOCKS5 的用户名或密码超过 255 字节,代理装不下");

        var auth = new byte[3 + userBytes.Length + passBytes.Length];
        auth[0] = 1;
        auth[1] = (byte)userBytes.Length;
        Buffer.BlockCopy(userBytes, 0, auth, 2, userBytes.Length);
        auth[2 + userBytes.Length] = (byte)passBytes.Length;
        Buffer.BlockCopy(passBytes, 0, auth, 3 + userBytes.Length, passBytes.Length);
        WriteExactly(stream, auth, token);

        var reply = ReadExactly(stream, 2, token);
        if (reply[1] != 0)
            throw new SshException($"SOCKS5 代理 {where} 不接受这组用户名密码");
    }

    /// <summary>发一条请求(CMD + 目标地址 + 端口)。地址按 IP / 域名分三种写法。</summary>
    public static void SendRequest(Stream stream, byte command, string host, int port, CancellationToken token)
    {
        var address = Address(host);
        var request = new byte[3 + address.Length + 2];
        request[0] = 5;
        request[1] = command;
        request[2] = 0;
        Buffer.BlockCopy(address, 0, request, 3, address.Length);
        request[^2] = (byte)(port >> 8);
        request[^1] = (byte)port;
        WriteExactly(stream, request, token);
    }

    /// <summary>
    /// 读应答并吃干净地址字段:长度随类型变化,漏读一个字节后面的隧道就整体错位。
    /// rep 不为 0 也要把地址读掉,由调用方决定怎么报错。
    /// </summary>
    public static Socks5Reply ReadReply(Stream stream, string where, CancellationToken token)
    {
        var head = ReadExactly(stream, 4, token);
        if (head[0] != 5)
            throw new SshException($"SOCKS5 代理 {where} 的应答版本异常({head[0]})");

        IPAddress? address = null;
        string hostText = "";
        switch (head[3])
        {
            case 1:
                address = new IPAddress(ReadExactly(stream, 4, token));
                break;

            case 3:
                var length = ReadExactly(stream, 1, token)[0];
                hostText = Encoding.ASCII.GetString(ReadExactly(stream, length, token));
                break;

            case 4:
                address = new IPAddress(ReadExactly(stream, 16, token));
                break;

            default:
                throw new SshException($"SOCKS5 代理 {where} 回了不认识的地址类型 {head[3]}");
        }

        var portBytes = ReadExactly(stream, 2, token);
        var port = (portBytes[0] << 8) | portBytes[1];
        return new Socks5Reply(head[1], address, hostText, port);
    }

    /// <summary>把主机编成 SOCKS5 的 ATYP+ADDR:IP 直给字节,域名给长度 + ASCII。</summary>
    public static byte[] Address(string host)
    {
        if (IPAddress.TryParse(host, out var ip))
        {
            var bytes = ip.GetAddressBytes();
            var buffer = new byte[1 + bytes.Length];
            buffer[0] = (byte)(ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 4 : 1);
            Buffer.BlockCopy(bytes, 0, buffer, 1, bytes.Length);
            return buffer;
        }

        var name = Encoding.ASCII.GetBytes(host);
        if (name.Length > 255)
            throw new SshException($"主机名太长({name.Length} 字节),SOCKS5 装不下");

        var result = new byte[2 + name.Length];
        result[0] = 3;
        result[1] = (byte)name.Length;
        Buffer.BlockCopy(name, 0, result, 2, name.Length);
        return result;
    }

    public static string ReplyText(byte code) => code switch
    {
        1 => "代理内部故障",
        2 => "代理的规则不允许连这个地址",
        3 => "网络不可达",
        4 => "主机不可达",
        5 => "目标拒绝连接",
        6 => "TTL 超时",
        7 => "代理不支持这种命令",
        8 => "代理不支持这种地址类型",
        _ => $"未知原因({code})",
    };

    /// <summary>
    /// NetworkStream 的同步读在 Windows 上更稳定;取消由外层注册的
    /// client.Dispose 解除阻塞,不需要把 CancellationToken 传进 Stream 重载。
    /// </summary>
    public static byte[] ReadExactly(Stream stream, int count, CancellationToken token)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            token.ThrowIfCancellationRequested();
            int n;
            try
            {
                n = stream.Read(buffer, read, count - read);
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            if (n <= 0)
                throw new SshException("代理在握手应答中途断开");
            read += n;
        }

        return buffer;
    }

    public static void WriteExactly(Stream stream, byte[] buffer, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try
        {
            stream.Write(buffer, 0, buffer.Length);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            throw new OperationCanceledException(token);
        }
    }
}

/// <summary>SOCKS5 应答:rep 码 + 代理绑定的地址(可能只给域名)。</summary>
internal sealed record Socks5Reply(byte Rep, IPAddress? BoundAddress, string BoundHost, int BoundPort);
