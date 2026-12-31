#if TALOS_WINDOWS
using TalosDesk.Platform;
using TalosDesk.PlatformSupport;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 远协助脱离 RDP 服务端前提的回归测试：
/// 1. Win10 家庭版本地控制台会话优先，不落入断开会话分支、不依赖 tscon；
/// 2. RDP 断开切回控制台后，物理控制台会话优先于其它活动会话；
/// 3. 系统服务安装时继承界面用户的身份与长期验证码（不覆盖服务已有设置），且只在手动开启协助时才允许弹 UAC 安装。
/// </summary>
[Collection("Windows recovery")]
public sealed class TalosServiceLifecycleTests
{
    [Fact]
    public void SelectTarget_PrefersLoggedOnPhysicalConsoleOverLowerActiveSession()
    {
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (1, 1, "Services"),
            (2, 0, "RdpUser"),
            (5, 0, "ConsoleUser"),
            (8, 4, "OtherUser"),
        };

        var target = TalosSessionManager.SelectTarget(sessions, consoleSessionId: 5);
        Assert.NotNull(target);
        Assert.Equal(5, target.Value.SessionId);
        Assert.Equal("ConsoleUser", target.Value.UserName);
        Assert.Equal(TalosSessionManager.WtsActive, target.Value.State);
    }

    [Fact]
    public void SelectTarget_ConsoleWithoutUserFallsBackToLowestActiveThenDisconnected()
    {
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (2, 0, "ActiveUser"),
            (5, 0, null), // 物理控制台停在登录界面
            (6, 4, "DisconnectedUser"),
        };

        var active = TalosSessionManager.SelectTarget(sessions, consoleSessionId: 5);
        Assert.NotNull(active);
        Assert.Equal(2, active.Value.SessionId);

        var noActive = sessions.Where(s => s.State != TalosSessionManager.WtsActive).ToArray();
        var disconnected = TalosSessionManager.SelectTarget(noActive, consoleSessionId: 5);
        Assert.NotNull(disconnected);
        Assert.Equal(6, disconnected.Value.SessionId);
        Assert.Equal(TalosSessionManager.WtsDisconnected, disconnected.Value.State);
    }

    [Fact]
    public void SelectTarget_Win10HomeSingleLocalConsoleStaysActiveWithoutRdpOrTscon()
    {
        // 家庭版典型形态：只有本地控制台会话 1（Active 已登录），没有 3389/RDP 会话，也没有控制台会话号的额外活动会话。
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (0, 0, "SYSTEM"),
            (1, 0, "HomeUser"),
        };

        var target = TalosSessionManager.SelectTarget(sessions, consoleSessionId: 1);
        Assert.NotNull(target);
        Assert.Equal(1, target.Value.SessionId);
        Assert.Equal("HomeUser", target.Value.UserName);
        Assert.NotEqual(TalosSessionManager.WtsDisconnected, target.Value.State);
    }

    [Fact]
    public void MigrateUserFiles_ReencryptsForMachineScopeAndNeverOverwritesExistingServiceFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "talos-migrate-" + Guid.NewGuid().ToString("N"));
        var srcDir = Path.Combine(root, "user");
        var dstDir = Path.Combine(root, "service");
        try
        {
            Directory.CreateDirectory(srcDir);
            Directory.CreateDirectory(dstDir);
            var userSecrets = new PrefixSecrets("USER");
            var machineSecrets = new PrefixSecrets("MACHINE");
            File.WriteAllText(Path.Combine(srcDir, "taloslink-identity.dat"), userSecrets.Protect("PFX-BASE64"));
            File.WriteAllText(Path.Combine(srcDir, "taloslink-verify.dat"), userSecrets.Protect("L\nK7M2PQ"));
            File.WriteAllText(Path.Combine(dstDir, "taloslink-identity.dat"), machineSecrets.Protect("EXISTING-SERVICE-IDENTITY"));
            File.WriteAllText(Path.Combine(srcDir, "bad.dat"), "not-valid-cipher");

            var migrated = TalosServiceHost.MigrateUserFiles(srcDir, dstDir, userSecrets, machineSecrets,
                ["taloslink-identity.dat", "taloslink-verify.dat", "missing.dat", "bad.dat"]);

            Assert.Equal(1, migrated);
            Assert.Equal("EXISTING-SERVICE-IDENTITY",
                machineSecrets.Unprotect(File.ReadAllText(Path.Combine(dstDir, "taloslink-identity.dat"))));
            Assert.Equal("L\nK7M2PQ",
                machineSecrets.Unprotect(File.ReadAllText(Path.Combine(dstDir, "taloslink-verify.dat"))));
            Assert.False(File.Exists(Path.Combine(dstDir, "missing.dat")));
            Assert.False(File.Exists(Path.Combine(dstDir, "bad.dat")));
            Assert.False(File.Exists(Path.Combine(dstDir, "bad.dat.tmp")));
            // 迁移不删除用户原文件，回退进程内共享时仍可用。
            Assert.True(File.Exists(Path.Combine(srcDir, "taloslink-verify.dat")));
        }
        finally { try { Directory.Delete(root, true); } catch (IOException) { } }
    }

    [Fact]
    public void IsTalosDeskProcessPath_RejectsTestHostsAndAcceptsInstalledBinary()
    {
        Assert.True(TalosServiceHost.IsTalosDeskProcessPath(@"C:\Users\A\AppData\Local\Programs\TalosDesk\TalosDesk.Avalonia.exe"));
        Assert.False(TalosServiceHost.IsTalosDeskProcessPath(@"C:\Program Files\dotnet\dotnet.exe"));
        Assert.False(TalosServiceHost.IsTalosDeskProcessPath(null));
        Assert.False(TalosServiceHost.IsTalosDeskProcessPath(""));
    }

    [Fact]
    public void ShouldOfferServiceInstall_OnlyOnManualToggleWhenServiceNotRunning()
    {
        Assert.True(TalosServiceHost.ShouldOfferServiceInstall(userToggledShare: true, serviceRunning: false));
        Assert.False(TalosServiceHost.ShouldOfferServiceInstall(userToggledShare: false, serviceRunning: false));
        Assert.False(TalosServiceHost.ShouldOfferServiceInstall(userToggledShare: true, serviceRunning: true));
    }

    private sealed class PrefixSecrets(string prefix) : ISecretProtector
    {
        public string Protect(string plaintext) => prefix + ":" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(plaintext));
        public string Unprotect(string cipher)
        {
            var expected = prefix + ":";
            if (!cipher.StartsWith(expected, StringComparison.Ordinal)) throw new System.Security.Cryptography.CryptographicException("scope mismatch");
            return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(cipher[expected.Length..]));
        }
    }
}
#endif
