using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

public sealed record TalosDiscoveredPeer(string Name, IPAddress Address, int Port)
{
    public override string ToString() => $"{Name} · {Address}:{Port}";
}

/// <summary>
/// 局域网发现只是地址提示，不携带密码，也不作为证书信任来源。
/// 查询必须带上协助码哈希，共享方只回答匹配的请求；连接后仍要核对设备指纹并由共享方逐次审批。
/// </summary>
public sealed class TalosDiscovery : IAsyncDisposable
{
    public const int DiscoveryPort = 36972;
    private const int HashLength = 32;
    private static readonly byte[] Query = Encoding.ASCII.GetBytes("TLK2-DISCOVER");
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _run;
    private readonly int _hostPort;
    private readonly string _name;
    private readonly byte[] _hash;
    private volatile string _advertise;
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    public TalosDiscovery(int hostPort, string name, string code, IPAddress advertise, int discoveryPort = DiscoveryPort)
    {
        _hostPort = hostPort;
        _name = new string(name.Where(c => !char.IsControl(c)).Take(64).ToArray());
        _hash = TalosAssistCode.Hash(code);
        _advertise = advertise.ToString();
        _udp = new UdpClient(AddressFamily.InterNetwork);
        _udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _udp.Client.Bind(new IPEndPoint(IPAddress.Any, discoveryPort));
        _run = Respond();
    }

    public IPAddress Advertise { set => _advertise = value.ToString(); }

    private async Task Respond()
    {
        var since = Environment.TickCount64; var count = 0;
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var datagram = await _udp.ReceiveAsync(_stop.Token).ConfigureAwait(false);
                var data = datagram.Buffer.AsSpan();
                if (data.Length != Query.Length + HashLength || !data[..Query.Length].SequenceEqual(Query)) continue;
                if (!TalosWire.IsLan(datagram.RemoteEndPoint.Address)) continue;
                if (!CryptographicOperations.FixedTimeEquals(data.Slice(Query.Length, HashLength), _hash)) continue;
                if (Environment.TickCount64 - since >= 1000) { count = 0; since = Environment.TickCount64; }
                if (++count > 20) continue;
                var response = TalosWire.Pack(w =>
                {
                    w.Write(Query); w.Write(_hash); w.Write(_hostPort); TalosWire.Text(w, _advertise); TalosWire.Text(w, _name);
                });
                try { await _udp.SendAsync(response, datagram.RemoteEndPoint, _stop.Token).ConfigureAwait(false); }
                catch (SocketException) { }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    public static async Task<TalosDiscoveredPeer?> Resolve(string code, CancellationToken token, int discoveryPort = DiscoveryPort,
        IReadOnlyList<IPAddress>? probes = null, TimeSpan? wait = null)
    {
        var hash = TalosAssistCode.Hash(code);
        var query = TalosWire.Pack(w => { w.Write(Query); w.Write(HashLength == hash.Length ? hash : hash[..HashLength]); });
        using var udp = new UdpClient(AddressFamily.InterNetwork) { EnableBroadcast = true };
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(wait ?? TimeSpan.FromMilliseconds(2500));
        var targets = new HashSet<IPAddress>();
        if (probes is not null)
        {
            foreach (var probe in probes) targets.Add(probe);
        }
        else
        {
            targets.Add(IPAddress.Broadcast);
            targets.Add(IPAddress.Loopback);
            foreach (var network in NetworkInterface.GetAllNetworkInterfaces().Where(n => n.OperationalStatus == OperationalStatus.Up))
            {
                var properties = network.GetIPProperties();
                foreach (var address in properties.UnicastAddresses.Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork))
                {
                    targets.Add(address.Address);
                    try
                    {
                        var ip = address.Address.GetAddressBytes(); var mask = address.IPv4Mask.GetAddressBytes();
                        targets.Add(new IPAddress(ip.Select((b, i) => (byte)(b | ~mask[i])).ToArray()));
                    }
                    catch (ArgumentException) { }
                }
            }
        }
        foreach (var target in targets)
            try { await udp.SendAsync(query, new IPEndPoint(target, discoveryPort), timeout.Token).ConfigureAwait(false); }
            catch (SocketException) { }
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
                    if (!CryptographicOperations.FixedTimeEquals(reader.ReadBytes(HashLength), hash)) continue;
                    var port = reader.ReadInt32();
                    var advertise = TalosWire.ReadText(reader, 64);
                    var name = TalosWire.ReadText(reader, 256);
                    TalosWire.End(reader);
                    if (port is < 1 or > 65535 || name.Any(char.IsControl)) continue;
                    var address = IPAddress.TryParse(advertise, out var chosen) && TalosWire.IsLan(chosen) ? chosen : response.RemoteEndPoint.Address;
                    return new TalosDiscoveredPeer(name, address, port);
                }
                catch (Exception ex) when (ex is IOException or DecoderFallbackException) { }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _udp.Dispose();
        try { await _run.ConfigureAwait(false); } finally { _stop.Dispose(); }
    }
}
