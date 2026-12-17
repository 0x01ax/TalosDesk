using System.Text.Json;
using System.Windows;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的剪贴板能力:本机剪贴板读写 + 向指定远程会话推送文本。
///
/// 【与剪贴板桥的关系】主窗口的 HostClipboard 盯着本机剪贴板:内容一变就推给
/// 当前活动的那格远程会话;RDP 远端复制也会写回本机剪贴板。所以 set_clipboard
/// 之后活动远程会话自然收到,get_clipboard 也能读到远端刚复制的内容 ——
/// 工具不另建一条同步路,免得和桥打架(两份剪贴板互相覆写)。
/// remote_set_clipboard 是例外:用户明确要推给「某一格」而非活动格时才用它。
///
/// 剪贴板 API 只认 STA UI 线程,工具在后台线程跑,一律经 Dispatcher 切过去。
/// </summary>
public static class ClipboardTools
{
    private const string GetSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    private const string SetSchema = """
        {
          "type": "object",
          "properties": {
            "text": { "type": "string", "description": "要放进本机剪贴板的文本" }
          },
          "required": ["text"]
        }
        """;

    private const string RemoteSetSchema = """
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": "RDP/VNC 会话的 id 或标题" },
            "text": { "type": "string", "description": "要交给该远程会话剪贴板的文本(远端粘贴时用它)" }
          },
          "required": ["session", "text"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "get_clipboard",
            "读本机剪贴板:文本与文件清单。RDP 远端复制的内容会同步到这里,读它等于读远端剪贴板。",
            GetSchema),
        new ToolSpec(
            "set_clipboard",
            "写本机剪贴板文本;当前活动的远程会话会自动收到(剪贴板桥)。",
            SetSchema),
        new ToolSpec(
            "remote_set_clipboard",
            "把文本直接交给指定 RDP/VNC 会话的剪贴板(不动本机剪贴板),供远端粘贴。VNC 无剪贴板通道时会如实告知。",
            RemoteSetSchema),
    };

    public static async Task<string> ExecuteAsync(ToolCall call, ToolContext context, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            return call.Function.Name switch
            {
                "get_clipboard" => await Application.Current.Dispatcher.InvokeAsync(Get).Task,
                "set_clipboard" => await Application.Current.Dispatcher.InvokeAsync(() => Set(args)).Task,
                "remote_set_clipboard" => RemoteSet(args, context),
                _ => $"没有这个工具: {call.Function.Name}",
            };
        }
        catch (Exception ex)
        {
            return $"剪贴板操作失败: {ex.Message}";
        }
    }

    private static string Get()
    {
        var parts = new List<string>();
        if (Clipboard.ContainsText())
        {
            var text = Clipboard.GetText();
            parts.Add(text.Length == 0 ? "(文本为空)" : text);
        }

        if (Clipboard.ContainsFileDropList())
        {
            var files = Clipboard.GetFileDropList();
            parts.Add($"[文件 {files.Count} 个]\r\n" + string.Join("\r\n", files.Cast<string>()));
        }

        return parts.Count == 0 ? "(剪贴板是空的)" : string.Join("\r\n", parts);
    }

    private static string Set(JsonElement args)
    {
        var text = args.TryGetProperty("text", out var t) ? t.GetString() : null;
        if (text is null)
            return "text 不能为空(要清空剪贴板请传空串)。";

        Clipboard.SetText(text);
        return $"已写入本机剪贴板({text.Length} 字符)。活动远程会话会经剪贴板桥收到。";
    }

    private static string RemoteSet(JsonElement args, ToolContext context)
    {
        var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
        var session = HostSessions.Resolve(context.Sessions(), selector);
        // 工具层只面 IAgentRemote,这里要的是窗格自己的剪贴板入口与它的 Dispatcher。
        if (session?.Remote is not TalosDesk.Remote.RemotePane pane)
            return $"没有这个 RDP/VNC 会话: {selector ?? "(未指定)"}";
        if (!pane.IsAlive)
            return "该远程会话已断开";

        var text = args.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        pane.Dispatcher.Invoke(() => pane.SendLocalClipboardText(text));
        return $"已把 {text.Length} 字符交给 {session.Title} 的剪贴板。";
    }
}