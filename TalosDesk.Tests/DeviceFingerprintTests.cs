using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 设备识别:只认站得住脚的线索,认不出来就别猜。
///
/// 这些用例盯的是两件事:
/// 一、常见厂商/发行版的横幅要认得出来(认不出等于白做);
/// 二、认不出来时不许硬凑(猜错的代价比不猜大得多)。
/// </summary>
public class DeviceFingerprintTests
{
    // ---- SSH 版本串 ----

    [Theory]
    [InlineData("SSH-2.0-Cisco-1.25", DeviceKind.Network, "Cisco")]
    [InlineData("SSH-2.0-ROSSSH", DeviceKind.Network, "Cisco")]
    [InlineData("SSH-2.0-OpenSSH_for_Windows_8.1", DeviceKind.Windows, "Windows")]
    public void ServerVersionIdentifiesVendor(string banner, DeviceKind kind, string hint)
    {
        var guess = DeviceFingerprint.FromServerVersion(banner);

        Assert.Equal(kind, guess.Kind);
        Assert.Contains(hint, guess.Hint, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void PlainOpenSshVersionSaysNothing()
    {
        // 只有 "OpenSSH_8.9" 是判断不出操作系统的 —— 不许瞎归。
        var guess = DeviceFingerprint.FromServerVersion("SSH-2.0-OpenSSH_8.9");

        Assert.True(guess.IsEmpty);
    }

    // ---- 登录横幅 ----

    [Fact]
    public void CiscoBannerCarriesTheModel()
    {
        const string banner =
            "Cisco IOS Software, C2960X Software (C2960X-UNIVERSALK9-M), Version 15.2(7)E7, RELEASE SOFTWARE (fc3)";

        var guess = DeviceFingerprint.FromText(banner);

        Assert.Equal(DeviceKind.Network, guess.Kind);
        Assert.StartsWith("Cisco IOS", guess.Hint);
        Assert.Contains("C2960X", guess.Hint);
    }

    [Fact]
    public void HuaweiVrpBannerCarriesTheModel()
    {
        const string banner =
            "Huawei Versatile Routing Platform Software\n" +
            "VRP (R) software, Version 5.170 (S5720 V200R019C10SPC500)\n" +
            "Copyright (C) 2000-2019 HUAWEI TECH CO., LTD";

        var guess = DeviceFingerprint.FromText(banner);

        Assert.Equal(DeviceKind.Network, guess.Kind);
        Assert.Equal("Huawei VRP S5720", guess.Hint);
    }

    [Fact]
    public void H3cComwareIsRecognized()
    {
        var guess = DeviceFingerprint.FromText("H3C Comware Software, Version 7.1.070, Release 3506P02");

        Assert.Equal(DeviceKind.Network, guess.Kind);
        Assert.StartsWith("H3C Comware", guess.Hint);
    }

    [Fact]
    public void UbuntuMotdBringsTheVersion()
    {
        const string banner = "Welcome to Ubuntu 22.04.4 LTS (GNU/Linux 5.15.0-105-generic x86_64)";

        var guess = DeviceFingerprint.FromText(banner);

        Assert.Equal(DeviceKind.Server, guess.Kind);
        Assert.Equal("Ubuntu 22.04.4 LTS", guess.Hint);
    }

    [Fact]
    public void WindowsShellBannerIsRecognized()
    {
        var guess = DeviceFingerprint.FromText("Microsoft Windows [Version 10.0.20348.2527]\r\n(c) Microsoft Corporation.");

        Assert.Equal(DeviceKind.Windows, guess.Kind);
        Assert.Contains("10.0.20348", guess.Hint);
    }

    [Fact]
    public void WindowsPowerShellPromptIsRecognized()
    {
        Assert.Equal(DeviceKind.Windows, DeviceFingerprint.FromText("PS C:\\Users\\Administrator>").Kind);
    }

    // ---- exec 探测 ----

    [Fact]
    public void ProbeReadsPrettyName()
    {
        const string output =
            "@OS\n" +
            "NAME=\"Ubuntu\"\n" +
            "VERSION=\"24.04.1 LTS (Noble Numbat)\"\n" +
            "PRETTY_NAME=\"Ubuntu 24.04.1 LTS\"\n" +
            "@KERNEL\n" +
            "Linux 6.8.0-45-generic\n" +
            "@END\n";

        var guess = DeviceFingerprint.FromProbe(output);

        Assert.Equal(DeviceKind.Server, guess.Kind);
        Assert.Equal("Ubuntu 24.04.1 LTS", guess.Hint);
    }

    [Fact]
    public void ProbeFallsBackToKernelForUnknownDistro()
    {
        const string output = "@OS\nNAME=\"SomeVendorOS\"\n@KERNEL\nLinux 5.10.0-28-amd64\n@END\n";

        var guess = DeviceFingerprint.FromProbe(output);

        Assert.Equal(DeviceKind.Server, guess.Kind);
        Assert.Contains("Linux", guess.Hint);
    }

    [Fact]
    public void ProbeOnNetworkGearSaysNothing()
    {
        // 网络设备不接受 exec:命令回显原样回来,里面没有一个能当结论的字。
        Assert.True(DeviceFingerprint.FromProbe("").IsEmpty);
        Assert.True(DeviceFingerprint.FromProbe("@OS\n@KERNEL\n@END\n").IsEmpty);
    }

    [Fact]
    public void ProbeRecognizesOpenWrtAsNetworkDevice()
    {
        const string output = "@OS\nPRETTY_NAME=\"OpenWrt 23.05.3\"\n@KERNEL\nLinux 5.15.134\n@END\n";

        var guess = DeviceFingerprint.FromProbe(output);

        Assert.Equal(DeviceKind.Network, guess.Kind);
    }

    // ---- 归组 ----

    [Fact]
    public void EmptyGroupIsAdoptedByDetector()
    {
        var device = new DeviceRecord { Host = "10.0.0.9", Group = "" };

        var changed = DeviceFingerprint.Apply(device, new DeviceGuess(DeviceKind.Network, "Cisco IOS"));

        Assert.True(changed);
        Assert.Equal("网络设备", device.Group);
        Assert.True(device.GroupAuto);
    }

    [Fact]
    public void UserOwnedGroupIsNeverTouched()
    {
        var device = new DeviceRecord { Host = "10.0.0.9", Group = "机房 A" };

        var changed = DeviceFingerprint.Apply(device, new DeviceGuess(DeviceKind.Network, "Cisco IOS"));

        // 类型照样记下来(浮层里要看),但分组是用户的,一动不动。
        Assert.True(changed);
        Assert.Equal(DeviceKind.Network, device.Kind);
        Assert.Equal("机房 A", device.Group);
        Assert.False(device.GroupAuto);
    }

    [Fact]
    public void AutoGroupCanBeReFiledWhenKindChanges()
    {
        var device = new DeviceRecord { Host = "10.0.0.9", Group = "服务器", GroupAuto = true };

        var changed = DeviceFingerprint.Apply(device, new DeviceGuess(DeviceKind.Network, "Cisco IOS"));

        Assert.True(changed);
        Assert.Equal("网络设备", device.Group);
    }

    [Fact]
    public void ShorterHintDoesNotOverwriteLongerOne()
    {
        var device = new DeviceRecord { Host = "10.0.0.9" };
        DeviceFingerprint.Apply(device, new DeviceGuess(DeviceKind.Server, "Ubuntu 24.04.1 LTS"));

        var changed = DeviceFingerprint.Apply(device, new DeviceGuess(DeviceKind.Server, "Ubuntu"));

        Assert.False(changed);
        Assert.Equal("Ubuntu 24.04.1 LTS", device.KindHint);
    }

    [Fact]
    public void UnknownGuessChangesNothing()
    {
        var device = new DeviceRecord { Host = "10.0.0.9", Group = "" };

        Assert.False(DeviceFingerprint.Apply(device, DeviceGuess.None));
        Assert.Equal("", device.Group);
        Assert.Null(device.KindDetectedAt);
    }

    [Fact]
    public void GroupNamesMatchTheirKinds()
    {
        Assert.Equal("服务器", DeviceFingerprint.GroupName(DeviceKind.Server));
        Assert.Equal("Windows 主机", DeviceFingerprint.GroupName(DeviceKind.Windows));
        Assert.Equal("网络设备", DeviceFingerprint.GroupName(DeviceKind.Network));
        Assert.Equal("", DeviceFingerprint.GroupName(DeviceKind.Unknown));
    }
}
