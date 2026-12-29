using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace TalosDesk.Net;

/// <summary>DNS 与拨号共用一个时间预算。只竞争 TCP 建连，协议认证始终在获胜连接上执行一次。</summary>
internal static class TcpConnector
{
    internal static async Task<TcpClient> ConnectAsync(string host, int port, TimeSpan timeout,
        CancellationToken token, Action<string>? log = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        Func<IPAddress, int, CancellationToken, Task<TcpClient>>? dial = null)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(15));
        var watch = Stopwatch.StartNew();
        try
        {
            var addresses = IPAddress.TryParse(host, out var literal) ? [literal] :
                await (resolve is null ? Dns.GetHostAddressesAsync(host, budget.Token)
                    : resolve(host, budget.Token)).WaitAsync(budget.Token).ConfigureAwait(false);
            log?.Invoke($"[connect-timing] dns={watch.ElapsedMilliseconds}ms");
            watch.Restart();
            var result = await Race(addresses, port, budget.Token, dial).ConfigureAwait(false);
            log?.Invoke($"[connect-timing] tcp={watch.ElapsedMilliseconds}ms family={result.Client.AddressFamily}");
            return result;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        { throw new OperationCanceledException(token); }
    }

    private static async Task<TcpClient> Dial(IPAddress address, int port, CancellationToken token)
    {
        var tcp = new TcpClient(address.AddressFamily) { NoDelay = true };
        try { await tcp.ConnectAsync(address, port, token).ConfigureAwait(false); return tcp; }
        catch { tcp.Dispose(); throw; }
    }

    private static async Task<TcpClient> Race(IPAddress[] addresses, int port, CancellationToken token,
        Func<IPAddress, int, CancellationToken, Task<TcpClient>>? dial)
    {
        var unique = addresses.Where(a => a.AddressFamily is AddressFamily.InterNetwork or AddressFamily.InterNetworkV6).Distinct().ToArray();
        // 交错地址族，避免第一个地址族的多个失效地址挡住另一族。
        var preferred = unique.FirstOrDefault()?.AddressFamily;
        var first = new Queue<IPAddress>(unique.Where(a => a.AddressFamily == preferred));
        var other = new Queue<IPAddress>(unique.Where(a => a.AddressFamily != preferred));
        var ordered = new List<IPAddress>();
        while (first.Count + other.Count > 0 && ordered.Count < 8)
        {
            if (first.TryDequeue(out var a)) ordered.Add(a);
            if (other.TryDequeue(out var b)) ordered.Add(b);
        }
        if (ordered.Count == 0) throw new SocketException((int)SocketError.HostNotFound);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var pending = new List<Task<TcpClient>>();
        var next = 0;
        Exception? last = null;
        void Start() => pending.Add((dial ?? Dial)(ordered[next++], port, stop.Token));
        async Task Cleanup(Task<TcpClient> task)
        {
            try { (await task.ConfigureAwait(false)).Dispose(); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { }
        }
        Start();
        try
        {
            while (pending.Count > 0)
            {
                var delay = Task.Delay(next < ordered.Count ? 200 : Timeout.Infinite, stop.Token);
                var done = await Task.WhenAny(pending.Cast<Task>().Append(delay)).WaitAsync(token).ConfigureAwait(false);
                if (done == delay) { token.ThrowIfCancellationRequested(); Start(); continue; }
                var candidate = (Task<TcpClient>)done;
                pending.Remove(candidate);
                try { return await candidate.ConfigureAwait(false); }
                catch (Exception ex) when (ex is SocketException or IOException or OperationCanceledException)
                {
                    token.ThrowIfCancellationRequested();
                    last = ex;
                    if (next < ordered.Count) Start();
                }
            }
            throw last ?? new SocketException((int)SocketError.NotConnected);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            foreach (var loser in pending) _ = Cleanup(loser);
        }
    }
}
