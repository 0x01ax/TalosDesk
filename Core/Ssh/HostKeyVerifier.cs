using TalosDesk.Hosts;

namespace TalosDesk.Ssh;

/// <summary>待处理的主机密钥。严格模式下 acceptor 必须把完整信息展示给用户,不能只返回 true。</summary>
public sealed record HostKeyVerification(
    EndpointIdentity Endpoint,
    string? ExpectedFingerprint,
    string ActualFingerprint,
    string KeySummary,
    bool IsChanged);

/// <summary>未知或变化的主机密钥被拒绝。</summary>
public class SshHostKeyRejectedException : SshException
{
    public HostKeyVerification Verification { get; }

    public SshHostKeyRejectedException(HostKeyVerification verification, string message)
        : base(message) => Verification = verification;
}

/// <summary>严格模式下已 Pin 的主机密钥发生变化,连接被拒绝。</summary>
public sealed class SshHostKeyMismatchException : SshHostKeyRejectedException
{
    public SshHostKeyMismatchException(HostKeyVerification verification)
        : base(verification,
            $"主机密钥发生变化(用户 {verification.Endpoint.User}@{verification.Endpoint.Host}:{verification.Endpoint.Port}):\n" +
            $"记录中 {verification.ExpectedFingerprint}\n当前   {verification.ActualFingerprint}\n" +
            "可能是设备重装,也可能是中间人。只有人工核对并明确确认后才能替换记录。") { }
}

/// <summary>所有 SSH 入口共用的主机密钥验证、自动更新与严格模式确认。</summary>
public static class HostKeyVerifier
{
    public static EndpointIdentity Verify(SshConnectOptions options, SshHostKey hostKey)
    {
        var endpoint = EndpointIdentity.Create(options, hostKey);
        var expected = KnownHosts.Get(options.Host, options.Port) ?? options.KnownFingerprint;
        if (string.Equals(expected, endpoint.HostKeyFingerprint, StringComparison.Ordinal))
            return endpoint;

        var verification = new HostKeyVerification(
            endpoint, expected, endpoint.HostKeyFingerprint, hostKey.Summary, !string.IsNullOrEmpty(expected));
        if (options.AutoAcceptHostKey)
        {
            if (verification.IsChanged)
                AppLog.Write($"[host-key] 主机密钥变化 {endpoint.User}@{endpoint.Host}:{endpoint.Port},已按自动更新策略替换:" +
                             $"{expected} → {endpoint.HostKeyFingerprint}");
            else
                AppLog.Write($"[host-key] 首次连接 {endpoint.User}@{endpoint.Host}:{endpoint.Port},已自动信任并保存主机密钥 " +
                             endpoint.HostKeyFingerprint);
        }
        else
        {
            var message = verification.IsChanged
                ? $"主机密钥发生变化:{expected} → {endpoint.HostKeyFingerprint}"
                : $"首次连接 {endpoint.User}@{endpoint.Host}:{endpoint.Port},主机密钥 {endpoint.HostKeyFingerprint} 尚未确认";

            if (options.HostKeyAcceptor is null || !options.HostKeyAcceptor(verification))
                throw verification.IsChanged
                    ? new SshHostKeyMismatchException(verification)
                    : new SshHostKeyRejectedException(verification, message + ";没有可交互的确认入口,已拒绝连接");
        }

        // Pin/Replace 会原子落盘;写失败必须让连接失败,不能认证成功却只把指纹留在内存里。
        // 并发首次连接若同时 Pin 到不同指纹,把底层 InvalidOperationException 统一包装成 SshException。
        try
        {
            if (verification.IsChanged)
                KnownHosts.Replace(options.Host, options.Port, endpoint.HostKeyFingerprint);
            else
                KnownHosts.Pin(options.Host, options.Port, endpoint.HostKeyFingerprint);
        }
        catch (InvalidOperationException ex)
        {
            throw new SshException($"保存 {options.Host}:{options.Port} 的主机密钥记录时发生冲突: {ex.Message}", ex);
        }

        return endpoint;
    }
}
