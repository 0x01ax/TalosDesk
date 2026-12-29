using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TalosDesk.TalosLink;

/// <summary>
/// 协助码是本机固定身份码,由设备身份证书派生,更换共享也不变。
/// 界面按 4 位分组显示,连接方输入时忽略分隔符与大小写;它只用于识别设备与发现查询(只携带哈希),不是认证凭据。
/// </summary>
public static class TalosAssistCode
{
    public const int Length = 12;
    private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";
    public static bool IsValid(string? text) => text is not null
        && text.All(c => char.IsAsciiLetterOrDigit(c) || c == '-' || char.IsWhiteSpace(c))
        && Normalize(text) is { Length: Length } code && code.All(Alphabet.Contains);

    /// <summary>由设备身份证书派生 12 位固定协助码;字母表 32 个字符正好整除 256。</summary>
    public static string FromIdentity(X509Certificate2 certificate) => FromFingerprint(TalosIdentity.FingerprintOf(certificate));

    public static string FromFingerprint(string fingerprint)
    {
        var hash = Convert.FromHexString(fingerprint);
        if (hash.Length != 32) throw new ArgumentException("设备指纹无效", nameof(fingerprint));
        var chars = new char[Length];
        for (var i = 0; i < chars.Length; i++) chars[i] = Alphabet[hash[i] % Alphabet.Length];
        return new string(chars);
    }

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            if (char.IsAsciiLetterOrDigit(ch)) builder.Append(char.ToUpperInvariant(ch));
        return builder.ToString();
    }

    public static string Format(string code)
    {
        var normalized = Normalize(code);
        if (normalized.Length <= 4) return normalized;
        var builder = new StringBuilder(normalized.Length + normalized.Length / 4);
        for (var i = 0; i < normalized.Length; i++)
        {
            if (i > 0 && i % 4 == 0) builder.Append('-');
            builder.Append(normalized[i]);
        }
        return builder.ToString();
    }

    public static byte[] Hash(string code) =>
        SHA256.HashData(Encoding.UTF8.GetBytes("taloslink/assist/" + Normalize(code)));
}
