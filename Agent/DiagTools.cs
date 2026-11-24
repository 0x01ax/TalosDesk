using System.IO;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的自检能力:读应用日志尾部、报应用自身状态。
///
/// 排查「连不上 / 画面不动 / 转发失败」时,日志是唯一现场 ——
/// 没有这个工具模型只能让用户自己去翻文件再贴回来,一轮变三轮。
/// 只读,任何审批档都放行;日志里若有凭据痕迹也是密文/掩码,不回明文。
/// </summary>
public static class DiagTools
{
    private const string LogSchema = """
        {
          "type": "object",
          "properties": {
            "lines": { "type": "integer", "description": "读日志最后多少行,默认 80,最多 500" },
            "keyword": { "type": "string", "description": "只保留含该词的行(如「转发」「上屏」「VNC」),省略不过滤" }
          }
        }
        """;

    private const string InfoSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "read_app_log",
            "读 TalosDesk 运行日志(desktop.log)尾部若干行,可按关键词过滤。排查连接/画面/转发异常时先看它。",
            LogSchema),
        new ToolSpec(
            "app_info",
            "报应用自身状态:版本、安装路径、主机/会话/转发数量、当前模型与审批档、视觉是否可用。不含任何密钥。",
            InfoSchema),
    };

    public static Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            return Task.FromResult(call.Function.Name switch
            {
                "read_app_log" => ReadLog(args),
                "app_info" => Info(context),
                _ => $"没有这个工具: {call.Function.Name}",
            });
        }
        catch (Exception ex)
        {
            return Task.FromResult($"自检操作失败: {ex.Message}");
        }
    }

    private static string ReadLog(JsonElement args)
    {
        var lines = 80;
        if (args.TryGetProperty("lines", out var l) && l.TryGetInt32(out var count))
            lines = Math.Clamp(count, 10, 500);
        var keyword = args.TryGetProperty("keyword", out var k) ? k.GetString()?.Trim() : null;

        var path = AppLog.FilePath;
        if (!File.Exists(path))
            return "(还没有日志文件)";

        // 日志正被后台线程追加写:共享读 + 从尾部取,别独占也别全量读大文件。
        var tail = new List<string>();
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var reader = new StreamReader(fs, Encoding.UTF8))
        {
            string? line;
            while ((line = reader.ReadLine()) is not null)
            {
                if (string.IsNullOrEmpty(keyword)
                    || line.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                    tail.Add(line);
                if (tail.Count > lines)
                    tail.RemoveAt(0);
            }
        }

        return tail.Count == 0 ? "(没有匹配的日志行)" : string.Join("\r\n", tail);
    }

    private static string Info(ToolContext context)
    {
        var version = System.Diagnostics.FileVersionInfo
            .GetVersionInfo(Environment.ProcessPath ?? "").ProductVersion ?? "(未知)";
        var sessions = context.Sessions();
        var running = Hosts.ForwardStore.Instance.Rules
            .Count(r => Hosts.ForwardRunner.Instance.Status(r.Id).State == Hosts.ForwardState.Running);
        var ep = context.Settings.ActiveEndpoint();

        return string.Join("\r\n", new[]
        {
            $"版本: {version}",
            $"日志: {AppLog.FilePath}",
            $"主机清单: {Hosts.DeviceStore.Instance.Devices.Count} 台",
            $"开着会话: {sessions.Count} 个(连着 {sessions.Count(s => s.Alive)} 个)",
            $"转发规则: {Hosts.ForwardStore.Instance.Rules.Count} 条(运行中 {running} 条)",
            $"当前模型: {ep.Model}",
            $"审批档: {context.Settings.ApprovalMode}",
            $"视觉可用: {(context.Settings.IsVisionAvailable ? "是" : "否(画面工具未注册)")}",
        });
    }
}