using System.Text.Json;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的终端操作能力。
///
/// 多会话:run_command / read_terminal 带 session 参数可指定任意已连接会话,
/// 不带就落在当前活动窗格。每多一个工具就多一处要审的地方,按需再加。
/// </summary>
public static class TerminalTools
{
    private const string RunCommandSchema = """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "要在终端里执行的完整命令,单行;需要 root 权限时直接写 sudo 命令,出现 sudo 密码提示会自动用该 SSH 会话保存的登录密码应答"
            },
            "session": {
              "type": "string",
              "description": "目标会话的 id 或标题(见 list_sessions);省略则在当前活动会话执行"
            },
            "timeout_seconds": {
              "type": "integer",
              "description": "等待输出的最长时间,默认 20 秒"
            }
          },
          "required": ["command"]
        }
        """;

    private const string ReadTerminalSchema = """
        {
          "type": "object",
          "properties": {
            "lines": {
              "type": "integer",
              "description": "读取最后多少行,默认 40"
            },
            "session": {
              "type": "string",
              "description": "目标会话的 id 或标题;省略则读当前活动会话"
            }
          }
        }
        """;

    private const string ListSessionsSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    private const string SendKeysSchema = """
        {
          "type": "object",
          "properties": {
            "key": {
              "type": "string",
              "enum": [
                "enter", "tab", "esc", "space", "backspace",
                "ctrl+c", "ctrl+d", "ctrl+z", "ctrl+l", "ctrl+u", "ctrl+a", "ctrl+e",
                "up", "down", "left", "right", "home", "end", "pageup", "pagedown"
              ],
              "description": "要发送的单个按键"
            },
            "repeat": {
              "type": "integer",
              "description": "重复次数 1-20,默认 1"
            },
            "session": {
              "type": "string",
              "description": "目标会话的 id 或标题(见 list_sessions);省略则用当前活动会话"
            }
          },
          "required": ["key"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "run_command",
            "在指定终端会话(SSH/Telnet/串口/本机)里执行一条命令,返回命令发出后新增的输出(含回显);提示符重现或输出沉默即收尾。需要 root 权限时直接写 sudo 命令,该 SSH 会话保存了登录密码时会在 sudo 密码提示处自动应答(密码不回显、不进上下文);不要自己猜密码或拼管道喂密码。",
            RunCommandSchema),
        new ToolSpec(
            "read_terminal",
            "读取指定终端屏幕的最后若干行,不执行任何命令。",
            ReadTerminalSchema),
        new ToolSpec(
            "list_sessions",
            "列出当前打开的所有会话:id、协议、标题、连接状态。RDP/VNC 会话标注是否可视觉操作。",
            ListSessionsSchema),
        new ToolSpec(
            "send_terminal_keys",
            "向终端会话发送单个按键(方向键/回车/Tab/Esc/PageUp/PageDown/Ctrl 组合等),适合交互式菜单、TUI 翻页、确认弹窗与网络设备分页;repeat 可连按。",
            SendKeysSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = ParseArgs(call.Function.Arguments);
            var args = doc.RootElement;
            var (pane, ssh, targetError) = ResolveTarget(args, context);
            if (targetError is not null && call.Function.Name != "list_sessions")
                return targetError;

            return call.Function.Name switch
            {
                "run_command" => await RunCommandAsync(args, pane, ssh, ct),
                "read_terminal" => ReadTerminal(args, pane),
                "list_sessions" => ListSessions(context),
                "send_terminal_keys" => await SendKeysAsync(args, pane, ct),
                _ => $"没有这个工具: {call.Function.Name}",
            };
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            // 工具出错也要回给模型,让它自己决定换条路还是收手。
            return $"工具执行失败: {ex.Message}";
        }
    }

    /// <summary>
    /// 带 session 参数就严格按它找:找不到或目标没有终端时直接报错,绝不退回活动窗格 ——
    /// 否则模型把会话 id 写错一个字,命令就会落到另一台正在干活的机器上执行。
    /// 没带 session 才用活动窗格。同时带出 SSH 参数供 sudo 密码提示内部应答,密码不交给模型。
    /// </summary>
    private static (IAgentTerminal? Pane, SshOptions? Ssh, string? Error) ResolveTarget(JsonElement args, ToolContext context)
    {
        var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
        var sessions = context.Sessions();
        if (!string.IsNullOrWhiteSpace(selector))
        {
            var target = HostSessions.Resolve(sessions, selector);
            if (target is null)
                return (null, null, $"没有这个会话: {selector}。先 list_sessions 核对会话 id 或标题,确认后再执行。");
            if (target.Terminal is null)
                return (null, null, $"会话 {target.Id}({target.Title}, {target.Protocol}) 没有终端窗格,不能执行终端命令或读屏;画面会话请用视觉工具。");
            return (target.Terminal, target.Ssh, null);
        }

        var pane = context.ActivePane();
        var ssh = pane is null ? null : sessions.FirstOrDefault(x => ReferenceEquals(x.Terminal, pane))?.Ssh;
        return (pane, ssh, null);
    }

    private static string ListSessions(ToolContext context)
    {
        var sessions = context.Sessions();
        if (sessions.Count == 0)
            return "(当前没有打开的会话)";

        var visionReady = context.Settings.IsVisionAvailable;
        var lines = sessions.Select(s =>
        {
            var state = s.Alive ? "已连接" : "已断开";
            var note = s.Remote is not null && !visionReady ? " [需配置视觉模型才能操作]" : "";
            return $"{s.Id} | {s.Protocol} | {s.Title} | {state}{note}";
        });
        return string.Join("\r\n", lines);
    }

    private static async Task<string> RunCommandAsync(JsonElement args, IAgentTerminal? pane, SshOptions? ssh, CancellationToken ct)
    {
        if (pane is null)
            return "当前没有可用的终端会话";

        var command = args.TryGetProperty("command", out var value) ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
            return "command 不能为空";

        var timeout = 20;
        if (args.TryGetProperty("timeout_seconds", out var t) && t.TryGetInt32(out var seconds))
            timeout = Math.Clamp(seconds, 3, 120);

        var sudoPassword = ssh?.Password ?? "";
        var sudoAnswered = false;

        // 增量采集:只收命令发出后新增的明文输出,长输出不丢头部;
        // 收尾靠提示符重现(TUI 等无提示符场景用沉默兜底),不再死等固定起步时长。
        // 取整屏(GetText 会夹到 Rows):窗口高时短输出只占屏幕上半,末几行是空白够不到提示符。
        var promptLine = CommandOutput.PromptLineOf(pane.ScreenText(1000));
        var sigil = CommandOutput.SigilOf(promptLine);
        var output = new CommandOutput();
        void OnText(string chunk) => output.Append(chunk);
        pane.TextWritten += OnText;
        try
        {
            pane.Send(command + "\r");
            var started = DateTime.UtcNow;
            var deadline = started.AddSeconds(timeout);
            while (DateTime.UtcNow < deadline)
            {
                await Task.Delay(80, ct);

                // sudo 在终端等密码:用该 SSH 会话保存的登录密码应答一次。
                // 密码只写进终端、不进返回值;只答一次,密码不对时不反复试错。
                if (!sudoAnswered && sudoPassword.Length > 0 && LooksLikeSudoPrompt(output.Snapshot()))
                {
                    pane.Send(sudoPassword + "\r");
                    sudoAnswered = true;
                    continue;
                }

                var quiet = DateTime.UtcNow - pane.LastOutputUtc > TimeSpan.FromMilliseconds(800);
                if (output.HasText && (output.PromptReturned(promptLine, sigil) || quiet))
                    break;
                // 一个字都没收到且沉默超过起步窗口:死会话/无回显,别空等。
                if (!output.HasText && quiet && DateTime.UtcNow - started > TimeSpan.FromSeconds(3))
                    break;
            }
        }
        finally
        {
            pane.TextWritten -= OnText;
        }

        var text = output.Snapshot().TrimEnd();
        // 钩子没收到东西(备用屏 TUI 等)退回屏幕快照。
        if (text.Length == 0)
            text = pane.ScreenText(30);

        var waitingSudo = LooksLikeSudoPrompt(text);

        // 终端若把输入回显到输出里,替换掉再返回:密码不能进模型上下文与聊天存档。
        if (sudoAnswered && sudoPassword.Length > 0)
            text = text.Replace(sudoPassword, "***");

        if (waitingSudo)
        {
            // 停在密码提示上:说清楚为什么,别让模型去猜密码或拼管道喂密码。
            var why = sudoAnswered
                ? "已用该会话保存的登录密码应答过 sudo 但仍停在提示,登录密码可能不是 sudo 密码"
                : "该会话没有保存登录密码,无法自动应答";
            text += $"\r\n(sudo 在等密码:{why})";
        }

        return string.IsNullOrWhiteSpace(text) ? "(没有输出)" : text;
    }

    /// <summary>
    /// 屏幕末尾是不是停在 sudo 的密码提示上(«[sudo] password for test:» / «[sudo] test 的密码：»)。
    /// 只看最后一行,且要求明确带 sudo 字样或中文「的密码」,避免把 ssh 等其他 Password 提示误当成 sudo。
    /// 纯函数,单独钉测试。
    /// </summary>
    internal static bool LooksLikeSudoPrompt(string? screen)
    {
        if (string.IsNullOrEmpty(screen))
            return false;

        var end = screen!.TrimEnd();
        var start = end.LastIndexOfAny(new[] { '\n', '\r' });
        var line = (start >= 0 ? end[(start + 1)..] : end).Trim();
        if (line.Length == 0 || line.Length > 200)
            return false;
        if (line[^1] is not (':' or '：'))
            return false;

        var body = line[..^1].TrimEnd();
        if (body.Length == 0)
            return false;

        return body.StartsWith("[sudo]", StringComparison.OrdinalIgnoreCase)
            || body.StartsWith("password for ", StringComparison.OrdinalIgnoreCase)
            || body.EndsWith("的密码", StringComparison.Ordinal)
            || body.EndsWith("的密碼", StringComparison.Ordinal);
    }

    private static string ReadTerminal(JsonElement args, IAgentTerminal? pane)
    {
        if (pane is null)
            return "当前没有可用的终端会话";

        var lines = 40;
        if (args.TryGetProperty("lines", out var l) && l.TryGetInt32(out var count))
            lines = Math.Clamp(count, 5, 200);

        var text = pane.ScreenText(lines);
        return string.IsNullOrWhiteSpace(text) ? "(屏幕为空)" : text;
    }

    /// <summary>
    /// 按键名 → 终端字节序列。认不得的键返回 null(不猜、不乱发)。
    /// 纯函数,单独钉测试。
    /// </summary>
    internal static string? EncodeKey(string? key)
    {
        return (key ?? "").Trim().ToLowerInvariant() switch
        {
            "enter" or "return" => "\r",
            "tab" => "\t",
            "esc" or "escape" => "\x1b",
            "space" => " ",
            "backspace" => "\x7f",
            "ctrl+c" => "\x03",
            "ctrl+d" => "\x04",
            "ctrl+z" => "\x1a",
            "ctrl+l" => "\x0c",
            "ctrl+u" => "\x15",
            "ctrl+a" => "\x01",
            "ctrl+e" => "\x05",
            "up" => "\x1b[A",
            "down" => "\x1b[B",
            "right" => "\x1b[C",
            "left" => "\x1b[D",
            "home" => "\x1b[H",
            "end" => "\x1b[F",
            "pageup" => "\x1b[5~",
            "pagedown" => "\x1b[6~",
            _ => null,
        };
    }

    private static async Task<string> SendKeysAsync(JsonElement args, IAgentTerminal? pane, CancellationToken ct)
    {
        if (pane is null)
            return "当前没有可用的终端会话";

        var key = args.TryGetProperty("key", out var k) ? k.GetString() : null;
        var seq = EncodeKey(key);
        if (seq is null)
            return $"不支持的按键: {key}。可用 enter/tab/esc/space/backspace/方向键/home/end/pageup/pagedown/ctrl+c 等。";

        var repeat = 1;
        if (args.TryGetProperty("repeat", out var r) && r.TryGetInt32(out var count))
            repeat = Math.Clamp(count, 1, 20);

        for (var i = 0; i < repeat; i++)
        {
            pane.Send(seq);
            if (i + 1 < repeat)
                await Task.Delay(120, ct);
        }

        // 给远端/TUI 一点时间把屏幕重画完,再截尾部几行确认结果。
        await Task.Delay(320, ct);
        var tail = pane.ScreenText(20).TrimEnd();
        var head = repeat == 1 ? $"已发送按键 {key}。" : $"已发送按键 {key} ×{repeat}。";
        return string.IsNullOrWhiteSpace(tail) ? head : $"{head}\r\n当前屏幕:\r\n{tail}";
    }

    private static JsonDocument ParseArgs(string json)
    {
        try
        {
            return JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
        }
        catch
        {
            return JsonDocument.Parse("{}");
        }
    }
}