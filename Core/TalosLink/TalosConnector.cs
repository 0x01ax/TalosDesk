using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Authentication;

namespace TalosDesk.TalosLink;

public enum TalosRoute { Lan, Wan, Relay }

/// <summary>指定地址只拨该地址。带码的邀请局域网立即起跑，卡片地址与中继延迟 300ms 起跑，先完成认证者胜出。</summary>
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
        TalosIdentity identity, TalosRelaySettings? relay,
        CancellationToken token, string? fingerprint = null, string? resumeKey = null,
        Func<string, CancellationToken, Task<TalosDiscoveredPeer?>>? discover = null)
    {
        code = TalosAssistCode.Normalize(code);
        var auto = code.Length > 0;
        if (auto && code.Length != TalosAssistCode.Length) throw new ArgumentException("协助码应为 12 位");
        if (!auto && string.IsNullOrWhiteSpace(address)) throw new ArgumentException("请输入有效的地址");
        if (resumeKey is { Length: > 0 } && string.IsNullOrEmpty(fingerprint))
            throw new AuthenticationException("设备指纹未确认");
        // 协助码模式核对设备证书派生协助码;纯地址直连与 1.2.14 起一致免人工核对,认证由 mTLS 与验证码保证。
        Task<bool> Check(string actual, CancellationToken ct)
        {
            if (fingerprint is { Length: > 0 }) return Task.FromResult(fingerprint == actual);
            if (auto) return Task.FromResult(code == TalosAssistCode.FromFingerprint(actual));
            return Task.FromResult(true);
        }

        token.ThrowIfCancellationRequested();
        if (!auto) return await ConnectDirectOnly(address, verify, mode, identity, Check, token, resumeKey).ConfigureAwait(false);

        // 每条候选独立走完整 mTLS 与按各自会话 nonce 计算的 proof，凭据字节流绝不跨候选重放。
        var raceCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var raceToken = raceCts.Token;
        var gate = new object();
        var tried = new HashSet<IPEndPoint>();
        Exception? authFailure = null, argFailure = null, failure = null;

        async Task<TcpClient?> DialOnce(IPEndPoint endpoint, double seconds)
        {
            lock (tried) { if (!tried.Add(endpoint)) return null; }
            return await Dial(endpoint.Address, endpoint.Port, TimeSpan.FromSeconds(seconds), raceToken).ConfigureAwait(false);
        }
        async Task<TalosClient> ConnectTcp(TcpClient tcp) =>
            await TalosClient.Authenticate(tcp, null, verify, mode, identity, Check, raceToken, resumeKey).ConfigureAwait(false);

        async Task<TalosClient?> LanCandidate()
        {
            var peer = discover is null
                ? await TalosDiscovery.Resolve(code, raceToken, wait: relay is null && address.Length == 0
                    ? null : TimeSpan.FromMilliseconds(650)).ConfigureAwait(false)
                : await discover(code, raceToken).ConfigureAwait(false);
            if (peer is null || !TalosWire.IsLan(peer.Address)) return null;
            var tcp = await DialOnce(new(peer.Address, peer.Port), 2).ConfigureAwait(false);
            return tcp is null ? null : await ConnectTcp(tcp).ConfigureAwait(false);
        }
        async Task<TalosClient?> AddressCandidate()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), raceToken).ConfigureAwait(false);
            if (!TalosAddress.TryParse(address, out var host, out var port)) throw new ArgumentException("请输入有效的地址");
            using var dns = CancellationTokenSource.CreateLinkedTokenSource(raceToken);
            dns.CancelAfter(TimeSpan.FromSeconds(4));
            IPAddress[] addresses = IPAddress.TryParse(host, out var literal)
                ? [literal] : await Dns.GetHostAddressesAsync(host, dns.Token).ConfigureAwait(false);
            Exception? lastDial = null;
            foreach (var ip in addresses.Distinct().Take(4))
            {
                TcpClient? tcp;
                try { tcp = await DialOnce(new(ip, port), 3).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or OperationCanceledException)
                { lastDial = ex; continue; }
                if (tcp is not null) return await ConnectTcp(tcp).ConfigureAwait(false);
            }
            if (lastDial is not null) ExceptionDispatchInfo.Capture(lastDial).Throw();
            return null;
        }
        async Task<TalosClient?> RelayCandidate()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(300), raceToken).ConfigureAwait(false);
            var pair = await TalosRelay.Open(relay!, code, false, raceToken).ConfigureAwait(false);
            try
            {
                return await TalosClient.Authenticate(pair.Socket, pair.Transport, verify, mode, identity, Check, raceToken, resumeKey).ConfigureAwait(false);
            }
            catch { pair.Dispose(); throw; }
        }
        async Task<TalosClient?> Guard(Func<Task<TalosClient?>> candidate)
        {
            try { return await candidate().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                lock (gate)
                {
                    if (ex is AuthenticationException) authFailure ??= ex;
                    else if (ex is ArgumentException) argFailure ??= ex;
                    else if (ex is not OperationCanceledException || !raceToken.IsCancellationRequested) failure ??= ex;
                }
                return null;
            }
        }
        static async Task DisposeLoser(Task<TalosClient?> task, TalosClient winner)
        {
            try { if (await task.ConfigureAwait(false) is { } loser && !ReferenceEquals(loser, winner)) loser.Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }

        var candidates = new List<Task<TalosClient?>> { Guard(LanCandidate) };
        if (address.Length > 0) candidates.Add(Guard(AddressCandidate));
        if (relay is not null) candidates.Add(Guard(RelayCandidate));
        var remaining = candidates.ToList();
        TalosClient? winner = null;
        Task<TalosClient?>? winnerTask = null;
        while (remaining.Count > 0 && winner is null)
        {
            var done = await Task.WhenAny(remaining).ConfigureAwait(false);
            remaining.Remove(done);
            var result = await done.ConfigureAwait(false);
            if (result is not null) { winner = result; winnerTask = done; }
        }
        raceCts.Cancel();
        foreach (var task in candidates)
            if (!ReferenceEquals(task, winnerTask)) _ = DisposeLoser(task, winner!);
        if (winner is not null)
        {
            // raceCts 在所有候选退出后再释放,避免仍在取消回调中的候选访问已释放的 CTS。
            _ = Task.WhenAll(candidates).ContinueWith(_ => raceCts.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return winner;
        }
        raceCts.Dispose();
        token.ThrowIfCancellationRequested();
        ExceptionDispatchInfo.Capture(authFailure ?? argFailure ?? failure ?? new InvalidOperationException("未找到该协助码对应的设备")).Throw();
        return null!;
    }

    private static async Task<TalosClient> ConnectDirectOnly(string address, string verify, TalosMode mode,
        TalosIdentity identity, Func<string, CancellationToken, Task<bool>> check, CancellationToken token, string? resumeKey)
    {
        if (!TalosAddress.TryParse(address, out var host, out var port)) throw new ArgumentException("请输入有效的地址");
        using var dns = CancellationTokenSource.CreateLinkedTokenSource(token);
        dns.CancelAfter(TimeSpan.FromSeconds(4));
        var addresses = IPAddress.TryParse(host, out var literal)
            ? [literal] : await Dns.GetHostAddressesAsync(host, dns.Token).ConfigureAwait(false);
        Exception? failure = null;
        foreach (var ip in addresses.Distinct().Take(4))
        {
            TcpClient? tcp;
            try { tcp = await Dial(ip, port, TimeSpan.FromSeconds(addresses.Length > 1 ? 3 : 8), token).ConfigureAwait(false); }
            catch (Exception ex) when (!token.IsCancellationRequested && ex is SocketException or OperationCanceledException)
            { failure = ex; continue; }
            // 纯地址直连一旦拨通即只做这一次认证，不拿同一连接向其他候选重放凭据。
            return await TalosClient.Authenticate(tcp, null, verify, mode, identity, check, token, resumeKey).ConfigureAwait(false);
        }
        token.ThrowIfCancellationRequested();
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        throw new InvalidOperationException("未找到该协助码对应的设备");
    }
}
