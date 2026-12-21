using System.Reflection;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 版本号取值的回归:必须来自程序集 informational version(跨平台可读)。
/// 不能按 exe 读 FileVersionInfo —— Linux 单文件外壳是原生 ELF,没有 PE 版本资源,
/// 只有 Windows 读得到,Linux 上会落到 dev。
/// </summary>
public class AppInfoTests
{
    [Fact]
    public void VersionComesFromAssemblyInformationalVersion()
    {
        var info = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;

        Assert.False(string.IsNullOrWhiteSpace(info));
        Assert.Equal(info!.Split('+')[0].Trim(), AppInfo.Version);
    }

    [Fact]
    public void VersionHasNoCommitSuffixOrDevFallback()
    {
        Assert.DoesNotContain("+", AppInfo.Version);
        Assert.NotEqual("dev", AppInfo.Version);
    }

    [Fact]
    public void RuntimeAndPlatformAreFilled()
    {
        Assert.Contains(".NET", AppInfo.Runtime);
        Assert.True(AppInfo.Platform.StartsWith("Windows ", StringComparison.Ordinal)
            || AppInfo.Platform.StartsWith("Linux ", StringComparison.Ordinal));
    }
}
