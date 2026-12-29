using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using TalosDesk.Net;

namespace TalosDesk.TalosLink;

public sealed record TalosRelaySettings(string Endpoint, string AccessToken)
{
    public bool Valid => TalosAddress.TryParse(Endpoint, out _, out _) && AccessToken is { Length: >= 24 and <= 256 };
    // 仅供内存中的集成测试固定临时证书，不能通过配置文件覆盖系统信任。
    internal string? TestCertificateFingerprint { get; init; }
    public override string ToString() => Endpoint;
}

internal sealed class TalosRelay : IDisposable
{
    private TcpClient? _tcp;
    private SslStream? _outer;
    internal TcpClient Socket => _tcp ?? throw new InvalidOperationException();
    internal Stream Transport => _outer ?? throw new InvalidOperationException();
    internal static async Task<TalosRelay> Open(TalosRelaySettings settings, string code, bool register,
        CancellationToken token, Action? waiting = null)
    {
        if (!settings.Valid || !TalosAddress.TryParse(settings.Endpoint, out var host, out var port)
            || TalosAssistCode.Normalize(code).Length != TalosAssistCode.Length)
            throw new ArgumentException("中继配置或协助码无效");
        var connection = new TalosRelay();
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            connection._tcp = await TcpConnector.ConnectAsync(host, port, TimeSpan.FromSeconds(10), timeout.Token).ConfigureAwait(false);
            var tls = connection._outer = new SslStream(connection._tcp.GetStream(), false,
                settings.TestCertificateFingerprint is { } pin
                    ? (_, cert, _, _) => cert is not null && TalosIdentity.FingerprintOf(cert) == pin
                    : null);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, timeout.Token).ConfigureAwait(false);
            var request = TalosRelayProtocol.Header(register, settings.AccessToken, TalosAssistCode.Hash(code));
            await tls.WriteAsync(request, timeout.Token).ConfigureAwait(false);
            var response = new byte[1];
            await tls.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
            if (register && response[0] == TalosRelayProtocol.Waiting)
            {
                waiting?.Invoke();
                timeout.CancelAfter(TimeSpan.FromSeconds(60));
                await tls.ReadExactlyAsync(response, timeout.Token).ConfigureAwait(false);
                if (response[0] == TalosRelayProtocol.Renew) throw new RelayRenewException();
            }
            if (response[0] != TalosRelayProtocol.Paired) throw new InvalidOperationException("中继未找到可连接的设备，请检查共享状态和中继设置");
            return connection;
        }
        catch { connection.Dispose(); throw; }
    }

    internal sealed class RelayRenewException : IOException;
    public void Dispose() { _outer?.Dispose(); _tcp?.Dispose(); }
}
