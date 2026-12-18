using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Sys;

/// <summary>要在 root 上下文里跑的一条系统命令。</summary>
internal sealed record LinuxElevCommand(string File, string[] Args);

/// <summary>请求文件的结构。命令在 helper 里按顺序执行,失败即停。</summary>
internal sealed class LinuxElevRequest
{
    public List<LinuxElevCommand> Commands { get; set; } = new();
}

/// <summary>应答文件的结构:只有最终那一条的结果,与直接执行时的语义一致。</summary>
internal sealed class LinuxElevResponse
{
    public bool Ok { get; set; }

    public string Output { get; set; } = "";
}

/// <summary>
/// Linux 的单次提权执行器:把一批 ip / nmcli 命令交给一个由 pkexec 以 root 启动的自身进程去跑。
///
/// 【为什么不整体用 sudo/root 重启】主进程里开着 SSH / RDP / 终端会话,重启一次全断;
/// 这里只让「这一次写操作」借一次 root 身份,操作完权限就没了。
///
/// 【为什么还是自身进程】入口是 <c>--elevate-run 请求文件 应答文件</c>,
/// 在 Program.Main 最前面转交、不初始化图形界面;请求与应答都走临时 UTF-8 JSON,
/// 网卡名/连接名带中文或空格也不会被命令行引号咬到。pkexec 带 GUI 授权框,需要系统装有 polkit 认证代理。
///
/// 【只跑 ip / nmcli / resolvectl】白名单写死在 helper 里,而且必须是裸命令名,
/// 即使有人手工构造请求文件,提权助手也变不成任意命令的跳板。
/// </summary>
internal static class LinuxElevatedNet
{
    public const string Switch = "--elevate-run";

    private static readonly string[] AllowedTools = { "ip", "nmcli", "resolvectl" };

    // 用户可能在授权框前面犹豫一会,给足三百秒。
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    // pkexec 的退出码:126 = 用户取消了授权框,127 = 未获授权/找不到命令。
    private const int ExitDismissed = 126;
    private const int ExitNotAuthorized = 127;

    /// <summary>
    /// 跑一批写命令。已经是 root 就本进程直接跑;不是就经 pkexec 起一次自身助手,
    /// 用户在授权框确认后由它执行。整个等待在后台线程,UI 不卡。
    /// </summary>
    public static Task<CommandResult> RunAsync(IReadOnlyList<LinuxElevCommand> commands)
    {
        if (commands.Count == 0)
            return Task.FromResult(new CommandResult(true, ""));

        return Task.Run(() => LocalProbe.IsElevated()
            ? Execute(commands)
            : RunElevated(commands));
    }

    /// <summary>
    /// helper 分支:参数里有 <c>--elevate-run</c> 就执行请求、写应答,并返回 true 让程序立刻退出。
    /// </summary>
    public static bool TryRunFromArgs(string[] args)
    {
        var at = Array.IndexOf(args, Switch);
        if (at < 0 || at + 2 >= args.Length)
            return false;

        var requestPath = args[at + 1];
        var responsePath = args[at + 2];

        LinuxElevResponse response;
        try
        {
            var request = JsonSerializer.Deserialize<LinuxElevRequest>(File.ReadAllText(requestPath, Encoding.UTF8));
            var result = request is null
                ? CommandResult.Fail("管理员请求是空的")
                : Execute(request.Commands);
            response = new LinuxElevResponse { Ok = result.Ok, Output = result.Output };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or NotSupportedException)
        {
            // 读不到请求也必须回一句话:主进程等着这个文件给用户看原因。
            response = new LinuxElevResponse { Ok = false, Output = "读不到管理员请求:" + ex.Message };
        }

        try
        {
            File.WriteAllText(responsePath, JsonSerializer.Serialize(response), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 应答写不出去就没法补救了,主进程会按「没有回传结果」报错。
        }

        return true;
    }

    /// <summary>顺序执行,失败即停,返回最后一条的结果。</summary>
    internal static CommandResult Execute(IReadOnlyList<LinuxElevCommand> commands)
    {
        var last = new CommandResult(true, "");
        foreach (var command in commands)
        {
            // 只认裸命令名:带目录的一律拒绝,免得白名单被同名程序绕过。
            if (!AllowedTools.Contains(command.File, StringComparer.Ordinal))
                return CommandResult.Fail($"管理员助手只执行 ip / nmcli / resolvectl,不执行「{command.File}」");

            last = RunCommand(command.File, command.Args ?? Array.Empty<string>());
            if (!last.Ok)
                return last;
        }

        return last;
    }

    /// <summary>
    /// 跑一条外部命令(实现助手与本地只读查询共用)。
    /// stdout 与 stderr 并发读,避免输出长时两边管子互等;超时会杀进程。
    /// </summary>
    internal static CommandResult RunCommand(string file, string[] args, int timeoutMs = 60_000)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = file,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            foreach (var arg in args)
                startInfo.ArgumentList.Add(arg);

            using var process = Process.Start(startInfo);
            if (process is null)
                return CommandResult.Fail($"{file} 启动失败");

            var errorTask = process.StandardError.ReadToEndAsync();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(timeoutMs))
            {
                try
                {
                    process.Kill(true);
                }
                catch
                {
                    // 已经退出就不用杀了。
                }

                return CommandResult.Fail($"{file} 超时");
            }

