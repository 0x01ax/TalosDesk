// 管理员助手只有 Windows 实现(Platform.Windows / Sys\ElevatedNet.cs);Linux 走 pkexec,不编译这组用例。
#if TALOS_WINDOWS
using System.IO;
using System.Text.Json;
using TalosDesk.Sys;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 管理员助手(ElevatedNet)的取信与执行边界。
///
/// 这里不弹 UAC:只验证请求/应答的序列化、命令白名单、失败即停,
/// 以及「helper 分支」能跑通并把结果落到应答文件 —— 真正弹框那一段只能真机点。
/// </summary>
public class ElevatedNetTests
{
    [Fact]
    public void DeniedIsNotFailure()
    {
        var result = CommandResult.Denied();

        Assert.False(result.Ok);
        Assert.True(result.Canceled);
        Assert.Contains("取消", result.Output);
    }

    // 白名单只认裸命令名:带目录或 .exe 的都不放行,免得同名程序借道。
    [Theory]
    [InlineData("cmd")]
    [InlineData("powershell")]
    [InlineData(@"C:\Windows\System32\netsh.exe")]
    public void ExecuteRejectsToolsOutsideWhitelist(string file)
    {
        var result = ElevatedNet.Execute(new[] { new ElevCommand(file, new[] { "help" }) });

        Assert.False(result.Ok);
        Assert.Contains("route 与 netsh", result.Output);
    }

    [Fact]
    public void ExecuteStopsAtFirstFailure()
    {
        var result = ElevatedNet.Execute(new[]
        {
            new ElevCommand("route", new[] { "print", "-4" }),
            new ElevCommand("cmd", new[] { "echo", "hi" }),
        });

        Assert.False(result.Ok);
        Assert.Contains("只执行 route 与 netsh", result.Output);
    }

    [Fact]
    public void ExecuteRunsSystemTool()
    {
        var result = ElevatedNet.Execute(new[] { new ElevCommand("route", new[] { "print", "-4" }) });

        Assert.True(result.Ok, result.Output);
        Assert.False(string.IsNullOrWhiteSpace(result.Output));
    }

    [Fact]
    public void RequestRoundTripsChineseAdapterName()
    {
        var request = new ElevRequest
        {
            Commands = new()
            {
                new ElevCommand("netsh",
                    new[] { "interface", "ipv4", "set", "address", "name=以太网 2", "source=dhcp" }),
            },
        };

        var text = JsonSerializer.Serialize(request);
        var back = JsonSerializer.Deserialize<ElevRequest>(text);

        Assert.NotNull(back);
        var command = Assert.Single(back!.Commands);
        Assert.Equal("netsh", command.File);
        Assert.Equal("name=以太网 2", command.Args[4]);
    }

    [Fact]
    public void HelperRunWritesResponseFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-elev-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var requestPath = Path.Combine(dir, "req.json");
        var responsePath = Path.Combine(dir, "res.json");
        try
        {
            File.WriteAllText(requestPath, JsonSerializer.Serialize(new ElevRequest
            {
                Commands = new() { new ElevCommand("route", new[] { "print", "-4" }) },
            }));

            Assert.True(ElevatedNet.TryRunFromArgs(new[] { ElevatedNet.Switch, requestPath, responsePath }));

            var response = JsonSerializer.Deserialize<ElevResponse>(File.ReadAllText(responsePath));
            Assert.NotNull(response);
            Assert.True(response!.Ok, response.Output);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ArgumentsQuotePathsForExeHost()
    {
        var args = ElevatedNet.BuildArguments(
            @"C:\App\TalosDesk.exe", null, @"C:\T\my req.json", @"C:\T\my res.json");

        Assert.Equal("--elevate-run \"C:\\T\\my req.json\" \"C:\\T\\my res.json\"", args);
    }

    [Fact]
    public void ArgumentsPrefixAssemblyForDotnetHost()
    {
        var args = ElevatedNet.BuildArguments(
            @"C:\Program Files\dotnet\dotnet.exe", @"C:\App\TalosDesk.dll", "a", "b");

        Assert.Equal("\"C:\\App\\TalosDesk.dll\" --elevate-run \"a\" \"b\"", args);
    }

    [Fact]
    public void NonHelperArgsAreLeftAlone()
    {
        Assert.False(ElevatedNet.TryRunFromArgs(Array.Empty<string>()));
        Assert.False(ElevatedNet.TryRunFromArgs(new[] { "--settings" }));
        Assert.False(ElevatedNet.TryRunFromArgs(new[] { ElevatedNet.Switch }));
        Assert.False(ElevatedNet.TryRunFromArgs(new[] { ElevatedNet.Switch, "only-one-path" }));
    }
}
#endif
