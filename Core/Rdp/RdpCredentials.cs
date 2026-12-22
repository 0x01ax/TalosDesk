namespace TalosDesk.Rdp;

/// <summary>
/// 登录用户名拆分。CredSSP(NTLMv2)与 Client Info 都要「域 + 用户」分开传:
///   DOMAIN\user → 域 DOMAIN、用户 user;
///   user@domain → 整串原样作用户名、域留空(UPN 在 NTLMv2 里就是这么算响应密钥的,
///                 拆成 user + domain 反而算错);
///   user        → 本地账户,域留空。
/// </summary>
public readonly record struct RdpCredentials(string User, string Domain)
{
    public static RdpCredentials Split(string? user)
    {
        var trimmed = (user ?? "").Trim();
        var slash = trimmed.IndexOf('\\');
        if (slash >= 0)
        {
            var domain = trimmed[..slash].Trim();
            var name = trimmed[(slash + 1)..].Trim();
            return new RdpCredentials(name, domain);
        }

        return new RdpCredentials(trimmed, "");
    }

    /// <summary>日志里用的显示名(DOMAIN\user)。</summary>
    public string Display => Domain.Length > 0 ? $"{Domain}\\{User}" : User;
}
