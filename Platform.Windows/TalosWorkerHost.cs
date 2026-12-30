using System.ComponentModel;
using System.IO.Pipes;
using TalosDesk.Platform;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// 系统服务拉起的桌面工作进程入口：运行在目标交互会话的 winsta0\default 桌面内，
/// 连接服务创建的受限本机管道并运行捕获/编码/光标/输入引擎，不接触网络与设备身份。
/// </summary>
internal static class TalosWorkerHost
{
    internal const string Switch = "--worker";
    internal const string PipePrefix = "TalosDesk.Worker.";

    /// <summary>Program.Main 最前面拦截：命中工作进程参数则执行并返回进程退出码，否则返回 null 继续正常启动。</summary>
    public static int? HandleArgs(string[] args)
    {
        if (!OperatingSystem.IsWindows() || args.Length != 3 || args[0] != Switch) return null;
        if (!int.TryParse(args[1], out var sessionId) || sessionId <= 0 || !args[2].StartsWith(PipePrefix, StringComparison.Ordinal))
            return 2;
        return RunAsync(sessionId, args[2]).GetAwaiter().GetResult();
    }

    private static async Task<int> RunAsync(int sessionId, string pipeName)
    {
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppPaths.AppFolderName);
            Directory.CreateDirectory(directory);
            AppLog.Redirect(Path.Combine(directory, "worker.log"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 日志退回默认路径 */ }
        WindowsPlatform.RegisterCoreServices();
        // 会话恢复由系统服务受控执行：工作进程不自行调用 tscon 或注册计划任务，避免与服务的会话管理冲突。
        PlatformServices.TalosDesktop = () => new WindowsTalosDesktop(manageSession: false);
        AppLog.Write($"TalosLink 工作进程启动：会话 {sessionId}，进程 {Environment.ProcessId}");
        try
        {
            using var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using (var connect = new CancellationTokenSource(TimeSpan.FromSeconds(20)))
                await pipe.ConnectAsync(connect.Token).ConfigureAwait(false);
            var exit = await new TalosWorkerEngine(pipe).RunAsync(CancellationToken.None).ConfigureAwait(false);
            AppLog.Write($"TalosLink 工作进程退出：会话 {sessionId}，退出码 {exit}");
            return exit;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or InvalidOperationException
            or Win32Exception or PlatformNotSupportedException or TimeoutException)
        {
            AppLog.Write($"TalosLink 工作进程启动失败：{ex.GetType().Name} {ex.Message}");
            return 1;
        }
        finally { AppLog.Flush(); }
    }
}
