using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Sys;

/// <summary>要在管理员上下文里跑的一条系统命令。</summary>
internal sealed record ElevCommand(string File, string[] Args);

/// <summary>请求文件的结构。命令在 helper 里按顺序执行,失败即停。</summary>
internal sealed class ElevRequest
{
    public List<ElevCommand> Commands { get; set; } = new();
}

/// <summary>应答文件的结构:只有最终那一条的结果,与直接执行时的语义一致。</summary>
internal sealed class ElevResponse
{
    public bool Ok { get; set; }

    public string Output { get; set; } = "";
}

/// <summary>
/// 单次提权执行器:把一批 route / netsh 命令交给一个以管理员身份启动的自身进程去跑。
///
/// 【为什么不整体以管理员重启】TalosDesk 里开着 SSH / RDP / 终端会话,重启一次全断。
/// 这里只让「这一次写操作」借一次管理员身份,主进程和会话都不动,操作完权限就没了。
///
/// 【为什么还是自身进程】不用额外发一个 exe,也不会被杀毒软件当成陌生程序;
/// 入口是 <c>--elevate-run 请求文件 应答文件</c>,在 App.OnStartup 最前面转交,不建窗口。
///
/// 【为什么走临时文件】UAC 的 ShellExecute 不能重定向标准输出,而网卡名可能带中文,
/// 拼在命令行里容易被引号与代码页咬。请求与应答都写 UTF-8 JSON,命令行只传两个路径。
///
/// 【只跑 route 与 netsh】白名单写死在 helper 里,而且必须是裸命令名(不带目录、不带扩展名),
/// 这样它只会命中系统自带的 route.exe / netsh.exe。即使有人手工构造请求文件,
/// 提权助手也变不成任意命令的跳板。
/// </summary>
internal static class ElevatedNet
{
    public const string Switch = "--elevate-run";

    private static readonly string[] AllowedTools = { "route", "netsh" };

    // 用户可能在 UAC 框前面犹豫一会,给足三百秒;真的挂住也要能收回来。
    private static readonly TimeSpan Timeout = TimeSpan.FromMinutes(3);

    /// <summary>用户在授权框上点了「否」。ShellExecute 取消时返回的就是这个 Win32 码。</summary>
    private const int ErrorCancelled = 1223;

    /// <summary>
    /// 跑一批写命令。已提权就本进程直接跑;没提权就起一次管理员助手,
    /// 用户确认后由它执行。整个过程在后台线程,UI 不会因为 UAC 框挂着而卡住。
    /// </summary>
    public static Task<CommandResult> RunAsync(IReadOnlyList<ElevCommand> commands)
    {
        if (commands.Count == 0)
            return Task.FromResult(new CommandResult(true, ""));

        return Task.Run(() => LocalProbe.IsElevated()
            ? Execute(commands)
            : RunElevated(commands));
    }

    /// <summary>
    /// helper 分支:参数里有 <c>--elevate-run</c> 就执行请求、写应答,并返回 true 让 App 立刻退出。
    /// 不是 helper 就返回 false,启动流程照旧。
    /// </summary>
    public static bool TryRunFromArgs(string[] args)
    {
        var at = Array.IndexOf(args, Switch);
        if (at < 0 || at + 2 >= args.Length)
            return false;

        var requestPath = args[at + 1];
        var responsePath = args[at + 2];

        ElevResponse response;
        try
        {
            var request = JsonSerializer.Deserialize<ElevRequest>(File.ReadAllText(requestPath, Encoding.UTF8));
            var result = request is null
                ? CommandResult.Fail("管理员请求是空的")
                : Execute(request.Commands);
            response = new ElevResponse { Ok = result.Ok, Output = result.Output };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
            or JsonException or NotSupportedException)
        {
            // 读不到请求也必须回一句话:主进程等着这个文件给用户看原因。
            response = new ElevResponse { Ok = false, Output = "读不到管理员请求:" + ex.Message };
        }

        try
        {
            File.WriteAllText(responsePath, JsonSerializer.Serialize(response), new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 应答写不出去就没法再补救了,主进程会按「没有回传结果」报错。
        }

        return true;
    }

    /// <summary>顺序执行,失败即停,返回最后一条的结果 —— 与不提权时逐条 Run 的语义相同。</summary>
    internal static CommandResult Execute(IReadOnlyList<ElevCommand> commands)
    {
        var last = new CommandResult(true, "");
        foreach (var command in commands)
        {
            // 只认裸命令名:带目录或 .exe 的一律拒绝,免得白名单被同名程序绕过。
            if (!AllowedTools.Contains(command.File, StringComparer.OrdinalIgnoreCase))
                return CommandResult.Fail($"管理员助手只执行 route 与 netsh,不执行「{command.File}」");

            last = HostNetwork.Run(command.File, command.Args ?? Array.Empty<string>());
            if (!last.Ok)
                return last;
        }

        return last;
    }

    private static CommandResult RunElevated(IReadOnlyList<ElevCommand> commands)
    {
        var exe = Environment.ProcessPath;
        if (string.IsNullOrEmpty(exe))
            return CommandResult.Fail("定位不到自身程序,无法请求管理员权限");

        var requestPath = Path.Combine(Path.GetTempPath(), $"talosdesk-elev-{Guid.NewGuid():N}.req.json");
        var responsePath = Path.ChangeExtension(requestPath, ".res.json");
        try
        {
            File.WriteAllText(requestPath, JsonSerializer.Serialize(new ElevRequest
            {
                Commands = commands.ToList(),
            }), new UTF8Encoding(false));

            var start = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,   // 只有 ShellExecute 认 runas
                Verb = "runas",
                Arguments = BuildArguments(exe, Assembly.GetEntryAssembly()?.Location, requestPath, responsePath),
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(start);
            if (process is null)
                return CommandResult.Fail("无法启动管理员实例");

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

            return ReadResponse(responsePath, process.ExitCode);
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == ErrorCancelled)
        {
            // 点了「否」不是失败:页面用中性颜色回显,别让人以为改坏了什么。
            return CommandResult.Denied();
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

    /// <summary>
    /// 拼 runas 启动自身用的参数。两个临时文件路径要加引号(用户名可能是中文带空格);
    /// dotnet run / dotnet TalosDesk.dll 时宿主是 dotnet.exe,程序集得自己拼在最前面。
    /// </summary>
    internal static string BuildArguments(string exe, string? entryAssembly, string requestPath,
        string responsePath)
    {
        var tail = $"{Switch} \"{requestPath}\" \"{responsePath}\"";
        return string.Equals(Path.GetFileNameWithoutExtension(exe), "dotnet", StringComparison.OrdinalIgnoreCase)
            && entryAssembly is { Length: > 0 }
                ? $"\"{entryAssembly}\" {tail}"
                : tail;
    }

    private static CommandResult ReadResponse(string path, int exitCode)
    {
        try
        {
            if (File.Exists(path)
                && JsonSerializer.Deserialize<ElevResponse>(File.ReadAllText(path, Encoding.UTF8)) is { } response)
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
            // 临时文件删不掉不影响结果,系统清临时目录时会带走。
        }
    }
}
