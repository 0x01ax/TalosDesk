using System.Reflection;
using Avalonia.Controls;
#if TALOS_WINDOWS
using TalosDesk.PlatformSupport;
#endif
using TalosDesk.Remote;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// RDP 断开后 TalosLink 非提权恢复控制台会话、以及连接状态真实上报的回归测试。
/// 覆盖「状态栏假报已断开」与「非提权 tscon 拒绝访问导致永远 0 帧」两个根因。
/// 会话切回助手位于 Platform.Windows（Linux 不引用），相关用例仅在 TALOS_WINDOWS 下编译。
/// </summary>
[CollectionDefinition("Windows recovery", DisableParallelization = true)]
public sealed class WindowsRecoveryCollection;

[Collection("Windows recovery")]
public class TalosSessionReattachTests
{
#if TALOS_WINDOWS
    [Fact]
    public async Task RecoveryScriptParsesAndItsNativeApiDeclarationsCompileWithoutRunningRecovery()
    {
        var args = TalosRecoveryTask.Arguments("S-1-5-21-100-200-300-500");
        var script = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(args.Split(' ')[^1]));
        // 仅解析脚本并编译 Add-Type 声明，绝不调用 Targets、tscon 或注册任务。
        var validation = """
            Write-Output 'validation process started'
            $source = [Console]::In.ReadToEnd()
            Write-Output 'script received'
            $tokens = $null; $errors = $null
            $null = [System.Management.Automation.Language.Parser]::ParseInput($source, [ref]$tokens, [ref]$errors)
            if ($errors.Count -gt 0) { $errors | Out-String | Write-Output; exit 2 }
            $match = [regex]::Match($source, "(?s)@'\r?\n(.*?)\r?\n'@")
            if (-not $match.Success) { exit 3 }
            Write-Output 'compiling native declarations'
            Add-Type -TypeDefinition $match.Groups[1].Value -ErrorAction Stop
            Write-Output 'validation complete'
            """;
        var psi = new System.Diagnostics.ProcessStartInfo(TalosRecoveryTask.Command)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        psi.ArgumentList.Add("-NoProfile"); psi.ArgumentList.Add("-NonInteractive"); psi.ArgumentList.Add("-EncodedCommand");
        psi.ArgumentList.Add(Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(validation)));
        using var process = System.Diagnostics.Process.Start(psi)!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        // 外部 Windows PowerShell/编译器冷启动与本程序集其余测试隔离，保留有界超时和阶段输出。
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new Xunit.Sdk.XunitException("Recovery validation timed out.\n" + (await output) + (await error));
        }
        Assert.True(process.ExitCode == 0, (await output) + (await error));
    }

    [Fact]
    public void SelectDisconnectedSessions_OnlyMatchesOwnDisconnectedNonZeroSessions()
    {
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (0, 4, null),                 // 服务会话，绝不碰
            (1, 0, "Administrator"),      // 活跃控制台，不能打断
            (2, 4, "OtherUser"),          // 其他用户的断开会话，不碰
            (3, 4, "Administrator"),      // 目标：当前用户的断开 RDP 会话
            (4, 1, "Administrator"),      // 非断开状态（WTSDisconnected=4 以外）不碰
            (5, 4, null),                 // 无用户名的系统会话不碰
            (6, 4, "administrator"),      // 用户名大小写不敏感
        };

        var picked = TalosSessionReattach.SelectDisconnectedSessions(sessions, "Administrator");
        Assert.Equal([3, 6], picked);
    }

    [Fact]
    public void EnumerateSessions_DecodesUserNameWithCorrectCharSet()
    {
        var sessions = TalosSessionReattach.EnumerateSessions();
        Assert.NotEmpty(sessions);
        var currentId = System.Diagnostics.Process.GetCurrentProcess().SessionId;
        var mine = sessions.FirstOrDefault(s => s.SessionId == currentId);
        Assert.Equal(currentId, mine.SessionId);
        if (!string.IsNullOrEmpty(mine.UserName) && Environment.UserName.All(c => c < 128))
        {
            // 若错绑 ANSI 版再用 UTF-16 读，英文用户名会变成 CJK 乱码
            Assert.DoesNotContain(mine.UserName, ch => ch >= '\u4e00' && ch <= '\u9fff');
        }
    }

    [Theory]
    [InlineData("26004NK1\\Administrator", "", "Administrator")]
    [InlineData("26004NK1\\Administrator", "WrongName", "Administrator")]
    [InlineData(null, "Administrator", "Administrator")]
    [InlineData("", "", "")]
    public void ResolveAccountName_PrefersIdentityOverEnvironmentVariable(string? identityName, string? envName, string expected)
    {
        Assert.Equal(expected, TalosSessionReattach.ResolveAccountName(identityName, envName));
    }

    [Fact]
    public void BuildTaskXmlUsesSystemExecutableAndValidatesItsCompleteDefinition()
    {
        var xml = TalosSessionReattach.BuildTaskXml(@"C:\Apps\A&B\TalosDesk.Avalonia.exe", "S-1-5-21-100-200-300-500");
        var doc = System.Xml.Linq.XDocument.Parse(xml);
        System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

        Assert.NotNull(doc.Root!.Element(ns + "Triggers"));
        Assert.Empty(doc.Root.Element(ns + "Triggers")!.Elements());
        var principal = doc.Root.Element(ns + "Principals")!.Element(ns + "Principal")!;
        Assert.Equal("S-1-5-21-100-200-300-500", principal.Element(ns + "UserId")!.Value);
        Assert.Equal("S4U", principal.Element(ns + "LogonType")!.Value);
        Assert.Equal("HighestAvailable", principal.Element(ns + "RunLevel")!.Value);

        var settings = doc.Root.Element(ns + "Settings")!;
        Assert.Equal("false", settings.Element(ns + "DisallowStartIfOnBatteries")!.Value);
        Assert.Equal("false", settings.Element(ns + "StopIfGoingOnBatteries")!.Value);

        var exec = doc.Root.Element(ns + "Actions")!.Element(ns + "Exec")!;
        Assert.Equal(TalosRecoveryTask.Command, exec.Element(ns + "Command")!.Value);
        Assert.Equal(TalosRecoveryTask.Arguments("S-1-5-21-100-200-300-500"), exec.Element(ns + "Arguments")!.Value);
        Assert.True(TalosRecoveryTask.Matches(xml, "S-1-5-21-100-200-300-500"));
        Assert.False(TalosRecoveryTask.Matches(xml, "S-1-5-21-100-200-300-501"));
        settings.Element(ns + "Enabled")!.Value = "false";
        Assert.False(TalosRecoveryTask.Matches(doc.ToString(), "S-1-5-21-100-200-300-500"));
        settings.Element(ns + "Enabled")!.Value = "true";
        exec.Element(ns + "Command")!.Value = @"C:\Apps\TalosDesk.Avalonia.exe";
        Assert.False(TalosRecoveryTask.Matches(doc.ToString(), "S-1-5-21-100-200-300-500"));
        Assert.Equal(xml, TalosSessionReattach.BuildTaskXml(@"D:\NewVersion\TalosDesk.exe", "S-1-5-21-100-200-300-500"));
    }

    [Fact]
    public void SelectTarget_PrefersLowestActiveSessionThenDisconnectedAndIgnoresNonInteractiveSessions()
    {
        var sessions = new (int SessionId, int State, string? UserName)[]
        {
            (0, 0, "SYSTEM"),            // 服务会话不碰
            (1, 1, "Administrator"),     // 非活动/断开状态不选
            (2, 0, "Administrator"),     // 最小号活动会话优先
            (3, 0, "OtherUser"),         // 其他用户活动会话不优先
            (4, 4, "Administrator"),     // 无活动会话时的次选：最小号断开会话
            (5, 4, null),                // 无用户名的系统会话不选
            (6, 4, "Administrator"),
        };

        var active = TalosSessionManager.SelectTarget(sessions);
        Assert.NotNull(active);
        Assert.Equal(2, active.Value.SessionId);
        Assert.Equal("Administrator", active.Value.UserName);
        Assert.Equal(0, active.Value.State);

        var disconnected = TalosSessionManager.SelectTarget(sessions.Where(s => s.State != TalosSessionManager.WtsActive));
        Assert.NotNull(disconnected);
        Assert.Equal(4, disconnected.Value.SessionId);
        Assert.Equal("Administrator", disconnected.Value.UserName);
        Assert.Equal(4, disconnected.Value.State);

        Assert.Null(TalosSessionManager.SelectTarget([(0, 0, "SYSTEM"), (1, 1, "Administrator"), (5, 4, null)]));
    }

    [Fact]
    public void SettleMsFor_UsesShortWaitOnlyForRemoteDisconnectSoRdpTakeoverStillHasTimeToConnect()
    {
        Assert.Equal(TalosSessionManager.RemoteDisconnectSettleMs, TalosSessionManager.SettleMsFor(TalosSessionManager.WtsRemoteDisconnect));
        Assert.Equal(TalosSessionManager.ConsoleDisconnectSettleMs, TalosSessionManager.SettleMsFor(TalosSessionManager.WtsConsoleDisconnect));
        Assert.True(TalosSessionManager.RemoteDisconnectSettleMs < TalosSessionManager.ConsoleDisconnectSettleMs);
    }
