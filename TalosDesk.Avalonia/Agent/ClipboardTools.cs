using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using TalosDesk.Remote;

namespace TalosDesk.Agent;

/// <summary>
/// 交给模型的剪贴板能力:本机剪贴板读写 + 向指定远程会话推送文本。
/// 对齐 WPF 壳 Agent/ClipboardTools。
///
/// 【与剪贴板桥的关系】主窗口的 HostClipboard 盯着本机剪贴板:内容一变就推给
/// 当前活动的那格远程会话。所以 set_clipboard 之后活动远程会话自然收到 ——
/// 工具不另建一条同步路,免得和桥打架。
///
/// 剪贴板 API 只认 UI 线程,工具在后台线程跑,一律经 Dispatcher 切过去。
/// </summary>
internal static class ClipboardTools
{
    /// <summary>面板构造时注入:取当前窗口的 TopLevel(剪贴板挂在它身上)。</summary>
    public static Func<TopLevel?>? TopLevelProvider { get; set; }

    private const string GetSchema = """
        {
          "type": "object",
          "properties": {}
        }
        """;

    private static readonly string SetSchema = $$"""
        {
          "type": "object",
          "properties": {
            "text": { "type": "string", "description": {{ToolSpec.Quote("要放进本机剪贴板的文本")}} }
          },
          "required": ["text"]
        }
        """;

    private static readonly string RemoteSetSchema = $$"""
        {
          "type": "object",
          "properties": {
            "session": { "type": "string", "description": {{ToolSpec.Quote("RDP/VNC 会话的 id 或标题")}} },
            "text": { "type": "string", "description": {{ToolSpec.Quote("要交给该远程会话剪贴板的文本(远端粘贴时用它)")}} }
          },
          "required": ["session", "text"]
        }
        """;

    public static readonly IReadOnlyList<ToolSpec> Specs = new[]
    {
        new ToolSpec(
            "get_clipboard",
            Loc.T("读本机剪贴板:文本与文件清单。RDP 远端复制的内容会同步到这里,读它等于读远端剪贴板。"),
            GetSchema),
        new ToolSpec(
            "set_clipboard",
            Loc.T("写本机剪贴板文本;当前活动的远程会话会自动收到(剪贴板桥)。"),
            SetSchema),
        new ToolSpec(
            "remote_set_clipboard",
            Loc.T("把文本直接交给指定 RDP/VNC 会话的剪贴板(不动本机剪贴板),供远端粘贴。VNC 无剪贴板通道时会如实告知。"),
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
                "get_clipboard" => await OnUiAsync(GetAsync),
                "set_clipboard" => await OnUiAsync(() => SetAsync(args)),
                "remote_set_clipboard" => RemoteSet(args, context),
                _ => Loc.T($"没有这个工具: {call.Function.Name}"),
            };
        }
        catch (Exception ex)
        {
            return Loc.T($"剪贴板操作失败: {ex.Message}");
        }
    }

    /// <summary>把异步剪贴板操作排到 UI 线程,并等它做完(后台线程调用)。</summary>
    private static Task<string> OnUiAsync(Func<Task<string>> work)
    {
        var dispatcher = Dispatcher.UIThread;
        return dispatcher.CheckAccess() ? work() : dispatcher.InvokeAsync(work);
    }

    private static async Task<string> GetAsync()
    {
        var clipboard = TopLevelProvider?.Invoke()?.Clipboard;
        if (clipboard is null)
            return Loc.T("(剪贴板不可用)");

        var parts = new List<string>();

        var text = await clipboard.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text))
            parts.Add(text.Length == 0 ? Loc.T("(文本为空)") : text);

        if (clipboard.TryGetFilesAsync() is { } filesTask)
        {
            var files = await filesTask;
            if (files is not null)
            {
                var paths = files.Select(f => f.TryGetLocalPath() ?? f.Name).ToList();
                if (paths.Count > 0)
                    parts.Add(Loc.T($"[文件 {paths.Count} 个]\r\n") + string.Join("\r\n", paths));
            }
        }

        return parts.Count == 0 ? Loc.T("(剪贴板是空的)") : string.Join("\r\n", parts);
    }

    private static async Task<string> SetAsync(JsonElement args)
    {
        var text = args.TryGetProperty("text", out var t) ? t.GetString() : null;
        if (text is null)
            return Loc.T("text 不能为空(要清空剪贴板请传空串)。");

        var clipboard = TopLevelProvider?.Invoke()?.Clipboard;
        if (clipboard is null)
            return Loc.T("(剪贴板不可用)");

        await clipboard.SetTextAsync(text);
        return Loc.T($"已写入本机剪贴板({text.Length} 字符)。活动远程会话会经剪贴板桥收到。");
    }

    private static string RemoteSet(JsonElement args, ToolContext context)
    {
        var selector = args.TryGetProperty("session", out var s) ? s.GetString() : null;
        var session = HostSessions.Resolve(context.Sessions(), selector);
        // 工具层只面 IAgentRemote,这里要的是窗格自己的剪贴板入口。
        if (session?.Remote is not RemotePane pane)
            return Loc.T($"没有这个 RDP/VNC 会话: {selector ?? Loc.T("(未指定)")}");
        if (!pane.IsAlive)
            return Loc.T("该远程会话已断开");

        var text = args.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";
        pane.RunOnUi(() => pane.SendLocalClipboardText(text));
        return Loc.T($"已把 {text.Length} 字符交给 {session.Title} 的剪贴板。");
    }
}
