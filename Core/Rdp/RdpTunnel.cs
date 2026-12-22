using System.Buffers.Binary;
using System.IO;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEMT 隧道 PDU 的线格式(对照 FreeRDP rdpemt.c)。
///
/// 一条隧道 PDU = 4 字节头 + 若干子头 + 载荷,全部小端:
///   [0] Action(低 4 位)|Flags(高 4 位)  [1..2] PayloadLength(不含头与子头)
///   [3] HeaderLength(含子头,至少 4)  [HeaderLength..] 载荷
/// 载荷里的数据就是裸的动态通道报文,没有 CHANNEL_PDU_HEADER。
/// </summary>
public static class RdpTunnelWire
{
    public const byte ActionCreateRequest = 0x0;
    public const byte ActionCreateResponse = 0x1;
    public const byte ActionData = 0x2;

    public const int HeaderLength = 4;
    public const int CreateRequestPayloadLength = 24;
    public const int CookieLength = 16;
    public const int MaxPayloadLength = 65535;

    public const byte SubHeaderAutoDetectRequest = 0x00;
    public const byte SubHeaderAutoDetectResponse = 0x01;

    /// <summary>组一条隧道 PDU(不带子头)。</summary>
    public static byte[] BuildPdu(byte action, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayloadLength)
            throw new ArgumentOutOfRangeException(nameof(payload), "隧道 PDU 载荷超过 65535 字节");

        var pdu = new byte[HeaderLength + payload.Length];
        pdu[0] = (byte)(action & 0x0F);
        BinaryPrimitives.WriteUInt16LittleEndian(pdu.AsSpan(1, 2), (ushort)payload.Length);
        pdu[3] = HeaderLength;
        payload.CopyTo(pdu.AsSpan(HeaderLength));
        return pdu;
    }

    /// <summary>Tunnel Create Request:RequestID(4)+ Reserved(4,恒 0)+ SecurityCookie(16)。</summary>
    public static byte[] BuildCreateRequest(uint requestId, ReadOnlySpan<byte> cookie)
    {
        if (cookie.Length != CookieLength)
            throw new ArgumentException("SecurityCookie 必须是 16 字节", nameof(cookie));

        var payload = new byte[CreateRequestPayloadLength];
        BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), requestId);
        // Reserved 字段保持 0
        cookie.CopyTo(payload.AsSpan(8));
        return BuildPdu(ActionCreateRequest, payload);
    }

    /// <summary>Tunnel Create Response:4 字节 HRESULT。</summary>
    public static byte[] BuildCreateResponse(int hr)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(payload, hr);
        return BuildPdu(ActionCreateResponse, payload);
    }

    /// <summary>Tunnel Data:载荷是裸的上层数据(drdynvc 报文)。</summary>
    public static byte[] BuildData(ReadOnlySpan<byte> payload) => BuildPdu(ActionData, payload);

    /// <summary>
    /// 解析隧道 PDU 头。要求数据里已经包含完整头(至少 4 字节),且头长合法、数据够整条 PDU。
    /// </summary>
    public static bool TryParseHeader(
        ReadOnlySpan<byte> data, out byte action, out int payloadLength, out int headerLength)
    {
        action = 0;
        payloadLength = 0;
        headerLength = 0;
        if (data.Length < HeaderLength)
            return false;

        action = (byte)(data[0] & 0x0F);
        payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(1, 2));
        headerLength = data[3];
        if (headerLength < HeaderLength || headerLength > data.Length)
            return false;
        if (payloadLength > data.Length - headerLength)
            return false;
        return true;
    }

    /// <summary>
    /// 解析一整条隧道 PDU(校验子头结构后返回 Action 与载荷)。
    /// 子头按 [长度(≥2)、类型] 逐项跳过,与 FreeRDP emt_process_subheaders 的校验一致。
    /// </summary>
    public static bool TryParsePdu(ReadOnlySpan<byte> data, out RdpTunnelPdu pdu)
    {
        pdu = default;
        if (!TryParseHeader(data, out var action, out var payloadLength, out var headerLength))
            return false;

        var p = HeaderLength;
        while (p < headerLength)
        {
            if (p + 2 > headerLength)
                return false;
            var subHeaderLength = data[p];
            if (subHeaderLength < 2 || p + subHeaderLength > headerLength)
                return false;
            p += subHeaderLength;
        }

        pdu = new RdpTunnelPdu(action, data.Slice(headerLength, payloadLength).ToArray());
        return true;
    }

    /// <summary>校验子头段:每项首字节是该项总长(≥2),逐项走到段尾。</summary>
    internal static void ValidateSubHeaders(ReadOnlySpan<byte> subHeaders)
    {
        var p = 0;
        while (p < subHeaders.Length)
        {
            if (p + 2 > subHeaders.Length)
                throw new RdpException("RDP-UDP 隧道子头不足 2 字节");
            var length = subHeaders[p];
            if (length < 2 || p + length > subHeaders.Length)
                throw new RdpException($"RDP-UDP 隧道子头长度非法:{length}");
            p += length;
        }
    }
}

