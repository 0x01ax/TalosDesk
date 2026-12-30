using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Hosts;
using TalosDesk.Ssh;

namespace TalosDesk.Agent;

/// <summary>工具结果共用的 JSON 序列化口径:中文不转义,字段 camelCase,便于模型直接读。</summary>
internal static class AgentToolJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = false,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

/// <summary>
/// 非交互 exec 执行器:给模型一条不被终端提示符与屏幕抓取绑架的通用执行通道。
///
/// 与 run_command 的分工:
/// - exec_command 走自研 SshCommand exec 通道,拿真实退出码、干净输出与超时取消,支持多行脚本;
///   适合独立诊断、交叉验证内置工具结论、执行「备份→修改→验证→回滚」脚本。
/// - run_command 保留给交互式 TUI、网络设备(常拒绝 exec 通道)、分页与 sudo 提示应答。
///
/// 会话选择严格匹配:显式 session 找不到时失败关闭,绝不退回活动窗格在错误的机器上执行。
/// </summary>
public static class ExecTools
{
    public const string Name = "exec_command";

    private const string ExecSchema = """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "要执行的 shell 命令或多行脚本;支持换行,不需要交互输入"
            },
            "session": {
              "type": "string",
              "description": "目标 SSH 会话的 id 或标题(见 list_sessions);省略时取当前活动窗格所属的 SSH 会话"
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "总超时秒数,默认 30,范围 3-300;超时返回 timeout 而不是假装执行完",
              "minimum": 3,
              "maximum": 300
            },
            "max_output_chars": {
              "type": "integer",
              "description": "返回输出的最大字符数(留头留尾截断),默认 16000,范围 2000-64000",
              "minimum": 2000,
              "maximum": 64000
            }
          },
          "required": ["command"]
        }
        """;

    public static readonly ToolSpec Spec = new(
        Name,
        "在非交互 SSH exec 通道执行命令或多行脚本(自研 SSH 栈,不走系统 ssh),返回结构化 JSON(ok/exit_code/error_kind/output/hint)与真实退出码。" +
        "适合深度排障、交叉验证其他工具结论、运行带备份与回滚的脚本。" +
        "仅支持 SSH 会话;网络设备不支持 exec、TUI/分页/交互确认等场景改用 run_command。",
        ExecSchema);

    /// <summary>可注入的执行委托:测试不依赖真机 SSH,生产默认走 SshCommand。</summary>
    public static async Task<string> ExecuteAsync(
        ToolCall call,
        ToolContext context,
        CancellationToken ct,
        Func<SshConnectOptions, string, int, CancellationToken, Task<(string Output, int ExitCode)>>? runner = null)
    {
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
        }
        catch (Exception ex)
        {
            return Fail("invalid_arguments", $"参数 JSON 无效: {ex.Message}");
        }

        using (doc)
        {
            var args = doc.RootElement;
            if (args.ValueKind != JsonValueKind.Object)
                return Fail("invalid_arguments", "参数必须是 JSON 对象。");

            var command = args.TryGetProperty("command", out var c) ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(command))
                return Fail("invalid_arguments", "command 不能为空。");

            var sessions = context.Sessions();
            var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
            HostSession? session;
            if (!string.IsNullOrWhiteSpace(selector))
            {
                session = HostSessions.Resolve(sessions, selector);
                if (session is null)
                    return Fail("session_not_found", $"没有这个会话: {selector}。先用 list_sessions 核对会话 id 或标题。");
            }
            else
            {
                var active = context.ActivePane();
                session = active is null
                    ? null
                    : sessions.FirstOrDefault(x => ReferenceEquals(x.Terminal, active));
                if (session is null)
                    return Fail("session_not_found", "当前活动窗格不属于任何已打开会话,请显式传 session 参数。");
            }

            if (session.Ssh is null)
            {
                return Fail("not_ssh_session",
                    $"会话 {session.Id}({session.Title}, {session.Protocol}) 不是 SSH 会话,没有非交互 exec 通道。",
                    session.Terminal is not null
                        ? "交互式终端/Telnet/串口改用 run_command;网络设备拒绝 exec 时也用 run_command + send_terminal_keys。"
                        : "画面类会话请用 remote_screenshot/remote_click 等视觉工具。");
            }

