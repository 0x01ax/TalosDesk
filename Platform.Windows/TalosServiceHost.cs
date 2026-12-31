using System.ComponentModel;
using System.Runtime.InteropServices;
using TalosDesk.Platform;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// TalosLink 系统服务宿主：提供 SCM 入口（--service）与安装/卸载命令行（--install-service / --uninstall-service）。
/// 服务常驻 Session 0，由 TalosServiceCore 持有设备身份、验证码与网络连接，再经受限本机管道服务界面、经用户令牌拉起桌面工作进程。
/// </summary>
internal static class TalosServiceHost
{
    internal const string ServiceName = "TalosDeskTalosLink";
    internal const string DisplayName = "TalosDesk TalosLink 协助服务";
    private const string Description = "TalosDesk TalosLink 远程协助服务：后台维持连接与验证码设置，管理已登录的交互桌面会话，关闭界面或断开 RDP 后仍可自动恢复远程画面。";

    private const string ServiceSwitch = "--service";
    private const string InstallSwitch = "--install-service";
    private const string UninstallSwitch = "--uninstall-service";

    // SCM 常量（winsvc.h）。
    private const uint ScManagerConnect = 0x0001;
    private const uint ScManagerAllAccess = 0xF003F;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceChangeConfig = 0x0002;
    private const uint ServiceDelete = 0x10000;
    private const uint ServiceAllAccess = 0xF01FF;
    private const uint ServiceWin32OwnProcess = 0x00000010;
    private const uint ServiceAutoStart = 2;
    private const uint ServiceErrorNormal = 1;
    private const uint ServiceControlStop = 1;
    private const uint ServiceControlInterrogate = 4;
    private const uint ServiceControlShutdown = 5;
    private const uint ServiceControlSessionChange = 14;
    private const uint ServiceAcceptStop = 0x1;
    private const uint ServiceAcceptShutdown = 0x4;
    private const uint ServiceAcceptSessionChange = 0x80;
    private const uint ServiceStateStopped = 1;
    private const uint ServiceStateStartPending = 2;
    private const uint ServiceStateStopPending = 3;
    private const uint ServiceStateRunning = 4;
    private const uint ServiceConfigDescription = 1;
    private const uint ServiceConfigFailureActions = 2;
    private const uint ServiceConfigFailureActionsFlag = 4;
    private const int ErrorAccessDenied = 5;
    private const int ErrorServiceCannotAcceptControl = 1052;
    private const int ErrorServiceDoesNotExist = 1060;
    private const int ErrorServiceAlreadyRunning = 1056;
    private const int ErrorServiceNotActive = 1062;
    private const int ErrorServiceMarkedForDeletion = 1072;

    private static readonly ServiceMainFunction ServiceMainCallback = ServiceMain;
    private static readonly ServiceHandlerExFunction HandlerCallback = HandlerEx;
    private static readonly object StatusGate = new();
    private static TalosServiceCore? _core;
    private static CancellationTokenSource? _stop;
    private static IntPtr _statusHandle;
    private static uint _currentState;
    private static uint _controlsAccepted;
    private static uint _checkPoint;
    private static int _stopRequested;

