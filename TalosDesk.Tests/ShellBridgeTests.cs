using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using TalosDesk.Net;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// shell 命令桥:本机 PowerShell 里装的 telnet 把命令经命名管道送回主窗口。
/// 解析是纯函数单独钉;管道走真实回环(独立管道名,不跟正在运行的应用抢);
/// 启动脚本要带 BOM —— Windows PowerShell 5.1 无 BOM 按 ANSI 读,中文会乱码。
/// </summary>
public class ShellBridgeTests
{
    [Theory]
    [InlineData("telnet 10.0.0.1", "10.0.0.1", 23)]
    [InlineData("telnet 10.0.0.1 2323", "10.0.0.1", 2323)]
    [InlineData("telnet 10.0.0.1:2323", "10.0.0.1", 2323)]
    [InlineData("  telnet   host   23  ", "host", 23)]
    public void ParsesTelnetForms(string line, string host, int port)
    {
        Assert.True(ShellBridge.TryParseTelnet(line, out var h, out var p));
        Assert.Equal(host, h);
        Assert.Equal(port, p);
    }

    [Theory]
    [InlineData("telnet")]
    [InlineData("ssh host")]
    [InlineData("telnet host 0")]
    [InlineData("telnet host 70000")]
    [InlineData("telnet host abc")]
    [InlineData("telnet :23")]
    public void RejectsBadCommands(string line) =>
        Assert.False(ShellBridge.TryParseTelnet(line, out _, out _));

    [Fact]
    public void PipeRoundTripDeliversCommandAndAck()
    {
        var name = "TalosDesk.Tests." + Guid.NewGuid().ToString("N");
        string? received = null;
        using var bridge = new ShellBridge(line => { received = line; return "ok"; }, name);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None,
            System.Security.Principal.TokenImpersonationLevel.Anonymous, HandleInheritability.None);
        client.Connect(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);

        // 整行一次写,跟 shell 启动脚本同一个姿势。
        var bytes = Encoding.UTF8.GetBytes("telnet 127.0.0.1 2323\n");
        client.Write(bytes, 0, bytes.Length);
        client.Flush();

        Assert.Equal("ok", reader.ReadLine());
        Assert.Equal("telnet 127.0.0.1 2323", received);
    }

    [Fact]
    public void HandlerThrowingBecomesErrAck()
    {
        var name = "TalosDesk.Tests." + Guid.NewGuid().ToString("N");
        using var bridge = new ShellBridge(_ => throw new InvalidOperationException("boom"), name);

        using var client = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.None,
            System.Security.Principal.TokenImpersonationLevel.Anonymous, HandleInheritability.None);
        client.Connect(3000);
        using var reader = new StreamReader(client, Encoding.UTF8);

        var bytes = Encoding.UTF8.GetBytes("telnet h\n");
        client.Write(bytes, 0, bytes.Length);
        client.Flush();

        Assert.Equal("err boom", reader.ReadLine());
    }

    [Fact]
    public async Task ImmediateConcurrentDisposeDoesNotLeakPipeOrHangServe()
    {
        for (var i = 0; i < 12; i++)
        {
            var name = "TalosDesk.Tests." + Guid.NewGuid().ToString("N");
            var bridge = new ShellBridge(_ => "ok", name);

            // 构造后管道可能尚未建成就并发 Dispose：既不抛异常也不能泄漏管道名或卡死服务线程。
            var disposers = Enumerable.Range(0, 4).Select(_ => Task.Run(() => bridge.Dispose())).ToArray();
            await Task.WhenAll(disposers).WaitAsync(TimeSpan.FromSeconds(6));
            Assert.True(bridge.ServeThread.Join(TimeSpan.FromSeconds(2)), "服务线程未退出");
            bridge.Dispose(); // 重复释放幂等

            // 同一管道名立刻复用并跑通一次真实往返，验证旧句柄已彻底关闭。
            using var second = new ShellBridge(_ => "ok", name);
            using var client = CreateClient(name);
            client.Connect(2000);
            using var cts = new CancellationTokenSource(2000);
            var payload = Encoding.UTF8.GetBytes("telnet 127.0.0.1\n");
            await client.WriteAsync(payload, cts.Token);
            await client.FlushAsync(cts.Token);
            using var reader = new StreamReader(client, Encoding.UTF8, false, 1024, leaveOpen: true);
            Assert.Equal("ok", await reader.ReadLineAsync(cts.Token));
        }
    }

    [Fact]
    public async Task DisposeDuringInFlightRequestRacesDisconnectWithoutCrashing()
    {
        for (var i = 0; i < 10; i++)
        {
            var name = "TalosDesk.Tests." + Guid.NewGuid().ToString("N");
            using var entered = new ManualResetEventSlim(false);
            using var release = new ManualResetEventSlim(false);
            var bridge = new ShellBridge(_ =>
            {
                entered.Set();
                release.Wait(TimeSpan.FromMilliseconds(200));
                return "ok";
            }, name);

            // 并发客户端猛发连接与读写，覆盖 Serve 在 Read/Write/Disconnect 中被 Dispose 的各个窗口。
            using var stopClients = new CancellationTokenSource();
            var clients = Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                while (!stopClients.IsCancellationRequested)
                {
                    try
                    {
                        using var client = CreateClient(name);
                        client.Connect(200);
                        var payload = Encoding.UTF8.GetBytes("telnet 127.0.0.1\n");
                        client.Write(payload, 0, payload.Length);
                        client.Flush();
                        using var reader = new StreamReader(client, Encoding.UTF8);
                        using var readCts = new CancellationTokenSource(500);
                        await reader.ReadLineAsync(readCts.Token);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException
                                               or OperationCanceledException or TimeoutException)
                    {
                        // 桥被释放时客户端撞断管/超时是预期现象。
                    }
                }
            })).ToArray();

            Assert.True(entered.Wait(TimeSpan.FromSeconds(3)), "服务未进入回调");
            var disposers = Enumerable.Range(0, 3).Select(_ => Task.Run(() => bridge.Dispose())).ToArray();
            await Task.Delay(10);
            release.Set();
            await Task.WhenAll(disposers).WaitAsync(TimeSpan.FromSeconds(4));
            stopClients.Cancel();
            await Task.WhenAll(clients).WaitAsync(TimeSpan.FromSeconds(5));

            Assert.False(bridge.ServeThread.IsAlive, "Dispose 返回后服务线程仍在运行");
        }
    }

    private static NamedPipeClientStream CreateClient(string name) =>
        new(".", name, PipeDirection.InOut, PipeOptions.None,
            System.Security.Principal.TokenImpersonationLevel.Anonymous, HandleInheritability.None);