#endif

    [Fact]
    public void AttachSession_NotifiesStatusAndStopsShowingStaleConnectingOrDisconnectedState()
    {
        AvaloniaUi.Run(() =>
        {
            var session = new AliveSession();
            using var pane = new RemotePane("TalosLink", "192.168.176.59:36971", (_, _) => session) { Protocol = "taloslink" };
            var statusEvents = 0;
            pane.StatusChanged += _ => statusEvents++;

            var attach = typeof(RemotePane).GetMethod("AttachSession", BindingFlags.Instance | BindingFlags.NonPublic)!;
            attach.Invoke(pane, [session, null, 0]);

            Assert.True(pane.IsAlive);
            Assert.Equal(1, statusEvents);
            var statusBox = (TextBox)typeof(RemotePane).GetField("_status", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(pane)!;
            Assert.Equal(Loc.T("已连接，等待远端画面…"), statusBox.Text);
        });
    }

    private sealed class AliveSession : IRemoteSession
    {
        public event Action<RemoteFrame>? Frame { add { } remove { } }
        public event Action<string>? Status { add { } remove { } }
        public event Action<int>? Closed { add { } remove { } }
        public bool IsAlive => true;
        public int Width => 1024;
        public int Height => 768;
        public void Dispose() { }
        public void RequestFullUpdate() { }
        public void Resize(int width, int height) { }
        public void SendKey(bool down, int keysym) { }
        public void SendPointer(int x, int y, int buttons) { }
        public void SendWheel(int x, int y, int buttons, int delta) { }
    }
}
