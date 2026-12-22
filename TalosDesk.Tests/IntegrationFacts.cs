using System.Diagnostics;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using Xunit;
using Xunit.Sdk;

namespace TalosDesk.Tests;

/// <summary>
/// 依赖本机 Python + paramiko 的集成测试。默认缺依赖时显式 Skip;
/// TALOS_REQUIRE_PARAMIKO=1 时缺依赖必须失败,避免 CI 上静默空跑。
/// </summary>
[XunitTestCaseDiscoverer("Xunit.Sdk.FactDiscoverer", "xunit.execution.dotnet")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class ParamikoFactAttribute : FactAttribute
{
    public ParamikoFactAttribute()
    {
        if (!ParamikoIntegration.Available && !ParamikoIntegration.Required)
            Skip = ParamikoIntegration.UnavailableReason;
    }
}

/// <summary>依赖 paramiko 的参数化集成测试;跳过策略与 ParamikoFact 一致。</summary>
[XunitTestCaseDiscoverer("Xunit.Sdk.TheoryDiscoverer", "xunit.execution.dotnet")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class ParamikoTheoryAttribute : TheoryAttribute
{
    public ParamikoTheoryAttribute()
    {
        if (!ParamikoIntegration.Available && !ParamikoIntegration.Required)
            Skip = ParamikoIntegration.UnavailableReason;
    }
}

/// <summary>
/// 真机测试默认关闭。TALOS_REAL_HOST=1 时启用;缺配置不 Skip,由测试明确失败。
/// </summary>
[XunitTestCaseDiscoverer("Xunit.Sdk.FactDiscoverer", "xunit.execution.dotnet")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class RealHostFactAttribute : FactAttribute
{
    public RealHostFactAttribute()
    {
        if (!RealHostIntegration.Enabled)
            Skip = "真机集成测试默认关闭;设置 TALOS_REAL_HOST=1 启用";
    }
}

/// <summary>
/// 依赖平台 H.264 解码后端(Windows Media Foundation / Linux FFmpeg)的测试。
/// 后端不可用时显式 Skip;平台后端注册在 PlatformTestBootstrap 里完成。
/// </summary>
[XunitTestCaseDiscoverer("Xunit.Sdk.FactDiscoverer", "xunit.execution.dotnet")]
[AttributeUsage(AttributeTargets.Method)]
public sealed class H264FactAttribute : FactAttribute
{
    public H264FactAttribute()
    {
        if (PlatformServices.H264 is not { IsAvailable: true })
            Skip = "当前平台 H.264 解码后端不可用(Windows 需要 Media Foundation,Linux 需要 FFmpeg)";
    }
}

internal static class ParamikoIntegration
{
    private static readonly Lazy<(bool Available, string Reason)> Probe = new(Check);

    public static bool Available => Probe.Value.Available;
    public static string UnavailableReason => Probe.Value.Reason;
    public static bool Required => Environment.GetEnvironmentVariable("TALOS_REQUIRE_PARAMIKO") == "1";

    public static void EnsureAvailable()
    {
        if (Available)
            return;
        throw new InvalidOperationException(Required
            ? $"强制 paramiko 集成测试,但依赖不可用:{UnavailableReason}"
            : UnavailableReason);
    }

    private static (bool, string) Check()
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = "python",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            startInfo.ArgumentList.Add("-c");
            startInfo.ArgumentList.Add("import paramiko");
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 python");
            process.WaitForExit(10000);
            return process.HasExited && process.ExitCode == 0
                ? (true, "")
                : (false, "本机 Python 未安装 paramiko");
        }
        catch (Exception ex)
        {
            return (false, $"本机 Python/paramiko 不可用:{ex.Message}");
        }
    }
}

internal static class RealHostIntegration
{
    public static bool Enabled => Environment.GetEnvironmentVariable("TALOS_REAL_HOST") == "1";

    public static string Require(string name)
    {
        var value = Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException($"真机集成测试已启用,但缺少环境变量 {name}");
        return value;
    }

    public static SshOptions CreateSshOptions() => CreateQuickSshOptions();

    public static SshOptions CreateQuickSshOptions()
    {
        var host = Require("TALOS_SFTP_HOST");
        var user = Require("TALOS_SFTP_USER");
        var password = Require("TALOS_SFTP_PASSWORD");
        var fingerprint = Require("TALOS_SFTP_HOST_KEY");
        if (!fingerprint.StartsWith("SHA256:", StringComparison.Ordinal))
            throw new InvalidOperationException("TALOS_SFTP_HOST_KEY 必须是完整的 SHA256:... 主机指纹");

        var port = 22;
        var portText = Environment.GetEnvironmentVariable("TALOS_SFTP_PORT");
        if (!string.IsNullOrWhiteSpace(portText) &&
            (!int.TryParse(portText, out port) || port is < 1 or > 65535))
            throw new InvalidOperationException("TALOS_SFTP_PORT 必须是 1..65535 的整数");

        var keyPath = Environment.GetEnvironmentVariable("TALOS_SFTP_KEY_PATH");
        var keyPassphrase = Environment.GetEnvironmentVariable("TALOS_SFTP_KEY_PASSPHRASE");
        return SshOptions.FromQuick(host, port, user, password) with
        {
            // 真机测试沿用统一自动信任/更新策略;KnownFingerprint 用于审计,严格模式可关闭 AutoAcceptHostKey。
            KnownFingerprint = fingerprint,
            HostKeyAcceptor = null,
            KeyPath = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath,
            KeyPassphrase = keyPassphrase,
        };
    }
}
