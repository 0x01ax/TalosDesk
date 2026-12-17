namespace TalosDesk.Platform;

/// <summary>
/// 敏感字符串加解密(设备密码、代理密码、订阅地址、私钥口令)。
/// Windows 壳用 DPAPI;macOS 换 Keychain;Linux 换 libsecret 或本机密钥 + AES-GCM。
/// </summary>
public interface ISecretProtector
{
    string Protect(string plaintext);

    string Unprotect(string cipher);
}
