using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// RDP 正常关窗后会话进入「已断开」(WTSDisconnected=4)，输入桌面切到 Winlogon，非提权的 TalosDesk 捕不到画面。
/// 系统自带的 tscon 可把断开会话切回物理控制台，但非提权调用必报错误 5，而捕获过程中绝不能弹 UAC（安全桌面远端点不到）。
/// 恢复逻辑保存在 S4U 任务定义中，由系统目录的 PowerShell 执行，不加载便携版程序或其依赖。
/// 授权一次（本地用户主动开启协助时一次 UAC，或进程本就提权时静默注册）后，非提权进程只需 schtasks /Run 即可恢复桌面。
/// 任务按用户 SID 命名并验证完整定义，只恢复所属 SID 的已断开会话。
/// </summary>
internal static class TalosSessionReattach
{
    internal static string TaskName => "TalosDeskReattach-" + WindowsIdentity.GetCurrent().User!.Value;
    internal const string Switch = "--talos-reattach";
    internal const string RegisterSwitch = "--talos-register-reattach";
    private const int WTSDisconnected = 4; // 与 WindowsTalosDesktop 一致，实测 WTSConnectState infoClass=8

    private static int _elevatedTaskEnsured;
    private static long _lastRunTick = -60_000;

    /// <summary>Program.Main 最前面拦截：命中助手参数则执行并返回进程退出码，否则返回 null 继续正常启动。</summary>
    public static int? HandleArgs(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 1) return null;
        if (args[0] == Switch) return RunElevatedReattach();
        if (args[0] == RegisterSwitch) return RunElevatedRegister();
        return null;
    }

    /// <summary>纯决策函数：只挑当前用户自己的非 0 且处于已断开状态的会话，活跃会话、锁屏会话与其他用户会话一律排除。</summary>
    internal static IReadOnlyList<int> SelectDisconnectedSessions(IEnumerable<(int SessionId, int State, string? UserName)> sessions, string currentUser)
    {
        var result = new List<int>();
        foreach (var (id, state, user) in sessions)
        {
            if (id <= 0 || state != WTSDisconnected) continue;
            if (string.IsNullOrEmpty(user) || !string.Equals(user, currentUser, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(id);
        }
        return result;
    }

    internal static string BuildTaskXml(string exePath, string userSid)
    {
        if (string.IsNullOrWhiteSpace(exePath)) throw new ArgumentException("exePath 不能为空", nameof(exePath));
        if (!IsValidSid(userSid)) throw new ArgumentException("用户 SID 格式不合法", nameof(userSid));
        var cmd = System.Security.SecurityElement.Escape(TalosRecoveryTask.Command) ?? "";
        var arguments = System.Security.SecurityElement.Escape(TalosRecoveryTask.Arguments(userSid)) ?? "";
        var workingDirectory = System.Security.SecurityElement.Escape(Environment.GetFolderPath(Environment.SpecialFolder.System)) ?? "";
        var sid = System.Security.SecurityElement.Escape(userSid) ?? "";
        return $"""
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <RegistrationInfo>
                <Description>TalosDesk session reattach helper</Description>
              </RegistrationInfo>
              <Triggers />
              <Principals>
                <Principal id="Author">
                  <UserId>{sid}</UserId>
                  <LogonType>S4U</LogonType>
                  <RunLevel>HighestAvailable</RunLevel>
                </Principal>
              </Principals>
              <Settings>
                <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
                <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
                <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
                <AllowHardTerminate>true</AllowHardTerminate>
                <StartWhenAvailable>false</StartWhenAvailable>
                <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
                <IdleSettings>
                  <Duration>PT10M</Duration>
                  <WaitTimeout>PT1H</WaitTimeout>
                  <StopOnIdleEnd>true</StopOnIdleEnd>
                  <RestartOnIdle>false</RestartOnIdle>
                </IdleSettings>
                <AllowStartOnDemand>true</AllowStartOnDemand>
                <Enabled>true</Enabled>
                <Hidden>false</Hidden>
                <RunOnlyIfIdle>false</RunOnlyIfIdle>
                <WakeToRun>false</WakeToRun>
                <ExecutionTimeLimit>PT1M</ExecutionTimeLimit>
                <Priority>7</Priority>
              </Settings>
              <Actions Context="Author">
                <Exec>
                  <Command>{cmd}</Command>
                  <Arguments>{arguments}</Arguments>
                  <WorkingDirectory>{workingDirectory}</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;
    }

    private static bool IsValidSid(string? sid)
    {
        if (string.IsNullOrEmpty(sid) || !sid.StartsWith("S-1-", StringComparison.Ordinal)) return false;
        for (var i = 4; i < sid.Length; i++) if (!char.IsAsciiDigit(sid[i]) && sid[i] != '-') return false;
        return true;
    }

    /// <summary>非提权捕获线程调用：请求已注册的预授权任务切回控制台。15s 限频由调用方负责，这里再兜一道防并发重入。</summary>
    internal static bool TryRunScheduledReattach()
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastRunTick) < 10_000) return false;
        Interlocked.Exchange(ref _lastRunTick, now);
        var exit = RunProcess(QuietStartInfo(SchtasksPath(), $"/Run /TN \"{TaskName}\""), 8000);
        return exit == 0;
    }

    /// <summary>
    /// 确保预授权任务存在且动作指向当前 exe。allowPrompt 只允许由本地用户手动开启协助触发：
    /// 未提权且任务已存在时不打扰；不存在时才弹一次 UAC 完成注册（用户取消只记日志，不影响普通协助）。
    /// </summary>
    internal static Task EnsureTaskRegisteredAsync(bool allowPrompt) => Task.Run(async () =>
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return;
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe) || !Path.GetFileNameWithoutExtension(exe).StartsWith("TalosDesk", StringComparison.OrdinalIgnoreCase))
                return; // 测试宿主 / dotnet CLI 等托管宿主绝不注册成提权任务动作

            if (IsProcessElevated())
            {
                if (!allowPrompt && Interlocked.CompareExchange(ref _elevatedTaskEnsured, 1, 0) != 0) return;
                if (!TaskMatchesExe(exe)) RegisterTaskElevated(exe);
                return;
            }

            if (!allowPrompt || TaskMatchesExe(exe)) return;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = RegisterSwitch,
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return;
            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromMinutes(3));
            try { await proc.WaitForExitAsync(timeoutCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { try { proc.Kill(); } catch (InvalidOperationException) { } }
        }
        catch (Win32Exception ex)
        {
            // 1223 = 用户取消 UAC；注册失败不影响已有协助监听，只是断 RDP 后不能自动切回。
            AppLog.Write($"TalosLink 预授权切回任务未启用：{ex.NativeErrorCode} {ex.Message}");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            AppLog.Write("TalosLink 预授权切回任务处理失败：" + ex.Message);
        }
    });

    internal static bool IsProcessElevated()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 8, out var token)) return false; // TOKEN_QUERY = 0x0008
        try
        {
            var buffer = new byte[4];
            if (!GetTokenInformation(token, 20, buffer, buffer.Length, out var returned) || returned != 4) return false; // TokenElevation = 20
            return BitConverter.ToInt32(buffer, 0) != 0;
        }
        finally { CloseHandle(token); }
    }

    internal static bool RunTscon(int sessionId, out int exitCode)
    {
        exitCode = -1;
        if (sessionId <= 0) return false;
        using var proc = Process.Start(QuietStartInfo(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tscon.exe"),
            $"{sessionId} /dest:console"));
        if (proc is null) return false;
        if (!proc.WaitForExit(5000))
        {
            try { proc.Kill(); } catch (InvalidOperationException) { }
            return false;
        }
        exitCode = proc.ExitCode;
        return exitCode == 0;
    }

    /// <summary>S4U 任务下 USERNAME 环境变量可能为空或缺失，优先用登录令牌 Identity 名（DOMAIN\user）解析账户名。</summary>
    internal static string ResolveAccountName(string? identityName, string? envName)
    {
        if (!string.IsNullOrWhiteSpace(identityName))
        {
            var idx = identityName.LastIndexOf('\\');
            var tail = idx >= 0 ? identityName[(idx + 1)..] : identityName;
            if (!string.IsNullOrWhiteSpace(tail)) return tail;
        }
        return envName ?? "";
    }

    private static int RunElevatedReattach()
    {
        if (!IsProcessElevated()) return 3;
        try
        {
            var user = ResolveAccountName(WindowsIdentity.GetCurrent().Name, Environment.UserName);
            var sessions = EnumerateSessions();
            var targets = SelectDisconnectedSessions(sessions, user);
            AppLog.Write($"TalosLink 提权切回助手运行：user={user} envUser={Environment.UserName} sessions=[{string.Join(", ", sessions.Select(s => $"{s.SessionId}:{s.State}:{s.UserName}"))}] targets=[{string.Join(",", targets)}]");
            var ok = true;
            foreach (var sessionId in targets)
            {
                var tsOk = RunTscon(sessionId, out var exitCode);
                AppLog.Write($"TalosLink 提权切回会话 {sessionId} tscon exit={exitCode} ok={tsOk}");
                if (!tsOk) ok = false;
            }
            return ok ? 0 : 1;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            AppLog.Write("TalosLink 提权切回助手失败：" + ex.Message);
            return 1;
        }
        finally
        {
            AppLog.Flush();
        }
    }

    private static int RunElevatedRegister()
    {
        if (!IsProcessElevated()) return 3;
        var exe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exe)) return 1;
        return RegisterTaskElevated(exe) ? 0 : 1;
    }

    private static bool RegisterTaskElevated(string exe)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        if (!IsValidSid(sid)) return false;
        var xml = BuildTaskXml(exe, sid!);
        var xmlPath = Path.Combine(Path.GetTempPath(), $"talos-reattach-{Guid.NewGuid():N}.xml");
        try
        {
            File.WriteAllText(xmlPath, xml, new UnicodeEncoding(false, true));
            var registered = RunProcess(QuietStartInfo(SchtasksPath(), $"/Create /TN \"{TaskName}\" /XML \"{xmlPath}\" /F"), 15000) == 0;
            // 迁移旧任务时只删除当前账号、旧助手参数完全匹配的遗留定义。
            if (registered && ReadTaskXml("TalosDeskReattach") is { } legacy)
            {
                try
                {
                    var doc = System.Xml.Linq.XDocument.Parse(legacy);
                    System.Xml.Linq.XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
                    if (doc.Descendants(ns + "UserId").Any(x => x.Value == sid)
                        && doc.Descendants(ns + "Arguments").Any(x => x.Value == Switch))
                        RunProcess(QuietStartInfo(SchtasksPath(), "/Delete /TN TalosDeskReattach /F"), 8000);
                }
                catch (System.Xml.XmlException) { }
            }
            return registered;
        }
        finally
        {
            try { File.Delete(xmlPath); } catch (IOException) { }
        }
    }

    private static bool TaskExists() => RunProcess(QuietStartInfo(SchtasksPath(), $"/Query /TN \"{TaskName}\""), 8000) == 0;

    private static bool TaskMatchesExe(string exe)
    {
        var sid = WindowsIdentity.GetCurrent().User?.Value;
        return sid is not null && ReadTaskXml(TaskName) is { } xml && TalosRecoveryTask.Matches(xml, sid);
    }

    private static string? ReadTaskXml(string name)
    {
        var psi = QuietStartInfo(SchtasksPath(), $"/Query /TN \"{name}\" /XML");
        psi.RedirectStandardOutput = true;
        psi.StandardOutputEncoding = Encoding.Unicode;
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return null;
            var textTask = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(8000)) { try { proc.Kill(); } catch (InvalidOperationException) { } return null; }
            textTask.Wait(TimeSpan.FromSeconds(5));
            var output = textTask.IsCompletedSuccessfully ? textTask.Result : "";
            return proc.ExitCode == 0 ? output : null;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Win32Exception) { return null; }
    }

    private static ProcessStartInfo QuietStartInfo(string file, string args) => new()
    {
        FileName = file,
        Arguments = args,
        UseShellExecute = false,
        CreateNoWindow = true,
        WindowStyle = ProcessWindowStyle.Hidden,
    };

    private static int RunProcess(ProcessStartInfo psi, int timeoutMs)
    {
        try
        {
            using var proc = Process.Start(psi);
            if (proc is null) return -1;
            if (!proc.WaitForExit(timeoutMs))
            {
                try { proc.Kill(); } catch (InvalidOperationException) { }
                return -1;
            }
            return proc.ExitCode;
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or PlatformNotSupportedException) { return -1; }
    }

    private static string SchtasksPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "schtasks.exe");

    internal static List<(int SessionId, int State, string? UserName)> EnumerateSessions()
    {
        var list = new List<(int, int, string?)>();
        if (!WTSEnumerateSessions(0, 0, 1, out var buffer, out var count) || buffer == 0) return list;
        try
        {
            var size = Marshal.SizeOf<WtsSessionInfo>();
            for (var i = 0; i < count; i++)
            {
                var info = Marshal.PtrToStructure<WtsSessionInfo>(buffer + i * size);
                var state = QuerySessionInt(info.SessionId, 8); // 8 = WTSConnectState（与现有切回逻辑同一 infoClass）
                var user = QuerySessionString(info.SessionId, 5); // 5 = WTSUserName
                list.Add((info.SessionId, state, user));
            }
        }
        finally { WTSFreeMemory(buffer); }
        return list;
    }

    private static int QuerySessionInt(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(0, sessionId, infoClass, out var buffer, out var bytes)) return -1;
        try { return bytes >= 4 ? Marshal.ReadInt32(buffer) : -1; }
        finally { if (buffer != 0) WTSFreeMemory(buffer); }
    }

    private static string? QuerySessionString(int sessionId, int infoClass)
    {
        if (!WTSQuerySessionInformation(0, sessionId, infoClass, out var buffer, out _) || buffer == 0) return null;
        try { return Marshal.PtrToStringUni(buffer); }
        finally { WTSFreeMemory(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WtsSessionInfo { public int SessionId; public nint WinStationName; public int State; }

    [DllImport("wtsapi32.dll", SetLastError = true)] private static extern bool WTSEnumerateSessions(nint server, int reserved, int version, out nint sessionInfo, out int count);
    // 必须显式绑定 W 版：默认 CharSet.Ansi 会绑到 WTSQuerySessionInformationA 返回 ANSI 字节，再用 PtrToStringUni 读就全变乱码
    [DllImport("wtsapi32.dll", EntryPoint = "WTSQuerySessionInformationW", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool WTSQuerySessionInformation(nint server, int sessionId, int infoClass, out nint buffer, out int bytesReturned);
    [DllImport("wtsapi32.dll")] private static extern void WTSFreeMemory(nint memory);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(nint processHandle, uint desiredAccess, out nint tokenHandle);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool GetTokenInformation(nint tokenHandle, int infoClass, [Out] byte[] info, int infoLength, out int returnLength);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint handle);
}
