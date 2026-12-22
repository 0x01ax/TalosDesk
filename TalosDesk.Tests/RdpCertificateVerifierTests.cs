using System;
using System.IO;
using TalosDesk.Rdp;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 服务端证书的 TOFU 校验:首次记录不拦、一致放行、变化必须人工确认后才替换,
/// 显式指定指纹时严格比对且不落本地记录。
/// </summary>
[Collection("KnownHosts")]
public sealed class RdpCertificateVerifierTests : IDisposable
{
    private const string FpA = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string FpB = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";

    private readonly string _folder = Path.Combine(Path.GetTempPath(), "talos-rdp-certs-" + Guid.NewGuid().ToString("N"));
    private readonly string _file;

    public RdpCertificateVerifierTests()
    {
        Directory.CreateDirectory(_folder);
        _file = Path.Combine(_folder, "rdp_certs.json");
        RdpKnownHosts.ResetForTests(_file);
    }

    public void Dispose()
    {
        RdpKnownHosts.ResetForTests(null);
        try
        {
            Directory.Delete(_folder, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清不掉不影响结论
        }
    }

    [Fact]
    public void FirstConnectionPinsFingerprintWithoutPrompt()
    {
        var asked = false;

        RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpA, "CN=rdp", null,
            _ => { asked = true; return false; }, null);

        Assert.False(asked);
        Assert.Equal(FpA, RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void MatchingFingerprintPassesWithoutPrompt()
    {
        RdpKnownHosts.Pin("rdp.example.com", 3389, FpA);
        var asked = 0;

        RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpA, "CN=rdp", null,
            _ => { asked++; return false; }, null);

        Assert.Equal(0, asked);
    }

    [Fact]
    public void ChangedFingerprintWithoutAcceptorIsRejectedAndNotReplaced()
    {
        RdpKnownHosts.Pin("rdp.example.com", 3389, FpA);

        var ex = Assert.Throws<RdpException>(() =>
            RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpB, "CN=rdp", null, null, null));

        Assert.Contains("发生变化", ex.Message);
        Assert.DoesNotContain("提前关闭", ex.Message);
        Assert.Equal(FpA, RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void ChangedFingerprintRejectedByUserIsNotReplaced()
    {
        RdpKnownHosts.Pin("rdp.example.com", 3389, FpA);
        RdpCertificateVerification? seen = null;

        Assert.Throws<RdpException>(() =>
            RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpB, "CN=rdp-new", null,
                v => { seen = v; return false; }, null));

        Assert.NotNull(seen);
        Assert.Equal(FpA, seen!.ExpectedFingerprint);
        Assert.Equal(FpB, seen.ActualFingerprint);
        Assert.Equal("CN=rdp-new", seen.Subject);
        Assert.Equal("rdp.example.com:3389", seen.Target);
        Assert.Equal(FpA, RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void ChangedFingerprintAcceptedByUserReplacesRecord()
    {
        RdpKnownHosts.Pin("rdp.example.com", 3389, FpA);

        RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpB, "CN=rdp-new", null, _ => true, null);

        Assert.Equal(FpB, RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void ExplicitExpectedFingerprintMustMatchAndIsNotPinned()
    {
        Assert.Throws<RdpException>(() =>
            RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpA, "CN=rdp", FpB, _ => true, null));
        Assert.Null(RdpKnownHosts.Get("rdp.example.com", 3389));

        RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpA, "CN=rdp", FpA, _ => true, null);
        Assert.Null(RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void HostNameIsNormalizedForLookup()
    {
        RdpCertificateVerifier.Verify("RDP.Example.COM.", 3389, FpA, "CN=rdp", null, null, null);

        Assert.Equal(FpA, RdpKnownHosts.Get("rdp.example.com", 3389));
    }

    [Fact]
    public void ListAndRemoveManagePinnedEntries()
    {
        RdpKnownHosts.Pin("b.example.com", 3389, FpA);
        RdpKnownHosts.Pin("a.example.com", 3390, FpB);

        var list = RdpKnownHosts.List();
        Assert.Equal(2, list.Count);
        Assert.Equal("a.example.com:3390", list[0].Target);
        Assert.Equal("b.example.com:3389", list[1].Target);
        Assert.Equal(FpB, list[0].Fingerprint);

        RdpKnownHosts.Remove("A.Example.com.", 3390);
        Assert.Null(RdpKnownHosts.Get("a.example.com", 3390));
        Assert.Single(RdpKnownHosts.List());

        // 移除不存在的记录是空操作,不抛也不写坏文件。
        RdpKnownHosts.Remove("missing.example.com", 3389);
    }

    [Fact]
    public void PinFailureFailsConnectionAndDoesNotKeepFingerprintInMemory()
    {
        var blocked = Path.Combine(_folder, "dir-instead-of-file");
        Directory.CreateDirectory(blocked);
        RdpKnownHosts.ResetForTests(blocked);

        Assert.Throws<RdpException>(() =>
            RdpCertificateVerifier.Verify("rdp.example.com", 3389, FpA, "CN=rdp", null, null, null));

        Assert.Null(RdpKnownHosts.Get("rdp.example.com", 3389));
    }
}