/// <summary>解析出来的一条隧道 PDU。</summary>
public readonly record struct RdpTunnelPdu(byte Action, byte[] Payload);

/// <summary>
/// MS-RDPEMT 客户端隧道:可靠 UDP(版本 1/2)→ TLS → 校验证书指纹 → Create Request/Response。
///
/// 只做客户端。TLS 会话必须落在主连接验证过的同一张证书上,所以这里把隧道证书的
/// SHA-256 指纹和主连接的指纹比对(FreeRDP 比公钥,效果等价)。
/// </summary>
public sealed class RdpTunnelConnection : IDisposable
{
    private readonly RdpUdpConnection _udp;
    private readonly SslStream _tls;
    private readonly object _sendLock = new();
    private bool _disposed;

    private RdpTunnelConnection(RdpUdpConnection udp, SslStream tls)
    {
        _udp = udp;
        _tls = tls;
    }

    /// <summary>收到 Create Response 且 hr ≥ 0 之后为 true。</summary>
    public bool IsReady { get; private set; }

    /// <summary>底层协商出的 RDP-UDP 版本(1 或 2)。</summary>
    public ushort UdpVersion => _udp.Version;

    /// <summary>底层协商出的 MTU。</summary>
    public int Mtu => _udp.Mtu;

    /// <summary>
    /// 建一条 UDP 隧道并完成握手;失败抛 <see cref="RdpException"/>,
    /// 取消(含调用方给的超时)抛 <see cref="OperationCanceledException"/>。
    /// </summary>
    public static RdpTunnelConnection Open(
        string host, int port, uint requestId, ReadOnlySpan<byte> cookie,
        string expectedCertificateSha256, Action<string> log, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        var udp = new RdpUdpConnection(log);
        SslStream? tls = null;
        CancellationTokenRegistration interrupt = default;
        try
        {
            udp.Connect(host, port, token);
            token.ThrowIfCancellationRequested();

            X509Certificate2? captured = null;
            tls = new SslStream(
                udp.Stream,
                leaveInnerStreamOpen: false,
                (_, certificate, _, _) =>
                {
                    if (certificate is not null)
                        captured = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    return true;
                });

            // 取消时直接关 TLS 与 UDP:后面的握手读和 Create Response 都是阻塞读。
            var activeTls = tls;
            interrupt = token.Register(() =>
            {
                try
                {
                    activeTls.Dispose();
                }
                catch
                {
                    // 关流只是为了让阻塞读提前返回
                }

                try
                {
                    udp.Dispose();
                }
                catch
                {
                    // 同上
                }
            });

            try
            {
                tls.AuthenticateAsClient(new SslClientAuthenticationOptions
                {
                    TargetHost = host,
                    EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                    // 与主连接一致:每条 RDP 连接都建全新密钥上下文,不恢复会话票据。
                    AllowTlsResume = false,
                });
            }
            catch (Exception ex) when (ex is AuthenticationException or IOException)
            {
                throw new RdpException($"RDP-UDP 隧道 TLS 握手失败:{ex.Message}", ex);
            }

            token.ThrowIfCancellationRequested();

            var certificate = captured;
            if (certificate is null && tls.RemoteCertificate is { } remote)
                certificate = X509CertificateLoader.LoadCertificate(remote.GetRawCertData());
            if (certificate is null)
                throw new RdpException("RDP-UDP 隧道 TLS 已建立但服务端没给证书");

            var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            if (!string.Equals(fingerprint, expectedCertificateSha256, StringComparison.OrdinalIgnoreCase))
                throw new RdpException("RDP-UDP 隧道的 TLS 证书与主连接不一致,拒绝启用隧道");

            var request = RdpTunnelWire.BuildCreateRequest(requestId, cookie);
            tls.Write(request, 0, request.Length);
            tls.Flush();
            log($"RDP-UDP 隧道 TLS 已建立({tls.SslProtocol}),已发 Tunnel Create Request");

            var connection = new RdpTunnelConnection(udp, tls);
            while (true)
            {
                if (!connection.TryReadPdu(out var action, out var payload))
                    throw new RdpException("RDP-UDP 隧道在收到 Create Response 前被关闭");

                if (action != RdpTunnelWire.ActionCreateResponse)
                    continue;

                if (payload.Length < 4)
                    throw new RdpException("RDP-UDP 隧道 Create Response 载荷不足 4 字节");

                var hr = BinaryPrimitives.ReadInt32LittleEndian(payload);
                if (hr < 0)
                    throw new RdpException($"RDP-UDP 隧道创建被服务端拒绝(hresult 0x{(uint)hr:X8})");

                connection.IsReady = true;
                interrupt.Dispose();
                log($"RDP-UDP 隧道已就绪(UDP 版本 0x{udp.Version:X4},MTU {udp.Mtu})");
                return connection;
            }
        }
        catch (Exception ex) when (token.IsCancellationRequested)
        {
            interrupt.Dispose();
            try
            {
                tls?.Dispose();
            }
            catch
            {
                // 清理失败不影响取消结论
            }

            udp.Dispose();
            throw new OperationCanceledException("RDP-UDP 隧道建立已取消", ex, token);
        }
        catch
        {
            interrupt.Dispose();
            try
            {
                tls?.Dispose();
            }
            catch
            {
                // 清理失败不覆盖原始异常
            }

            udp.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 阻塞读一条隧道 PDU。正常流结束(对端关闭)返回 false;
    /// 半截报文或非法头抛 <see cref="RdpException"/>。
    /// </summary>
    public bool TryReadPdu(out byte action, out byte[] payload)
    {
        action = 0;
        payload = Array.Empty<byte>();

        var header = new byte[RdpTunnelWire.HeaderLength];
        if (!TryReadHeader(_tls, header))
            return false;

        action = (byte)(header[0] & 0x0F);
        var payloadLength = BinaryPrimitives.ReadUInt16LittleEndian(header.AsSpan(1, 2));
        var headerLength = header[3];
        if (headerLength < RdpTunnelWire.HeaderLength)
            throw new RdpException($"RDP-UDP 隧道 PDU 头长度非法:{headerLength}");

        var subHeaderLength = headerLength - RdpTunnelWire.HeaderLength;
        if (subHeaderLength > 0)
        {
            var subHeaders = new byte[subHeaderLength];
            ReadExactly(_tls, subHeaders);
            RdpTunnelWire.ValidateSubHeaders(subHeaders);
        }

        if (payloadLength > 0)
        {
            payload = new byte[payloadLength];
            ReadExactly(_tls, payload);
        }

        return true;
    }

    /// <summary>把一条裸 drdynvc 报文作为 Tunnel Data 写进隧道(加 Tunnel Header,不加 CHANNEL_PDU_HEADER)。</summary>
    public void Send(ReadOnlySpan<byte> dvcPayload)
    {
        if (dvcPayload.Length == 0)
            return;
        if (dvcPayload.Length > RdpTunnelWire.MaxPayloadLength)
            throw new RdpException($"RDP-UDP 隧道单条数据 {dvcPayload.Length} 字节超过 65535 上限");

        var pdu = RdpTunnelWire.BuildData(dvcPayload);
        lock (_sendLock)
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(RdpTunnelConnection));
            _tls.Write(pdu, 0, pdu.Length);
            _tls.Flush();
        }
    }

    /// <summary>读固定长度的头;只有「一个字节还没读就读到 EOF」才算正常关闭,半截算错误。</summary>
    private static bool TryReadHeader(Stream stream, byte[] header)
    {
        var offset = 0;
        while (offset < header.Length)
        {
            var read = stream.Read(header, offset, header.Length - offset);
            if (read <= 0)
            {
                if (offset == 0)
                    return false;
                throw new RdpException("RDP-UDP 隧道连接提前关闭");
            }

            offset += read;
        }

        return true;
    }

    private static void ReadExactly(Stream stream, byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
                throw new RdpException("RDP-UDP 隧道连接提前关闭");
            offset += read;
        }
    }

    public void Dispose()
    {
        lock (_sendLock)
        {
            if (_disposed)
                return;
            _disposed = true;
        }

        try
        {
            _tls.Dispose();
        }
        catch
        {
            // 关 TLS 失败也要继续关底层 UDP
        }

        try
        {
            _udp.Dispose();
        }
        catch
        {
            // 关 UDP 失败不影响会话关闭流程
        }
    }
}