    /// <summary>Program.Main 最前面拦截：命中服务相关参数则执行并返回进程退出码，否则返回 null 继续正常启动。</summary>
    public static int? HandleArgs(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 1) return null;
        switch (args[0])
        {
            case ServiceSwitch: return RunService();
            case InstallSwitch: return RunInstall();
            case UninstallSwitch: return RunUninstall();
            default: return null;
        }
    }

    private static int RunService()
    {
        var name = Marshal.StringToHGlobalUni(ServiceName);
        try
        {
            var table = new[]
            {
                new ServiceTableEntry { ServiceName = name, ServiceProc = Marshal.GetFunctionPointerForDelegate(ServiceMainCallback) },
                new ServiceTableEntry { ServiceName = IntPtr.Zero, ServiceProc = IntPtr.Zero },
            };
            if (StartServiceCtrlDispatcherW(table)) return 0;
            var error = Marshal.GetLastWin32Error();
            // 1063：不是由 SCM 启动（交互直接运行），快速失败避免误以为服务已在运行。
            return error == 1063 ? 2 : error;
        }
        finally { Marshal.FreeHGlobal(name); }
    }

    private static void ServiceMain(int argc, IntPtr argv)
    {
        var stop = new CancellationTokenSource();
        _stop = stop;
        Interlocked.Exchange(ref _stopRequested, 0);
        _statusHandle = RegisterServiceCtrlHandlerExW(ServiceName, HandlerCallback, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            stop.Dispose();
            _stop = null;
            return;
        }
        ReportStatus(ServiceStateStartPending, 0, 3000);
        var core = new TalosServiceCore();
        _core = core;
        var task = Task.Run(() => core.RunAsync(stop.Token));
        ReportStatus(ServiceStateRunning, ServiceAcceptStop | ServiceAcceptShutdown | ServiceAcceptSessionChange, 0);
        try { task.Wait(); }
        catch (AggregateException ex)
        {
            try { AppLog.Write("TalosLink 服务主循环异常结束：" + (ex.InnerException?.Message ?? ex.Message)); }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
        }
        ReportStatus(ServiceStateStopped, 0, 0);
        _core = null;
        _stop = null;
        stop.Dispose();
    }

    private static uint HandlerEx(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        if (control != ServiceControlInterrogate) LogHandler(control, eventType, eventData);
        switch (control)
        {
            case ServiceControlStop:
            case ServiceControlShutdown:
                if (Interlocked.Exchange(ref _stopRequested, 1) == 0)
                {
                    ReportStatus(ServiceStateStopPending, 0, 8000);
                    try { _stop?.Cancel(); } catch (ObjectDisposedException) { }
                }
                return 0;
            case ServiceControlInterrogate:
                ReportStatus(_currentState, _controlsAccepted, 0);
                return 0;
            case ServiceControlSessionChange:
                if (eventData != IntPtr.Zero)
                {
                    try
                    {
                        // WTSSESSION_NOTIFICATION { DWORD cbSize; DWORD dwSessionId; }
                        var sessionId = Marshal.ReadInt32(eventData, 4);
                        _core?.OnSessionChange((int)eventType, sessionId);
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        // 服务控制回调内绝不向外抛异常。
                    }
                }
                return 0;
            default:
                return 0;
        }
    }

    /// <summary>SCM 控制回调诊断记录：确认会话事件是否送达及事件码/会话号。</summary>
    private static void LogHandler(uint control, uint eventType, IntPtr eventData)
    {
        try
        {
            var session = eventData == IntPtr.Zero ? -1 : Marshal.ReadInt32(eventData, 4);
            AppLog.Write($"TalosLink 服务控制 {control}：事件 {eventType}，会话 {session}");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { }
    }

    private static void ReportStatus(uint state, uint accepted, uint waitHint)
    {
        var handle = _statusHandle;
        if (handle == IntPtr.Zero) return;
        lock (StatusGate)
        {
            var pending = state is ServiceStateStartPending or ServiceStateStopPending;
            _checkPoint = pending ? _checkPoint + 1 : 0;
            _currentState = state;
            _controlsAccepted = accepted;
            var status = new ServiceStatus
            {
                ServiceType = ServiceWin32OwnProcess,
                CurrentState = state,
                ControlsAccepted = accepted,
                CheckPoint = _checkPoint,
                WaitHint = waitHint,
            };
            SetServiceStatus(handle, ref status);
        }
    }

    internal static bool IsTalosDeskProcessPath(string? processPath) =>
        !string.IsNullOrWhiteSpace(processPath)
        && Path.GetFileNameWithoutExtension(processPath).StartsWith("TalosDesk", StringComparison.OrdinalIgnoreCase);

    /// <summary>只有本地用户手动开启协助才允许为安装/启动服务弹 UAC；自动恢复与捕获路径绝不弹窗。</summary>
    internal static bool ShouldOfferServiceInstall(bool userToggledShare, bool serviceRunning) => userToggledShare && !serviceRunning;

    /// <summary>
    /// 把用户目录下 DPAPI 加密的文件重加密为机器作用域后复制到服务目录：目标已存在则跳过（不覆盖服务已轮换的验证码/身份），
    /// 源缺失或解密失败只记日志不阻断安装，也不删除用户原文件（未接入服务时进程内共享仍可继续使用）。
    /// </summary>
    internal static int MigrateUserFiles(string sourceDir, string targetDir, ISecretProtector userSecrets, ISecretProtector machineSecrets, IEnumerable<string> fileNames)
    {
        var migrated = 0;
        foreach (var name in fileNames)
        {
            if (string.IsNullOrWhiteSpace(name) || !string.Equals(Path.GetFileName(name), name, StringComparison.Ordinal)) continue;
            try
            {
                var src = Path.Combine(sourceDir, name);
                var dst = Path.Combine(targetDir, name);
                if (File.Exists(dst) || !File.Exists(src)) continue;
                var plain = userSecrets.Unprotect(File.ReadAllText(src));
                Directory.CreateDirectory(targetDir);
                var temp = dst + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllText(temp, machineSecrets.Protect(plain));
                    File.Move(temp, dst);
                    migrated++;
                }
                finally
                {
                    try { if (File.Exists(temp)) File.Delete(temp); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                AppLog.Write($"TalosLink 迁移用户文件 {name} 到服务目录跳过：{ex.Message}");
            }
        }
        return migrated;
    }

    private static void MigrateCurrentUserFiles()
    {
        try
        {
            var userDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppPaths.AppFolderName);
            var serviceDir = new TalosServicePaths().DataDirectory;
            var count = MigrateUserFiles(userDir, serviceDir, new DpapiSecretProtector(), new DpapiSecretProtector(machineScope: true),
                ["taloslink-identity.dat", TalosVerifyStore.FileName]);
            if (count > 0) AppLog.Write($"TalosLink 服务安装：已继承当前用户 {count} 项身份/验证码配置");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write("TalosLink 服务安装迁移用户配置失败（不影响服务安装）：" + ex.Message);
        }
    }

    /// <summary>只读查询服务是否已注册（普通用户可查，不弹 UAC）。</summary>
    internal static bool IsInstalled() => TryQueryServiceState(out _);

    /// <summary>只读查询服务进程是否处于 SCM Running 状态。</summary>
    internal static bool IsRunning() => TryQueryServiceState(out var state) && state == ServiceStateRunning;

    private static bool TryQueryServiceState(out uint state)
    {
        state = 0;
        if (!OperatingSystem.IsWindows()) return false;
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return false;
        try
        {
            var service = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (service == IntPtr.Zero) return false;
            try { return QueryServiceStatus(service, out var status) && (state = status.CurrentState) != 0; }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private static async Task<bool> WaitForServiceIpcAsync(int budgetMs)
    {
        var deadline = Environment.TickCount64 + budgetMs;
        while (true)
        {
            var status = await TalosServiceClient.QueryAsync(600).ConfigureAwait(false);
            if (status is { Running: true }) return true;
            if (Environment.TickCount64 >= deadline) return false;
            await Task.Delay(200).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 确保 TalosLink 系统服务已安装并在运行：返回 true 后调用方应重新 QueryAsync 接入服务共享。
    /// 服务未运行且 allowPrompt 为 true（仅限用户手动开启协助）时执行一次 --install-service（一次 UAC）；
    /// 用户取消、超时或安装失败均返回 false，由调用方回退到进程内共享，不影响 Win10 家庭版本地会话直接使用。
    /// </summary>
    internal static async Task<bool> EnsureInstalledAndRunningAsync(bool allowPrompt)
    {
        if (!OperatingSystem.IsWindows()) return false;
        if (await WaitForServiceIpcAsync(800).ConfigureAwait(false)) return true;
        if (!ShouldOfferServiceInstall(allowPrompt, IsRunning())) return false;
        var exe = Environment.ProcessPath;
        if (!IsTalosDeskProcessPath(exe)) return false;
        try
        {
            if (TalosSessionReattach.IsProcessElevated())
            {
                if (RunInstall() != 0) return false;
            }
            else
            {
                var psi = new System.Diagnostics.ProcessStartInfo(exe!, InstallSwitch)
                {
                    Verb = "runas", UseShellExecute = true, WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden,
                };
                using var proc = System.Diagnostics.Process.Start(psi);
                if (proc is null) return false;
                using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                try { await proc.WaitForExitAsync(timeout.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    try { proc.Kill(); } catch (InvalidOperationException) { }
                    return false;
                }
                if (proc.ExitCode != 0) return false;
            }
        }
        catch (Win32Exception ex)
        {
            // 1223 = 用户取消 UAC。
            AppLog.Write($"TalosLink 服务安装授权未完成：{ex.NativeErrorCode} {ex.Message}");
            return false;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or PlatformNotSupportedException)
        {
            AppLog.Write("TalosLink 服务安装/启动异常：" + ex.Message);
            return false;
        }
        return await WaitForServiceIpcAsync(10_000).ConfigureAwait(false);
    }

    private static int RunInstall()
    {
        var exe = Environment.ProcessPath;
        if (!IsTalosDeskProcessPath(exe))
            return Fail("当前进程不能安装 TalosLink 服务");
        // 必须在启动服务之前迁移：服务一旦先启动就会自行生成另一套设备身份与验证码。
        MigrateCurrentUserFiles();
        var binPath = $"\"{exe}\" {ServiceSwitch}";
        var scm = OpenSCManagerW(null, null, ScManagerAllAccess);
        if (scm == IntPtr.Zero) return FailWin32("打开服务控制管理器失败");
        try
        {
            var existing = OpenServiceW(scm, ServiceName, ServiceAllAccess);
            if (existing != IntPtr.Zero)
            {
                try
                {
                    if (!StopAndWait(existing, 10000)) AppLog.Write("TalosLink 服务安装：旧服务停止超时，继续更新配置");
                    if (!ChangeServiceConfigW(existing, ServiceWin32OwnProcess, ServiceAutoStart, ServiceErrorNormal,
                        binPath, null, IntPtr.Zero, null, null, null, DisplayName))
                        return FailWin32("更新 TalosLink 服务配置失败");
                }
                finally { CloseServiceHandle(existing); }
            }
            else
            {
                var error = Marshal.GetLastWin32Error();
                if (error != ErrorServiceDoesNotExist) return FailWin32("查询 TalosLink 服务失败", error);
                var created = CreateServiceW(scm, ServiceName, DisplayName, ServiceAllAccess, ServiceWin32OwnProcess,
                    ServiceAutoStart, ServiceErrorNormal, binPath, null, IntPtr.Zero, null, null, null);
                if (created == IntPtr.Zero) return FailWin32("创建 TalosLink 服务失败");
                CloseServiceHandle(created);
            }
            ApplyExtras(scm);
            var service = OpenServiceW(scm, ServiceName, ServiceStart | ServiceQueryStatus);
            if (service == IntPtr.Zero) return FailWin32("打开 TalosLink 服务失败");
            try
            {
                if (!StartServiceW(service, 0, IntPtr.Zero))
                {
                    var startError = Marshal.GetLastWin32Error();
                    if (startError != ErrorServiceAlreadyRunning) return FailWin32("启动 TalosLink 服务失败", startError);
                }
            }
            finally { CloseServiceHandle(service); }
            Console.WriteLine("TalosDesk TalosLink 服务已安装并启动。");
            return 0;
        }
        finally { CloseServiceHandle(scm); }
    }

    /// <summary>写入服务描述与失败自动重启策略（两次 5s、一次 10s 后重启，24 小时重置计数），失败不影响安装主流程。</summary>
    private static void ApplyExtras(IntPtr scm)
    {
        var service = OpenServiceW(scm, ServiceName, ServiceChangeConfig);
        if (service == IntPtr.Zero) return;
        try
        {
            var description = Marshal.StringToHGlobalUni(Description);
            try
            {
                var buffer = Marshal.AllocHGlobal(IntPtr.Size);
                try
                {
                    Marshal.WriteIntPtr(buffer, description);
                    ChangeServiceConfig2W(service, ServiceConfigDescription, buffer);
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
            finally { Marshal.FreeHGlobal(description); }

            var actionSize = Marshal.SizeOf<ScAction>();
            var actions = Marshal.AllocHGlobal(actionSize * 3);
            try
            {
                Marshal.StructureToPtr(new ScAction { Type = 1, Delay = 5000 }, actions, false);
                Marshal.StructureToPtr(new ScAction { Type = 1, Delay = 5000 }, actions + actionSize, false);
                Marshal.StructureToPtr(new ScAction { Type = 1, Delay = 10000 }, actions + actionSize * 2, false);
                var failure = Marshal.AllocHGlobal(Marshal.SizeOf<ServiceFailureActions>());
                try
                {
                    Marshal.StructureToPtr(new ServiceFailureActions { ResetPeriod = 86400, ActionsCount = 3, Actions = actions }, failure, false);
                    ChangeServiceConfig2W(service, ServiceConfigFailureActions, failure);
                    var flag = Marshal.AllocHGlobal(4);
                    try
                    {
                        Marshal.WriteInt32(flag, 1);
                        ChangeServiceConfig2W(service, ServiceConfigFailureActionsFlag, flag);
                    }
                    finally { Marshal.FreeHGlobal(flag); }
                }
                finally { Marshal.FreeHGlobal(failure); }
            }
            finally { Marshal.FreeHGlobal(actions); }
        }
        finally { CloseServiceHandle(service); }
    }

    private static int RunUninstall()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return FailWin32("打开服务控制管理器失败");
        try
        {
            var service = OpenServiceW(scm, ServiceName, ServiceStop | ServiceQueryStatus | ServiceDelete);
            if (service == IntPtr.Zero)
            {
                var error = Marshal.GetLastWin32Error();
                if (error == ErrorServiceDoesNotExist)
                {
                    Console.WriteLine("TalosDesk TalosLink 服务未安装。");
                    return 0;
                }
                return FailWin32("打开 TalosLink 服务失败", error);
            }
            try
            {
                if (!StopAndWait(service, 10000)) AppLog.Write("TalosLink 服务卸载：停止超时，继续删除");
                if (!DeleteService(service))
                {
                    var deleteError = Marshal.GetLastWin32Error();
                    if (deleteError != ErrorServiceMarkedForDeletion) return FailWin32("删除 TalosLink 服务失败", deleteError);
                }
            }
            finally { CloseServiceHandle(service); }
            Console.WriteLine("TalosDesk TalosLink 服务已卸载。");
            return 0;
        }
        finally { CloseServiceHandle(scm); }
    }

    private static bool StopAndWait(IntPtr service, int timeoutMs)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (true)
        {
            if (!QueryServiceStatus(service, out var status)) return false;
            if (status.CurrentState == ServiceStateStopped) return true;
            if (status.CurrentState != ServiceStateStopPending)
            {
                if (!ControlService(service, ServiceControlStop, out status))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorServiceNotActive) return true;
                    if (error != ErrorServiceCannotAcceptControl)
                    {
                        AppLog.Write($"停止 TalosLink 服务失败：Win32 {error}");
                        return false;
                    }
                }
            }
            if (Environment.TickCount64 >= deadline) return false;
            Thread.Sleep(150);
        }
    }

    private static int Fail(string message)
    {
        Console.Error.WriteLine(message);
        try { AppLog.Write(message); AppLog.Flush(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return 1;
    }

    private static int FailWin32(string message) => FailWin32(message, Marshal.GetLastWin32Error());

    private static int FailWin32(string message, int error)
    {
        var text = error == ErrorAccessDenied
            ? "拒绝访问，请以管理员身份运行"
            : $"Win32 {error}：{new Win32Exception(error).Message}";
        Console.Error.WriteLine($"{message}：{text}");
        try { AppLog.Write($"{message}：{text}"); AppLog.Flush(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return error == ErrorAccessDenied ? ErrorAccessDenied : 1;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void ServiceMainFunction(int argc, IntPtr argv);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint ServiceHandlerExFunction(uint control, uint eventType, IntPtr eventData, IntPtr context);

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceTableEntry
    {
        public IntPtr ServiceName;
        public IntPtr ServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceStatus
    {
        public uint ServiceType;
        public uint CurrentState;
        public uint ControlsAccepted;
        public uint Win32ExitCode;
        public uint ServiceSpecificExitCode;
        public uint CheckPoint;
        public uint WaitHint;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ScAction
    {
        public uint Type;
        public uint Delay;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ServiceFailureActions
    {
        public uint ResetPeriod;
        public IntPtr RebootMessage;
        public IntPtr Command;
        public uint ActionsCount;
        public IntPtr Actions;
    }

    [DllImport("advapi32.dll", EntryPoint = "OpenSCManagerW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "OpenServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", EntryPoint = "CreateServiceW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr scManager, string serviceName, string? displayName, uint desiredAccess,
        uint serviceType, uint startType, uint errorControl, string? binaryPathName, string? loadOrderGroup, IntPtr tagId,
        string? dependencies, string? startName, string? password);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfigW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfigW(IntPtr service, uint serviceType, uint startType, uint errorControl,
        string? binaryPathName, string? loadOrderGroup, IntPtr tagId, string? dependencies, string? startName, string? password, string? displayName);

    [DllImport("advapi32.dll", EntryPoint = "ChangeServiceConfig2W", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ChangeServiceConfig2W(IntPtr service, uint infoLevel, IntPtr info);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceW(IntPtr service, int argc, IntPtr argv);

    [DllImport("advapi32.dll", EntryPoint = "ControlService", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ControlService(IntPtr service, uint control, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "QueryServiceStatus", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryServiceStatus(IntPtr service, out ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "DeleteService", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll", EntryPoint = "CloseServiceHandle", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseServiceHandle(IntPtr handle);

    [DllImport("advapi32.dll", EntryPoint = "RegisterServiceCtrlHandlerExW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerExW(string serviceName, ServiceHandlerExFunction handler, IntPtr context);

    [DllImport("advapi32.dll", EntryPoint = "SetServiceStatus", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr statusHandle, ref ServiceStatus status);

    [DllImport("advapi32.dll", EntryPoint = "StartServiceCtrlDispatcherW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcherW([In] ServiceTableEntry[] serviceStartTable);
}