            var stdout = outputTask.GetAwaiter().GetResult();
            var stderr = errorTask.GetAwaiter().GetResult();
            return process.ExitCode == 0
                ? new CommandResult(true, stdout.TrimEnd())
                : new CommandResult(false, (string.IsNullOrWhiteSpace(stderr) ? stdout : stderr).Trim());
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return CommandResult.Fail($"{file} 无法执行:{ex.Message}");
        }
    }

    private static CommandResult RunElevated(IReadOnlyList<LinuxElevCommand> commands)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return CommandResult.Fail("定位不到自身程序,无法请求管理员权限");

        var requestPath = Path.Combine(Path.GetTempPath(), $"talosdesk-elev-{Guid.NewGuid():N}.req.json");
        var responsePath = Path.ChangeExtension(requestPath, ".res.json");
        try
        {
            File.WriteAllText(requestPath, JsonSerializer.Serialize(new LinuxElevRequest
            {
                Commands = commands.ToList(),
            }), new UTF8Encoding(false));

            var start = new ProcessStartInfo
            {
                FileName = "pkexec",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            start.ArgumentList.Add(exe);

            // dotnet run / dotnet TalosDesk.Avalonia.dll 时宿主是 dotnet,程序集得放在最前面。
            var entryAssembly = Assembly.GetEntryAssembly()?.Location;
            if (string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(entryAssembly))
            {
                start.ArgumentList.Add(entryAssembly);
            }

            start.ArgumentList.Add(Switch);
            start.ArgumentList.Add(requestPath);
            start.ArgumentList.Add(responsePath);

            using var process = Process.Start(start);
            if (process is null)
                return CommandResult.Fail("无法启动 pkexec");

            if (!process.WaitForExit(Timeout))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch (Exception ex) when (ex is InvalidOperationException or Win32Exception)
                {
                    // 进程刚好自己退了,不用处理。
                }

                return CommandResult.Fail("管理员操作超时未返回");
            }

            var exitCode = process.ExitCode;
            if (exitCode is ExitDismissed or ExitNotAuthorized && !File.Exists(responsePath))
                return CommandResult.Denied();

            return ReadResponse(responsePath, exitCode);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException)
        {
            return CommandResult.Fail("无法请求管理员权限:" + ex.Message);
        }
        finally
        {
            TryDelete(requestPath);
            TryDelete(responsePath);
        }
    }

    private static CommandResult ReadResponse(string path, int exitCode)
    {
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<LinuxElevResponse>(File.ReadAllText(path, Encoding.UTF8)) is { } response)
            {
                return new CommandResult(response.Ok, response.Output);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or NotSupportedException)
        {
            // 落到下面统一报「没有结果」,把退出码带上便于排查。
        }

        return CommandResult.Fail($"管理员实例没有回传结果(退出码 {exitCode})");
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 临时文件删不掉不影响结果。
        }
    }
}
