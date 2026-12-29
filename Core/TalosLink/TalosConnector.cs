using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;

namespace TalosDesk.TalosLink;

public enum TalosRoute { Lan, Wan, Relay }

/// <summary>指定地址只拨该地址。带码的邀请先尝试局域网，再尝试卡片地址，最后尝试本机信任的中继。</summary>
internal static class TalosConnector
{
    internal static async Task<TcpClient> Dial(IPAddress address, int port, TimeSpan limit, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(limit);
        var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
        try
        {
            await tcp.ConnectAsync(address, port, deadline.Token).ConfigureAwait(false);
            return tcp;
        }
        catch { tcp.Dispose(); throw; }
    }

    internal static async Task<TalosClient> Connect(string code, string address, string verify, TalosMode mode,
        TalosIdentity identity, TalosRelaySettings? relay, Func<string, CancellationToken, Task<bool>> confirm,
        CancellationToken token, string? fingerprint = null, string? resumeKey = null,
        Func<string, CancellationToken, Task<TalosDiscoveredPeer?>>? discover = null)
    {
        code = TalosAssistCode.Normalize(code);
        var auto = code.Length > 0;
        if (auto && code.Length != TalosAssistCode.Length) throw new ArgumentException("协助码应为 12 位");
        if (!auto && string.IsNullOrWhiteSpace(address)) throw new ArgumentException("请输入有效的地址");
        if (resumeKey is { Length: > 0 } && string.IsNullOrEmpty(fingerprint))
            throw new AuthenticationException("设备指纹未确认");
        Task<bool> Check(string actual, CancellationToken ct)
        {
            if (fingerprint is { Length: > 0 }) return Task.FromResult(fingerprint == actual);
            if (auto) return Task.FromResult(code == TalosAssistCode.FromFingerprint(actual));
            return confirm(actual, ct);
        }

        token.ThrowIfCancellationRequested();
        TcpClient? tcp = null;
        Exception? failure = null;
        var tried = new HashSet<IPEndPoint>();
        async Task TryDial(IPEndPoint endpoint, double seconds)
        {
            if (!tried.Add(endpoint)) return;
            try { tcp = await Dial(endpoint.Address, endpoint.Port, TimeSpan.FromSeconds(seconds), token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or OperationCanceledException)
            { failure = ex; }
        }
        if (auto)
        {
            try
            {
                var peer = discover is null
                    ? await TalosDiscovery.Resolve(code, token, wait: relay is null && address.Length == 0
                        ? null : TimeSpan.FromMilliseconds(650)).ConfigureAwait(false)
                    : await discover(code, token).ConfigureAwait(false);
                if (peer is not null && TalosWire.IsLan(peer.Address))
                    await TryDial(new(peer.Address, peer.Port), 2).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or OperationCanceledException
                or System.Net.NetworkInformation.NetworkInformationException) { failure = ex; }
        }
        if (tcp is null && address.Length > 0)
        {
            if (!TalosAddress.TryParse(address, out var host, out var port)) throw new ArgumentException("请输入有效的地址");
            using var dns = CancellationTokenSource.CreateLinkedTokenSource(token);
            dns.CancelAfter(TimeSpan.FromSeconds(4));
            try
            {
                IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                    ? [literal] : await Dns.GetHostAddressesAsync(host, dns.Token).ConfigureAwait(false);
                foreach (var ip in addresses.Distinct().Take(4))
                {
                    await TryDial(new(ip, port), addresses.Length > 1 || auto ? 3 : 8).ConfigureAwait(false);
                    if (tcp is not null) break;
                }
            }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or OperationCanceledException)
            { failure = ex; }
        }
        // 一旦选定传输，任何 TLS/设备身份/验证码失败都停止，不向其他候选重放凭据。
        if (tcp is not null)
            return await TalosClient.Authenticate(tcp, null, verify, mode, identity, Check, token, resumeKey).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (!auto || relay is null) throw failure ?? new InvalidOperationException("未找到该协助码对应的设备");
        var pair = await TalosRelay.Open(relay, code, false, token).ConfigureAwait(false);
        return await TalosClient.Authenticate(pair.Socket, pair.Transport, verify, mode, identity, Check, token, resumeKey).ConfigureAwait(false);
    }
}
