using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using TalosDesk.TalosLink;

var access = Environment.GetEnvironmentVariable("TALOSLINK_RELAY_TOKEN");
if (args.Length != 2 || !int.TryParse(args[0], out var port) || port is < 1 or > 65535
    || access is not { Length: >= 24 and <= 256 })
{
    Console.Error.WriteLine("Set TALOSLINK_RELAY_TOKEN (24–256 characters). Usage: TalosLink.Relay <port> <certificate.pfx>");
    return 2;
}
using var certificate = X509CertificateLoader.LoadPkcs12FromFile(args[1],
    Environment.GetEnvironmentVariable("TALOSLINK_RELAY_PFX_PASSWORD"),
    OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
if (!certificate.HasPrivateKey) throw new ArgumentException("A TLS certificate with its private key is required.");
using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
var listener = TcpListener.Create(port);
listener.Start(128);
Console.WriteLine($"TalosLink relay listening on TCP {port}");
try { await new RelayHub(certificate, access).Run(listener, stop.Token); }
finally { listener.Stop(); }
return 0;
