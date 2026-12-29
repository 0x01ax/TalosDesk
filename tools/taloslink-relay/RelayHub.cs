using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace TalosDesk.TalosLink;

/// <summary>每个注册只供一个会话使用。连接双方先建立到中继的 TLS，再在配对字节流上协商端到端 mTLS。</summary>
internal sealed class RelayHub(X509Certificate2 certificate, string token)
{
    private readonly byte[] _access = TalosRelayProtocol.Access(token);
    private readonly Dictionary<string, Registration> _rooms = new(StringComparer.Ordinal);
    private sealed class Registration(Stream stream)
    {
        internal Stream Host => stream;
        internal TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // 同房间新注册顶替旧注册时立即取消,不等 45s 租约到期。
        internal CancellationTokenSource Kick { get; } = new();
    }

    internal async Task Run(TcpListener listener, CancellationToken stop)
    {
        var active = new HashSet<Task>();
        try
        {
            while (true)
            {
                active.RemoveWhere(t => t.IsCompleted);
                if (active.Count >= 256) await Task.WhenAny(active).WaitAsync(stop);
                var tcp = await listener.AcceptTcpClientAsync(stop);
                active.Add(Handle(tcp, stop));
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        finally { await Task.WhenAll(active); }
    }

    private async Task Handle(TcpClient tcp, CancellationToken stop)
    {
        using (tcp)
        using (var setup = CancellationTokenSource.CreateLinkedTokenSource(stop))
        try
        {
            tcp.NoDelay = true;
            setup.CancelAfter(TimeSpan.FromSeconds(10));
            using var tls = new SslStream(tcp.GetStream(), false);
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
            {
                ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13
            }, setup.Token);
            var header = new byte[TalosRelayProtocol.HeaderSize];
            await tls.ReadExactlyAsync(header, setup.Token);
            if (!TalosRelayProtocol.TryRead(header, _access, out var register, out var room))
            {
                await Reply(tls, TalosRelayProtocol.Unavailable, setup.Token);
                return;
            }
            if (register)
            {
                await Register(tls, tcp.Client, room, setup.Token, stop);
                return;
            }
            Registration? owner;
            lock (_rooms) _rooms.Remove(room, out owner);
            if (owner is null)
            {
                await Reply(tls, TalosRelayProtocol.Unavailable, setup.Token);
                return;
            }
            try
            {
                await owner.Ready.Task.WaitAsync(setup.Token);
                await Reply(owner.Host, TalosRelayProtocol.Paired, setup.Token);
                await Reply(tls, TalosRelayProtocol.Paired, setup.Token);
                using var session = CancellationTokenSource.CreateLinkedTokenSource(stop);
                session.CancelAfter(TimeSpan.FromHours(12));
                var up = tls.CopyToAsync(owner.Host, 32768, session.Token);
                var down = owner.Host.CopyToAsync(tls, 32768, session.Token);
                await Task.WhenAny(up, down);
                await session.CancelAsync();
                await Task.WhenAll(up, down);
            }
            finally { owner.Done.TrySetResult(); }
        }
        catch (Exception ex) when (ex is IOException or SocketException or AuthenticationException
            or OperationCanceledException or ObjectDisposedException) { }
    }

    private async Task Register(Stream stream, Socket socket, string room, CancellationToken setup, CancellationToken stop)
    {
        var owner = new Registration(stream);
        Registration? replaced = null;
        bool added = false;
        lock (_rooms)
        {
            if (_rooms.TryGetValue(room, out var stale)) { replaced = stale; _rooms[room] = owner; added = true; }
            else if (_rooms.Count < 120) { _rooms.Add(room, owner); added = true; }
        }
        if (replaced is not null)
        {
            try { replaced.Kick.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (!added)
        {
            await Reply(stream, TalosRelayProtocol.Unavailable, setup);
            return;
        }
        var kicked = Task.Delay(Timeout.Infinite, owner.Kick.Token);
        try
        {
            await Reply(stream, TalosRelayProtocol.Waiting, setup);
            owner.Ready.TrySetResult();
            var expires = Environment.TickCount64 + 45_000;
            while (!owner.Done.Task.IsCompleted && !owner.Kick.IsCancellationRequested)
            {
                await Task.WhenAny(owner.Done.Task, kicked, Task.Delay(1000, stop));
                if (owner.Kick.IsCancellationRequested) return;
                stop.ThrowIfCancellationRequested();
                lock (_rooms)
                {
                    if (!_rooms.TryGetValue(room, out var current) || current != owner) break;
                    // 配对前注册方不发送任何数据。停止共享时尽快释放旧注册，不占满整个租期。
                    if (socket.Poll(0, SelectMode.SelectRead)) return;
                    if (Environment.TickCount64 < expires) continue;
                    _rooms.Remove(room);
                }
                await Reply(stream, TalosRelayProtocol.Renew, stop);
                return;
            }
            await owner.Done.Task.WaitAsync(stop);
        }
        finally
        {
            owner.Ready.TrySetCanceled();
            lock (_rooms)
                if (_rooms.TryGetValue(room, out var current) && current == owner) _rooms.Remove(room);
        }
    }

    private static ValueTask Reply(Stream stream, byte status, CancellationToken token) =>
        stream.WriteAsync(new byte[] { status }, token);
}
