using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 设备条目本身是纯数据,但派生属性(默认端口、认证说明、头像字母)直接显示在界面上,
/// 写错了没人会报警,所以单独钉一下。
/// </summary>
public class DeviceRecordTests
{
    [Fact]
    public void OldConfigWithoutProtocolStillLoadsAsSsh()
    {
        // 早期版本的 devices.json 只有这几项
        const string json = """{"Name":"核心交换机","Host":"10.0.0.1","User":"admin"}""";

        var record = JsonSerializer.Deserialize<DeviceRecord>(json)!;

        Assert.Equal(HostProtocol.Ssh, record.Protocol);
        Assert.Equal(22, record.DefaultPort);
        Assert.True(record.VerifyHostKey);
        Assert.True(record.RememberPassword);
    }

    [Theory]
    [InlineData(HostProtocol.Ssh, 22)]
    [InlineData(HostProtocol.Telnet, 23)]
    [InlineData(HostProtocol.Vnc, 5900)]
    [InlineData(HostProtocol.Rdp, 3389)]
    [InlineData(HostProtocol.Serial, 0)]
    public void DefaultPortMatchesProtocol(HostProtocol protocol, int expected)
    {
        var record = new DeviceRecord { Protocol = protocol };

        Assert.Equal(expected, record.DefaultPort);
    }

    [Fact]
    public void AuthLabelReflectsKeyUsage()
    {
        Assert.Equal("密码", new DeviceRecord().AuthLabel);
        Assert.Equal("公钥 + 密码", new DeviceRecord { KeyPath = @"C:\k\id_rsa" }.AuthLabel);
        Assert.Equal("无", new DeviceRecord { Protocol = HostProtocol.Serial }.AuthLabel);
        Assert.Equal("账号 + 密码", new DeviceRecord { Protocol = HostProtocol.Rdp }.AuthLabel);
    }

    [Fact]
    public void TargetKeepsUserPrefixOnlyWhenUserExists()
    {
        Assert.Equal("10.0.0.1", new DeviceRecord { Host = "10.0.0.1" }.Target);
        Assert.Equal("admin@10.0.0.1", new DeviceRecord { Host = "10.0.0.1", User = "admin" }.Target);
    }

    [Fact]
    public void InitialFallsBackToHostThenQuestionMark()
    {
        Assert.Equal("核", new DeviceRecord { Name = "核心" }.Initial);
        Assert.Equal("1", new DeviceRecord { Host = "10.0.0.1" }.Initial);
        Assert.Equal("?", new DeviceRecord().Initial);
    }

    [Fact]
    public void CloneIsIndependentForValueFields()
    {
        var original = new DeviceRecord { Name = "a" };
        var copy = original.Clone();
        copy.Name = "b";

        Assert.Equal("a", original.Name);
        Assert.Equal(original.Id, copy.Id);
    }
}

/// <summary>
/// 密码要能原样解回来。这条路径坏了的表现是「明明记住了密码,每次还要重输」,
/// 而且异常被 ReadPassword 吞掉,只进日志 —— 不测就只能等用户报障。
/// </summary>
public class SecretProtectorTests
{
    [Fact]
    public void ProtectAndUnprotectRoundTrips()
    {
        const string password = "P@ssw0rd-with-中文-and-symbols!#$%";

        var cipher = SecretProtector.Protect(password);
        var back = SecretProtector.Unprotect(cipher);

        Assert.Equal(password, back);
    }

    [Fact]
    public void CipherDoesNotContainPlaintext()
    {
        const string password = "Zhq-Verify-Only";

        var cipher = SecretProtector.Protect(password);

        Assert.DoesNotContain(password, cipher);
    }

    [Fact]
    public void UnprotectRejectsGarbage()
    {
        // 手工改过的配置文件要落进「解不开」分支,而不是抛到界面线程
        Assert.ThrowsAny<Exception>(() => SecretProtector.Unprotect(Convert.ToBase64String(new byte[] { 1, 2, 3 })));
    }
}

/// <summary>
/// 私钥登记时就要解析出算法和指纹。这里用 .NET 自己导出的 PEM 当输入,
/// 覆盖 PKCS#8 明文与带密码两条路径。
/// </summary>
public class PrivateKeyDescriptionTests
{
    private static string WriteTempPem(string pem)
    {
        var path = Path.Combine(Path.GetTempPath(), "talosdesk-test-" + Guid.NewGuid().ToString("N") + ".pem");
        File.WriteAllText(path, pem);
        return path;
    }

    [Fact]
    public void PlainPkcs8RsaKeyIsAcceptedAndGetsFingerprint()
    {
        using var rsa = RSA.Create(2048);
        var path = WriteTempPem(rsa.ExportPkcs8PrivateKeyPem());

        try
        {
            var (algorithm, summary, fingerprint) = KeyStore.Describe(path);

            Assert.Equal("rsa-sha2-256", algorithm);
            Assert.Contains("RSA", summary);
            // 指纹就是 base64 的 SHA256,SSH 里不带补位的 '='
            Assert.StartsWith("SHA256:", fingerprint);
            Assert.DoesNotContain('=', fingerprint);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EncryptedPemWithoutPassphraseIsRejectedWithExplanation()
    {
        using var rsa = RSA.Create(2048);
        var path = WriteTempPem(rsa.ExportEncryptedPkcs8PrivateKeyPem(
            "secret",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));

        try
        {
            // 登记时不带密码,所以必须当场说清楚「这把钥匙有密码」,而不是留到连接时报认证失败
            var ex = Assert.Throws<SshException>(() => { KeyStore.Describe(path); });
            Assert.Contains("密码", ex.Message);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void EncryptedPemOpensWithRightPassphrase()
    {
        using var rsa = RSA.Create(2048);
        var path = WriteTempPem(rsa.ExportEncryptedPkcs8PrivateKeyPem(
            "secret",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));

        try
        {
            var key = SshPrivateKey.Load(path, "secret");
            Assert.Equal("rsa-sha2-256", key.Algorithm);
            Assert.NotEmpty(key.PublicBlob);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WrongPassphraseIsRejected()
    {
        using var rsa = RSA.Create(2048);
        var path = WriteTempPem(rsa.ExportEncryptedPkcs8PrivateKeyPem(
            "secret",
            new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));

        try
        {
            Assert.ThrowsAny<Exception>(() => { SshPrivateKey.Load(path, "wrong"); });
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void MissingFileSaysSoInsteadOfThrowingIoException()
    {
        var path = Path.Combine(Path.GetTempPath(), "talosdesk-does-not-exist.pem");

        var ex = Assert.Throws<SshException>(() => { SshPrivateKey.Load(path, ""); });

        Assert.Contains("找不到私钥文件", ex.Message);
    }

    [Fact]
    public void EmptyPathIsRejectedBeforeTouchingDisk()
    {
        var ex = Assert.Throws<SshException>(() => SshPrivateKey.Load("", ""));

        Assert.Contains("没有指定私钥文件", ex.Message);
    }
}
