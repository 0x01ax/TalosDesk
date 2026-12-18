using System.Security.Cryptography;
using System.Text;
using TalosDesk.Platform;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Linux 下的凭据保护:本机随机密钥 + AES-256-GCM。
///
/// 不依赖桌面密钥环(libsecret):密钥落在应用数据目录的 secret.key,权限 0600,
/// 密文带 "lnx1:" 前缀,与 Windows DPAPI 写出的密文互不混淆(跨系统迁移本就不通用)。
/// 密钥文件丢了或换了用户,解密会抛 <see cref="CryptographicException"/>,与 DPAPI 失败一致。
/// </summary>
internal sealed class LinuxSecretProtector : ISecretProtector
{
    private const string Prefix = "lnx1:";
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;

    private readonly object _lock = new();
    private byte[]? _key;

    public string Protect(string text)
    {
        var key = GetKey();
        var plain = Encoding.UTF8.GetBytes(text);
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var cipher = new byte[plain.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plain, cipher, tag);

        var output = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, output, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, output, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, output, NonceSize + TagSize, cipher.Length);
        return Prefix + Convert.ToBase64String(output);
    }

    public string Unprotect(string cipher)
    {
        if (!cipher.StartsWith(Prefix, StringComparison.Ordinal))
            throw new CryptographicException("凭据不是 Linux 版写入的密文");

        var data = Convert.FromBase64String(cipher[Prefix.Length..]);
        if (data.Length < NonceSize + TagSize)
            throw new CryptographicException("凭据密文长度不对");

        var key = GetKey();
        var nonce = data.AsSpan(0, NonceSize);
        var tag = data.AsSpan(NonceSize, TagSize);
        var body = data.AsSpan(NonceSize + TagSize);
        var plain = new byte[body.Length];
        using var aes = new AesGcm(key, TagSize);
        aes.Decrypt(nonce, body, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    private byte[] GetKey()
    {
        lock (_lock)
        {
            if (_key is not null)
                return _key;

            var dir = AppPaths.DataDirectory;
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, "secret.key");
            if (File.Exists(path))
            {
                var existing = File.ReadAllBytes(path);
                if (existing.Length == KeySize)
                    return _key = existing;
            }

            var created = RandomNumberGenerator.GetBytes(KeySize);
            using (var stream = new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.Create,
                Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite,
            }))
            {
                stream.Write(created, 0, created.Length);
            }

            try
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
                // 文件系统不支持 chmod(如 FAT/NTFS 挂载)时不至于让首次启动失败。
            }

            return _key = created;
        }
    }
}
