using System.Security.Cryptography;
using System.Text;

namespace TalosDesk.TalosLink;

/// <summary>
/// 验证码是连接时的认证凭据,固定 6 位数字。
/// 短期验证码每次开启共享随机生成;长期验证码由用户设定并加密保存。连接方输入时忽略空白与连字符。
/// </summary>
public static class TalosVerifyCode
{
    public const int Length = 6;

    public static string Generate()
    {
        var chars = new char[Length];
        for (var i = 0; i < Length; i++) chars[i] = (char)('0' + RandomNumberGenerator.GetInt32(10));
        return new string(chars);
    }

    /// <summary>只接受数字与空白/连字符;出现其它字符返回空串。</summary>
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsAsciiDigit(ch)) builder.Append(ch);
            else if (!char.IsWhiteSpace(ch) && ch != '-') return "";
        }
        return builder.ToString();
    }

    public static bool IsValid(string? text) => Normalize(text).Length == Length;
}