            var timeoutSeconds = 30;
            if (args.TryGetProperty("timeout_seconds", out var t) && t.TryGetInt32(out var ts))
                timeoutSeconds = Math.Clamp(ts, 3, 300);
            var timeoutMs = timeoutSeconds * 1000;

            var maxChars = 16000;
            if (args.TryGetProperty("max_output_chars", out var m) && m.TryGetInt32(out var mc))
                maxChars = Math.Clamp(mc, 2000, 64000);

            // interactive:false 不带 HostKeyAcceptor,与 SFTP 的 Agent 无交互指纹口径一致。
            var options = session.Ssh.ToConnectOptions(interactive: false);
            runner ??= static (o, cmd, ms, token) =>
                Task.Run(() => SshCommand.RunWithExitCode(o, cmd, ms, token), token);

            try
            {
                var (output, exitCode) = await runner(options, command, timeoutMs, ct).ConfigureAwait(false);
                var clean = CapOutput(Redact(output, session.Ssh), maxChars);
                if (exitCode == 0)
                {
                    return JsonSerializer.Serialize(new
                    {
                        ok = true,
                        exit_code = 0,
                        session = session.Id,
                        output = clean,
                    }, AgentToolJson.Options);
                }

                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    exit_code = exitCode,
                    error_kind = "nonzero_exit",
                    session = session.Id,
                    output = clean,
                    hint = "命令已执行但退出码非 0:先看 output 里的错误信息,修正后重跑;不要忽略非零退出码继续改配置。",
                }, AgentToolJson.Options);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return Fail("canceled", "执行已被取消(用户停止或会话结束)。");
            }
            catch (SshException ex)
            {
                var msg = Redact(ex.Message, session.Ssh);
                if (msg.Contains("超时", StringComparison.Ordinal) || msg.Contains("timeout", StringComparison.OrdinalIgnoreCase))
                    return Fail("timeout", msg, "命令超时未结束:远端进程可能还在跑或卡在读输入。先加大 timeout_seconds 或改用不阻塞的探测命令确认状态。");
                if (msg.Contains("exec", StringComparison.OrdinalIgnoreCase)
                    && (msg.Contains("通道", StringComparison.Ordinal) || msg.Contains("channel", StringComparison.OrdinalIgnoreCase)))
                    return Fail("exec_unsupported", msg, "这台设备不接受非交互 exec 通道,改用 run_command 在终端会话里执行,分页/菜单配合 send_terminal_keys。");
                return Fail("exec_failed", msg, "检查 SSH 会话是否已断开(list_sessions);断开后用 connect_session 重连,或在已有终端上 run_command 验证。");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return Fail("exec_failed", Redact(ex.Message, session.Ssh));
            }
        }
    }

    private static string Fail(string kind, string error, string? hint = null) =>
        JsonSerializer.Serialize(new { ok = false, error_kind = kind, error, hint }, AgentToolJson.Options);

    internal static string Redact(string? text, SshOptions? ssh)
    {
        if (string.IsNullOrEmpty(text) || ssh is null)
            return text ?? "";

        var result = text;
        foreach (var secret in new[] { ssh.Password, ssh.KeyPassphrase })
        {
            if (!string.IsNullOrEmpty(secret) && secret.Length >= 3)
                result = result.Replace(secret, "***", StringComparison.Ordinal);
        }
        return result;
    }

    /// <summary>留头留尾截断:报错常出现在末尾,上下文常在开头,砍掉中间最不伤判断。</summary>
    internal static string CapOutput(string? text, int maxChars)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= maxChars)
            return text ?? "";

        var headChars = Math.Max(1, maxChars / 2);
        var tailChars = Math.Max(1, maxChars - headChars - 40);
        var omitted = text.Length - headChars - tailChars;
        var marker = $"\n…(中间省略 {omitted} 字符)…\n";
        var budget = Math.Max(2, maxChars - marker.Length);
        headChars = budget * 3 / 4;
        tailChars = Math.Max(1, budget - headChars);
        return text[..headChars] + marker + text[^tailChars..];
    }
}
