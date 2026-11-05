using System.Text.Json;
using TalosDesk.Sessions;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的终端操作能力。
///
/// 刻意只开三个:读屏幕、跑一条命令、看有哪些会话。
/// 每多一个工具就多一处要审的地方,文件读写、改配置这些以后按需再加。
/// </summary>
public static class TerminalTools
{
    private const string RunCommandSchema = """
        {
          "type": "object",
          "properties": {
            "command": {
              "type": "string",
              "description": "要在当前终端里执行的完整命令,单行"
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

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "run_command",
            "在当前活动的终端会话里执行一条命令,等输出稳定后返回屏幕末尾内容。",
            RunCommandSchema),
        new ToolSpec(
            "read_terminal",
            "读取当前活动终端屏幕的最后若干行,不执行任何命令。",
            ReadTerminalSchema),
        new ToolSpec(
            "list_sessions",
            "列出当前打开的所有终端会话的标题。",
            ListSessionsSchema),
    };

    public static async Task<string> ExecuteAsync(
        ToolCall call,
        Func<TerminalPane?> activePane,
        Func<IReadOnlyList<string>> sessionNames,
        CancellationToken ct)
    {
        try
        {
            using var doc = ParseArgs(call.Function.Arguments);
            var args = doc.RootElement;

            return call.Function.Name switch
            {
                "run_command" => await RunCommandAsync(args, activePane(), ct),
                "read_terminal" => ReadTerminal(args, activePane()),
                "list_sessions" => string.Join("\r\n", sessionNames()),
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

    private static async Task<string> RunCommandAsync(JsonElement args, TerminalPane? pane, CancellationToken ct)
    {
        if (pane is null)
            return "当前没有可用的终端会话";

        var command = args.TryGetProperty("command", out var value) ? value.GetString() : null;
        if (string.IsNullOrWhiteSpace(command))
            return "command 不能为空";

        var timeout = 20;
        if (args.TryGetProperty("timeout_seconds", out var t) && t.TryGetInt32(out var seconds))
            timeout = Math.Clamp(seconds, 3, 120);

        pane.Send(command + "\r");

        // 命令发出去到出第一屏之间有延迟,先给它一个起步窗口;
        // 之后按「多久没有新输出」判断收尾,这比死等固定时长准。
        await Task.Delay(600, ct);
        var deadline = DateTime.UtcNow.AddSeconds(timeout);
        while (DateTime.UtcNow < deadline)
        {
            if (DateTime.UtcNow - pane.LastOutputUtc > TimeSpan.FromMilliseconds(800))
                break;
            await Task.Delay(120, ct);
        }

        var text = pane.ScreenText(30);
        return string.IsNullOrWhiteSpace(text) ? "(没有输出)" : text;
    }

    private static string ReadTerminal(JsonElement args, TerminalPane? pane)
    {
        if (pane is null)
            return "当前没有可用的终端会话";

        var lines = 40;
        if (args.TryGetProperty("lines", out var l) && l.TryGetInt32(out var count))
            lines = Math.Clamp(count, 5, 200);

        var text = pane.ScreenText(lines);
        return string.IsNullOrWhiteSpace(text) ? "(屏幕为空)" : text;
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
