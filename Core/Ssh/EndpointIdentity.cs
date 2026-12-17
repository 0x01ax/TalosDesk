namespace TalosDesk.Ssh;

/// <summary>
/// 一条已认证连接的端点身份。主机密钥是指纹而不是密钥原文,可以安全地用于缓存与续传校验。
/// </summary>
public sealed record EndpointIdentity(string Host, int Port, string User, string HostKeyFingerprint)
{
    public static EndpointIdentity Create(SshConnectOptions options, SshHostKey hostKey) =>
        Create(options, hostKey.FingerprintSha256);

    /// <summary>用调用方已经固定或刚从 KnownHosts 读到的指纹构造预期身份。</summary>
    public static EndpointIdentity Create(SshConnectOptions options, string hostKeyFingerprint) =>
        new(options.Host.Trim().TrimEnd('.').ToLowerInvariant(), options.Port, options.User, hostKeyFingerprint);

    /// <summary>无歧义的稳定缓存键;host 可能含冒号,不能用简单的 host:port 拼接。</summary>
    public string CacheKey =>
        $"{Host.Length}:{Host}|{Port}|{User.Length}:{User}|{HostKeyFingerprint}";
}