#if TALOS_WINDOWS
    [Fact]
    public void ProfileIsWrittenWithBomAndTelnetFunction()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talos-shell-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "shell-profile.ps1");
        try
        {
            ShellBridge.EnsureProfile(path);

            var bytes = File.ReadAllBytes(path);
            Assert.Equal(0xEF, bytes[0]);
            Assert.Equal(0xBB, bytes[1]);
            Assert.Equal(0xBF, bytes[2]);

            var text = File.ReadAllText(path);
            Assert.Contains("function telnet", text);
            Assert.Contains(ShellBridge.PipeName, text);
            // 彩色提示符:颜色靠 Write-Host 输出,不塞进返回值。
            Assert.Contains("function global:prompt", text);
            Assert.Contains("-ForegroundColor Cyan", text);
            Assert.Contains("-ForegroundColor Blue", text);
        }
        finally
        {
            TempClean.Delete(dir);
        }
    }

    /// <summary>
    /// 提示符两件事得同时成立:脚本能被 PowerShell 解析并定义 prompt;
    /// 把 prompt 的返回值拿来用只有一个空格 —— 颜色和光标位置在这里分家。
    /// 真跑一个 powershell.exe,不靠猜。
    /// </summary>
    [Fact]
    public void ProfilePromptPaintsButReturnsJustOneSpace()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talos-shell-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "shell-profile.ps1");
        try
        {
            ShellBridge.EnsureProfile(path);

            var psi = new ProcessStartInfo("powershell.exe")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-Command");
            psi.ArgumentList.Add(
                "$err=$null; "
                + "[void][System.Management.Automation.Language.Parser]::ParseFile('" + path + "',[ref]$null,[ref]$err); "
                + "if ($err) { 'PARSE:' + $err[0].Message; exit 2 }; "
                + ". '" + path + "'; $p = prompt; 'RET=[' + $p + ']'");

            using var proc = Process.Start(psi)!;
            var stdout = proc.StandardOutput.ReadToEnd();
            var stderr = proc.StandardError.ReadToEnd();
            proc.WaitForExit(20000);

            Assert.True(proc.HasExited, "powershell 没在 20 秒内退出");
            Assert.Equal(0, proc.ExitCode);
            Assert.Contains("RET=[ ]", stdout);
            Assert.Equal("", stderr.Trim());
        }
        finally
        {
            TempClean.Delete(dir);
        }
    }
#endif
}