using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

/// <summary>
/// 验证码是连接时的认证凭据,固定 6 位大写字母与数字混合。
/// 字符池去掉易混淆的 I/L/O/U 与 0/1,生成时保证至少含一位字母和一位数字;连接方输入时忽略空白与连字符、不区分大小写。
/// 短期验证码进入共享页时即随机生成、开启共享直接用该码,连接验证通过一次即作废并自动换新,停止共享后同样换新;
/// 短期与长期都支持手动换一个,长期验证码由用户设定并加密保存。
/// </summary>
public static class TalosVerifyCode
{
    public const int Length = 6;

    private const string Alphabet = "ABCDEFGHJKMNPQRSTVWXYZ23456789";

    public static string Generate()
    {
        while (true)
        {
            var chars = new char[Length];
            var hasLetter = false;
            var hasDigit = false;
            for (var i = 0; i < Length; i++)
            {
                var ch = Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)];
                if (char.IsAsciiDigit(ch)) hasDigit = true; else hasLetter = true;
                chars[i] = ch;
            }
            if (hasLetter && hasDigit) return new string(chars);
        }
    }

    /// <summary>只接受 ASCII 字母与数字(统一转大写)及空白/连字符;出现其它字符返回空串。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsAsciiLetterOrDigit(ch)) builder.Append(char.ToUpperInvariant(ch));
            else if (!char.IsWhiteSpace(ch) && ch != '-') return "";
        }
        return builder.ToString();
    }

    public static bool IsValid(string? text) => Normalize(text).Length == Length;
}
