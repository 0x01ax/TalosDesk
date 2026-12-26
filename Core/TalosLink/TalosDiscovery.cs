using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace TalosDesk.TalosLink;

public sealed record TalosDiscoveredPeer(string Name, IPAddress Address, int Port)
{
    public override string ToString() => $"{Name} · {Address}:{Port}";
}

/// <summary>局域网发现只是地址提示，不携带密码，也不作为证书信任来源。</summary>
public sealed class TalosDiscovery : IAsyncDisposable
{
    private const int DiscoveryPort = 36972;
    private static readonly byte[] Query = Encoding.ASCII.GetBytes("TLK1-DISCOVER");
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;
    public TalosDiscovery(int port, string name)
    {
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
        _run = Respond(port, new string(name.Where(c => !char.IsControl(c)).Take(64).ToArray()));
    }
    private async Task Respond(int port, string name)
    {
        var response = TalosWire.Pack(w => { w.Write(Query); w.Write(port); TalosWire.Text(w, name); });
        var since = Environment.TickCount64; var count = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var datagram = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                if (!TalosWire.IsLan(datagram.RemoteEndPoint.Address) || !datagram.Buffer.AsSpan().SequenceEqual(Query)) continue;
                if (Environment.TickCount64 - since >= 1000) { count = 0; since = Environment.TickCount64; }
                if (++count > 20) continue;
                await _udp.SendAsync(response, datagram.RemoteEndPoint, _stop.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }
    public static async Task<IReadOnlyList<TalosDiscoveredPeer>> Find(CancellationToken token)
    {
        using var udp = new UdpClient(0) { EnableBroadcast = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(2500);
        var addresses = new HashSet<IPAddress> { IPAddress.Broadcast };
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            foreach (var address in network.GetIPProperties().UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
            {
                var ip = address.Address.GetAddressBytes(); var mask = address.IPv4Mask.GetAddressBytes();
                addresses.Add(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
            }
        foreach (var address in addresses)
            try { await udp.SendAsync(Query, new IPEndPoint(address, DiscoveryPort), token).ConfigureAwait(false); }
            catch (SocketException) { }
        var peers = new Dictionary<string, TalosDiscoveredPeer>();
        try
        {
            while (!timeout.IsCancellationRequested)
            {
                var response = await udp.ReceiveAsync(timeout.Token).ConfigureAwait(false);
                if (!TalosWire.IsLan(response.RemoteEndPoint.Address) || response.Buffer.Length > 512) continue;
                try
                {
                    using var reader = TalosWire.Reader(response.Buffer);
                    if (!reader.ReadBytes(Query.Length).AsSpan().SequenceEqual(Query)) continue;
                    var port = reader.ReadInt32(); var name = TalosWire.ReadText(reader, 256); TalosWire.End(reader);
                    if (port is < 1 or > 65535 || name.Any(char.IsControl)) continue;
                    var peer = new TalosDiscoveredPeer(name, response.RemoteEndPoint.Address, port);
                    if (peers.Count < 128) peers[$"{peer.Address}:{peer.Port}"] = peer;
                }
                catch (Exception ex) when (ex is IOException or DecoderFallbackException) { }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return peers.Values.OrderBy(p => p.Name, StringComparer.Ordinal).ToArray();
    }
    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _udp.Dispose();
        try { await _run.ConfigureAwait(false); } finally { _stop.Dispose(); }
    }
}
