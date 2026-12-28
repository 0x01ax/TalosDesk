using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>设备身份私钥由宿主凭据保护器加密落盘；临时共享密码从不持久化。</summary>
public sealed class TalosIdentity : IDisposable
{
    private static readonly object StoreGate = new();
    private static string? _cachedAssistCode;
    // Windows SChannel 不支持临时私钥句柄；用户密钥容器随证书 Dispose 清理，不使用 PersistKeySet。
    private static X509KeyStorageFlags KeyFlags => X509KeyStorageFlags.Exportable |
        (OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
    public X509Certificate2 Certificate { get; }
    public string Fingerprint => FingerprintOf(Certificate);
    /// <summary>本机固定协助码,由身份证书派生,不同共享会话保持一致。</summary>
    public string AssistCode { get; }
    private TalosIdentity(X509Certificate2 certificate) { Certificate = certificate; AssistCode = TalosAssistCode.FromIdentity(certificate); }
    public static string FingerprintOf(X509Certificate certificate) => Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
    public static TalosIdentity Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=TalosLink", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        var usages = new OidCollection { new("1.3.6.1.5.5.7.3.1"), new("1.3.6.1.5.5.7.3.2") };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(usages, false));
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = created.Export(X509ContentType.Pfx);
        try { return new(X509CertificateLoader.LoadPkcs12(pfx, null, KeyFlags)); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }
    /// <summary>最近一次加载到的本机协助码;应用启动预热后,进入协助页可直接显示,不必等身份读取。</summary>
    public static string? CachedAssistCode => Volatile.Read(ref _cachedAssistCode);
    /// <summary>后台预热本机身份:成功即缓存协助码,失败只记日志,不影响后续正常加载。</summary>
    public static void WarmUp()
    {
        try { using var identity = Load(); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or CryptographicException or UnauthorizedAccessException or FormatException)
        { AppLog.Write("TalosLink 预热本机身份失败: " + ex.Message); }
    }
    public static TalosIdentity Load()
    {
        var secrets = PlatformServices.Secrets ?? throw new InvalidOperationException("设备凭据保护器未注册");
        var root = PlatformServices.Paths?.DataDirectory ?? throw new InvalidOperationException("应用数据目录未注册");
        lock (StoreGate)
        {
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, "taloslink-identity.dat");
            if (File.Exists(path))
            {
                var bytes = Convert.FromBase64String(secrets.Unprotect(File.ReadAllText(path)));
                try
                {
                    var stored = new TalosIdentity(X509CertificateLoader.LoadPkcs12(bytes, null, KeyFlags));
                    Volatile.Write(ref _cachedAssistCode, stored.AssistCode);
                    return stored;
                }
                finally { CryptographicOperations.ZeroMemory(bytes); }
            }
            var identity = Create();
            var pfx = identity.Certificate.Export(X509ContentType.Pfx);
            try
            {
                var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temp, secrets.Protect(Convert.ToBase64String(pfx)));
                File.Move(temp, path);
                Volatile.Write(ref _cachedAssistCode, identity.AssistCode);
                return identity;
            }
            catch { identity.Dispose(); throw; }
            finally { CryptographicOperations.ZeroMemory(pfx); }
        }
    }
    public static bool ValidCertificate(X509Certificate? certificate)
    {
        if (certificate is null) return false;
        using var copy = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        return copy.NotBefore.ToUniversalTime() <= DateTime.UtcNow && copy.NotAfter.ToUniversalTime() > DateTime.UtcNow;
    }
    public void Dispose() => Certificate.Dispose();
}
