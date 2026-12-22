using System.IO;

namespace TalosDesk.Rdp;

/// <summary>待确认的 RDP 服务端证书。acceptor 必须把完整信息展示给用户,不能只返回 true。</summary>
public sealed record RdpCertificateVerification(
    string Host,
    int Port,
    string ExpectedFingerprint,
    string ActualFingerprint,
    string Subject)
{
    public string Target => $"{Host}:{Port}";
}

/// <summary>
/// RDP 服务端证书的 TOFU 校验(思路同 SSH 的 HostKeyVerifier):
///   · 调用方显式给了指纹(expectedFingerprint):必须一致,不自动记录也不询问;
///   · 首次连接:记录当前 SHA-256 指纹,记日志后放行;
///   · 指纹一致:放行;
///   · 指纹变化:必须经 acceptor 人工确认才替换记录,没有确认入口或用户拒绝就断连。
/// 指纹写入失败必须让连接失败,不能只在内存里信任。
/// </summary>
public static class RdpCertificateVerifier
{
    public static void Verify(string host, int port, string actualFingerprint, string subject,
        string? explicitExpected, Func<RdpCertificateVerification, bool>? acceptor, Action<string>? log)
    {
        var write = log ?? (_ => { });

        if (!string.IsNullOrEmpty(explicitExpected))
        {
            if (string.Equals(explicitExpected, actualFingerprint, StringComparison.OrdinalIgnoreCase))
                return;

            throw new RdpException(
                $"服务端证书和指定指纹不一致(当前 {actualFingerprint},记录 {explicitExpected})。\n" +
                "确认证书更换后更新指纹记录再连。");
        }

        var stored = RdpKnownHosts.Get(host, port);
        if (stored is null)
        {
            try
            {
                RdpKnownHosts.Pin(host, port, actualFingerprint);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                throw new RdpException($"保存 RDP 服务端证书指纹失败:{ex.Message}", ex);
            }

            write($"首次连接 {host}:{port},已信任并记录 RDP 证书指纹 SHA-256 {actualFingerprint}");
            return;
        }

        if (string.Equals(stored, actualFingerprint, StringComparison.OrdinalIgnoreCase))
            return;

        var verification = new RdpCertificateVerification(host, port, stored, actualFingerprint, subject);
        if (acceptor is null || !acceptor(verification))
        {
            throw new RdpException(
                $"RDP 服务端证书指纹发生变化({host}:{port}):\n" +
                $"记录中 {stored}\n当前   {actualFingerprint}\n" +
                "可能是设备重装或换了证书,也可能是中间人。人工确认无误后才能替换记录。");
        }

        try
        {
            RdpKnownHosts.Replace(host, port, actualFingerprint);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new RdpException($"更新 RDP 服务端证书指纹失败:{ex.Message}", ex);
        }

        write($"RDP 服务端证书指纹已更新 {host}:{port}: {stored} → {actualFingerprint}");
    }
}
