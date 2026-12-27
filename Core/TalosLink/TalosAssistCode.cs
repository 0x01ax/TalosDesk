using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

/// <summary>
/// 协助码就是每次开启共享随机生成的临时密码。
/// 界面按 4 位分组显示，连接方输入时忽略分隔符与大小写；发现查询只携带哈希。
/// </summary>
public static class TalosAssistCode
{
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
