using System.Text.Json;
using TalosDesk.Agent.Knowledge;

namespace TalosDesk.Agent;

/// <summary>
/// 守则的回滚开关:让模型能查看、停用、重新启用自己沉淀的守则。
/// 自我升级会犯错 —— 错误守则一旦注入系统提示,必须能按 id 精准撤回,而不是再叠一条相反守则。
/// </summary>
public static class LessonTools
{
    private const string ManageSchema = """
        {
          "type": "object",
          "properties": {
            "action": {
              "type": "string",
              "enum": ["list", "disable", "enable"],
              "description": "list 列出全部守则(含 id 与启停状态);disable 停用某条;enable 重新启用某条"
            },
            "id": {
              "type": "string",
              "description": "守则 id 或完整守则原文;action 为 disable/enable 时必填,list 时忽略"
            }
          },
          "required": ["action"]
        }
        """;

    public static readonly ToolSpec ManageSpec = new(
        "manage_lessons",
        "管理已沉淀的行为守则:action=list 查看全部守则的 id 与启停状态,disable 停用(最轻的行为回滚),enable 恢复启用。" +
        "发现某条守则导致误判或行为异常时先用 list 找到 id 再 disable。",
        ManageSchema);

    public static string Execute(ToolCall call, string? path = null)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;
            var action = args.TryGetProperty("action", out var a) ? a.GetString()?.Trim().ToLowerInvariant() : null;
            var targetPath = path ?? LessonStore.DefaultFilePath;

            if (action == "list")
            {
                var store = LessonStore.Load(targetPath);
                if (store.Lessons.Count == 0)
                    return "当前还没有沉淀任何行为守则。";
                return string.Join("\r\n", store.Lessons.Select(l =>
                    $"{l.Id} | {(l.Enabled ? "启用中" : "已停用")} | {l.Text}"));
            }

            if (action is not ("disable" or "enable"))
                return JsonSerializer.Serialize(new { ok = false, error = "action 只能是 list、disable 或 enable。" }, AgentToolJson.Options);

            var selector = args.TryGetProperty("id", out var idProp) ? idProp.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(selector))
                return JsonSerializer.Serialize(new { ok = false, error = "disable/enable 必须传 id(action=list 可查看 id)。" }, AgentToolJson.Options);

            var enable = action == "enable";
            var current = LessonStore.Load(targetPath);
            var result = current.SetEnabledBySelector(selector, enable, targetPath);
            if (result == LessonUpdateResult.NotFound)
            {
                return JsonSerializer.Serialize(new
                {
                    ok = false,
                    error = $"没有找到 id 或原文为「{selector}」的守则。先 action=list 核对 id。",
                }, AgentToolJson.Options);
            }

            // Save 内部出错只记日志,回读落盘结果确认真的生效再报 ok=true。
            var persisted = LessonStore.Load(targetPath).Lessons.FirstOrDefault(l =>
                l.Id.Equals(selector, StringComparison.OrdinalIgnoreCase)
                || l.Text.Equals(selector, StringComparison.Ordinal));
            var ok = persisted is not null && persisted.Enabled == enable;
            return JsonSerializer.Serialize(new
            {
                ok,
                id = persisted?.Id ?? selector,
                enabled = persisted?.Enabled ?? enable,
                message = ok
                    ? (enable ? "已重新启用该守则,下一条系统提示生效。" : "已停用该守则,后续系统提示不再注入。")
                    : "落盘未生效,请检查 lessons.json 是否可写。",
            }, AgentToolJson.Options);
        }
        catch (Exception ex)
        {
            return JsonSerializer.Serialize(new { ok = false, error = ex.Message }, AgentToolJson.Options);
        }
    }
}
