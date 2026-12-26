using System.IO;
using System.Text.Json;
using TalosDesk.Hosts;
using TalosDesk.Ssh;
using Xunit;

namespace TalosDesk.Tests;

[CollectionDefinition("KnownHosts", DisableParallelization = true)]
public sealed class KnownHostsCollection;

[Collection("KnownHosts")]
public sealed class HostKeyVerifierTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "talos-known-hosts-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;
    private readonly string _originalLogPath;

    public HostKeyVerifierTests()
    {
        Directory.CreateDirectory(_folder);
        _file = Path.Combine(_folder, "known_hosts.json");
        _originalLogPath = AppLog.FilePath;
        AppLog.Redirect(Path.Combine(_folder, "desktop.log"));
        KnownHosts.ResetForTests(_file);
    }

    [Fact]
    public void UnknownKeyIsAutomaticallyAcceptedWithoutPromptByDefault()
    {
        var options = new SshConnectOptions
        {
            Host = "example.com",
            User = "root",
            HostKeyAcceptor = _ => throw new InvalidOperationException("自动模式不应调用确认回调"),
        };

        var endpoint = HostKeyVerifier.Verify(options, TestHostKey.HostKey);

        Assert.Equal(TestHostKey.Fingerprint, endpoint.HostKeyFingerprint);
        Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void ChangedKeyIsAutomaticallyReplacedByDefault()
    {
        KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint);
        var changed = TestHostKey.CreateDifferentHostKey();
        var options = new SshConnectOptions { Host = "example.com", User = "root" };

        var endpoint = HostKeyVerifier.Verify(options, changed);

        Assert.Equal(changed.FingerprintSha256, endpoint.HostKeyFingerprint);
        Assert.Equal(changed.FingerprintSha256, KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void AutomaticAcceptanceFailsWhenKnownHostsCannotBePersisted()
    {
        var blocked = Path.Combine(_folder, "directory-instead-of-file");
        Directory.CreateDirectory(blocked);
        KnownHosts.ResetForTests(blocked);
        var options = new SshConnectOptions { Host = "example.com", User = "root" };

        var error = Record.Exception(() => HostKeyVerifier.Verify(options, TestHostKey.HostKey));

        Assert.NotNull(error);
        Assert.Null(KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void UnknownKeyWithoutAcceptorIsRejectedAndNotPinned()
    {
        var options = Options("EXAMPLE.COM.", verifyHostKey: false);

        var error = Assert.Throws<SshHostKeyRejectedException>(() =>
            HostKeyVerifier.Verify(options, TestHostKey.HostKey));

        Assert.False(error.Verification.IsChanged);
        Assert.Null(error.Verification.ExpectedFingerprint);
        Assert.Null(KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void ExplicitAcceptancePinsUnknownKeyOnce()
    {
        HostKeyVerification? shown = null;
        var options = Options("example.com", hostKeyAcceptor: verification =>
        {
            shown = verification;
            return true;
        });

        var endpoint = HostKeyVerifier.Verify(options, TestHostKey.HostKey);

        Assert.NotNull(shown);
        Assert.False(shown.IsChanged);
        Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
        Assert.Equal("example.com", endpoint.Host);

        var acceptedAgain = HostKeyVerifier.Verify(
            Options("example.com", hostKeyAcceptor: _ => throw new InvalidOperationException("已 Pin 的密钥不应再次询问")),
            TestHostKey.HostKey);
        Assert.Equal(endpoint, acceptedAgain);
    }

    [Fact]
    public void ChangedKeyWithoutAcceptorKeepsOriginalFingerprint()
    {
        KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint);

        var error = Assert.Throws<SshHostKeyMismatchException>(() =>
            HostKeyVerifier.Verify(Options("example.com"), TestHostKey.CreateDifferentHostKey()));

        Assert.True(error.Verification.IsChanged);
        Assert.Equal(TestHostKey.Fingerprint, error.Verification.ExpectedFingerprint);
        Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void ExplicitAcceptanceReplacesChangedKey()
    {
        KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint);
        var changed = TestHostKey.CreateDifferentHostKey();
        var options = Options("example.com", hostKeyAcceptor: _ => true);

        var endpoint = HostKeyVerifier.Verify(options, changed);

        Assert.Equal(changed.FingerprintSha256, endpoint.HostKeyFingerprint);
        Assert.Equal(changed.FingerprintSha256, KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void ExplicitExpectedFingerprintIsEnforcedWithoutAcceptor()
    {
        var options = Options("example.com",
            knownFingerprint: TestHostKey.CreateDifferentHostKey().FingerprintSha256);

        var error = Assert.Throws<SshHostKeyMismatchException>(() =>
            HostKeyVerifier.Verify(options, TestHostKey.HostKey));

        Assert.True(error.Verification.IsChanged);
        Assert.Null(KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void SetCannotOverwriteADifferentFingerprint()
    {
        KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint);

        Assert.Throws<InvalidOperationException>(() =>
            KnownHosts.Set("EXAMPLE.COM.", 22, TestHostKey.CreateDifferentHostKey().FingerprintSha256));
        Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void HostLookupNormalizesCaseAndTrailingDot()
    {
        Assert.True(KnownHosts.Pin("EXAMPLE.COM.", 22, TestHostKey.Fingerprint));

        Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
        Assert.Single(KnownHosts.List());
    }

    [Fact]
    public void FailedPinDoesNotLeaveAnInMemoryEntry()
    {
        var blocked = Path.Combine(_folder, "directory-instead-of-file");
        Directory.CreateDirectory(blocked);
        KnownHosts.ResetForTests(blocked);

        var error = Record.Exception(() => KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint));

        Assert.NotNull(error);
        Assert.Null(KnownHosts.Get("example.com", 22));
    }

    [Fact]
    public void FailedReplaceRestoresPreviousFingerprint()
    {
        KnownHosts.Pin("example.com", 22, TestHostKey.Fingerprint);
        // Linux 允许替换仍被打开的文件;用目录阻挡发布,两平台都产生真实 I/O 失败。
        var backup = _file + ".previous";
        File.Move(_file, backup);
        Directory.CreateDirectory(_file);
        try
        {
            var error = Record.Exception(() =>
                KnownHosts.Replace("example.com", 22, TestHostKey.CreateDifferentHostKey().FingerprintSha256));
            Assert.NotNull(error);
            Assert.Equal(TestHostKey.Fingerprint, KnownHosts.Get("example.com", 22));
            Assert.Equal(TestHostKey.Fingerprint,
                JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(backup))!["example.com:22"]);
        }
        finally
        {
            Directory.Delete(_file);
            File.Move(backup, _file);
        }
    }

    [Fact]
    public void EndpointCacheKeyIncludesPortUserAndHostKey()
    {
        var endpoint = HostKeyVerifier.Verify(
            Options("example.com", knownFingerprint: TestHostKey.Fingerprint), TestHostKey.HostKey);
        var otherUser = EndpointIdentity.Create(Options("example.com", user: "other"), TestHostKey.HostKey);
        var otherKey = EndpointIdentity.Create(Options("example.com"), TestHostKey.CreateDifferentHostKey());

        Assert.Contains("|22|", endpoint.CacheKey);
        Assert.Contains(":root|", endpoint.CacheKey);
        Assert.Contains(TestHostKey.Fingerprint, endpoint.CacheKey);
        Assert.NotEqual(endpoint.CacheKey, otherUser.CacheKey);
        Assert.NotEqual(endpoint.CacheKey, otherKey.CacheKey);
    }

    [Fact]
    public void NonInteractiveConversionDropsAcceptorButKeepsSeparateCredentials()
    {
        var options = new SshOptions
        {
            Host = "example.com",
            User = "root",
            Password = "account-password",
            KeyPath = "key.pem",
            KeyPassphrase = "key-passphrase",
            KnownFingerprint = TestHostKey.Fingerprint,
            HostKeyAcceptor = _ => true,
        };

        var converted = options.ToConnectOptions(interactive: false);

        Assert.Null(converted.HostKeyAcceptor);
        Assert.True(options.AutoAcceptHostKey);
        Assert.True(converted.AutoAcceptHostKey);
        Assert.Equal("account-password", converted.Password);
        Assert.Equal("key-passphrase", converted.KeyPassphrase);
        Assert.Equal(TestHostKey.Fingerprint, converted.KnownFingerprint);
    }

    [Fact]
    public void PrivateKeyPassphraseIsNotPersistedByDefaultAndStaysSeparate()
    {
        var device = new DeviceRecord { Name = "test", Host = "example.com", User = "root" };
        Assert.False(device.RememberKeyPassphrase);

        DeviceStore.WriteKeyPassphrase(device, "key-passphrase");
        DeviceStore.WritePassword(device, "account-password");

        Assert.Null(device.KeyPassphraseCipher);
        Assert.Null(DeviceStore.ReadKeyPassphrase(device));
        Assert.Equal("account-password", DeviceStore.ReadPassword(device));

        device.RememberKeyPassphrase = true;
        DeviceStore.WriteKeyPassphrase(device, "key-passphrase");

        Assert.NotNull(device.KeyPassphraseCipher);
        Assert.NotEqual(device.PasswordCipher, device.KeyPassphraseCipher);
        Assert.Equal("key-passphrase", DeviceStore.ReadKeyPassphrase(device));
        Assert.DoesNotContain("key-passphrase", JsonSerializer.Serialize(device));
        Assert.DoesNotContain("account-password", JsonSerializer.Serialize(device));
    }

    [Fact]
    public void OldDeviceJsonKeepsCredentialCompatibility()
    {
        var device = JsonSerializer.Deserialize<DeviceRecord>(
            "{\"Host\":\"example.com\",\"User\":\"root\",\"VerifyHostKey\":false}");

        Assert.NotNull(device);
        // 旧显式 false 只保留兼容字段,实际策略由 AutoAcceptHostKey 控制。
        Assert.False(device.VerifyHostKey);
        Assert.True(new DeviceRecord().VerifyHostKey);
        Assert.Null(device.KeyPassphraseCipher);
        Assert.False(device.RememberKeyPassphrase);
    }

    private static SshConnectOptions Options(string host, bool verifyHostKey = true,
        string? knownFingerprint = null, Func<HostKeyVerification, bool>? hostKeyAcceptor = null, string user = "root",
        bool autoAcceptHostKey = false) => new()
    {
        Host = host,
        Port = 22,
        User = user,
        Password = "account-password",
        VerifyHostKey = verifyHostKey,
        AutoAcceptHostKey = autoAcceptHostKey,
        KnownFingerprint = knownFingerprint,
        HostKeyAcceptor = hostKeyAcceptor,
    };

    public void Dispose()
    {
        KnownHosts.ResetForTests(null);
        AppLog.Flush();
        AppLog.Redirect(_originalLogPath);
        try { Directory.Delete(_folder, true); } catch (Exception) { }
    }
}
