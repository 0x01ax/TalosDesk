using System.Text;
using System.Text.Json;

namespace TalosDesk.Agent;

/// <summary>待办条目的状态值(与工具参数一致)。</summary>
public static class TodoStatus
{
    public const string Pending = "pending";
    public const string InProgress = "in_progress";
    public const string Completed = "completed";

    /// <summary>归一状态:认得 done/doing 这类别名,认不出的一律回待开始。</summary>
    public static string Normalize(string? status) => (status ?? "").Trim().ToLowerInvariant() switch
    {
        "completed" or "complete" or "done" => Completed,
        "in_progress" or "in-progress" or "inprogress" or "doing" or "active" => InProgress,
        _ => Pending,
    };
}

/// <summary>一条待办:随会话存档落盘,底部待办条与时间线里的待办更新卡共用。</summary>
public sealed class TodoItem
{
    public string Content { get; set; } = "";
    public string Status { get; set; } = TodoStatus.Pending;

    public bool IsCompleted => Status == TodoStatus.Completed;
    public bool IsInProgress => Status == TodoStatus.InProgress;
}

/// <summary>
/// Qoder 式任务待办工具:模型用整表覆盖维护当前任务的清单,
/// 面板据此渲染底部「待办」条与时间线里的「已更新待办」卡。
/// 只改本地界面与存档,不碰任何主机状态,审批口径等同只读。
/// </summary>
public static class TodoTools
{
    public const string Name = "update_todos";
    public const int MaxItems = 30;
    public const int MaxContentChars = 200;

    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "items": {
              "type": "array",
              "description": "完整待办清单(整表覆盖,按执行顺序排列)",
              "items": {
                "type": "object",
                "properties": {
                  "content": { "type": "string", "description": "待办内容,一句话说明要做什么" },
                  "status": { "type": "string", "enum": ["pending", "in_progress", "completed"], "description": "状态:待开始/进行中/已完成" }
                },
                "required": ["content", "status"]
              }
            }
          },
          "required": ["items"]
        }
        """;

    public static readonly ToolSpec Spec = new(
        Name,
        "维护当前任务的任务待办清单:多步任务开始前先列出步骤;每完成一步立刻更新状态(整表覆盖),不要攒到最后;给出最终答复前必须把已完成的项全部标 completed。简单问答不要用它。",
        Schema);

    /// <summary>
    /// 最终答复前清单里还有未完成项(进行中/待开始)就该催模型补一次 update_todos;
    /// 空清单与全部完成都不催。
    /// </summary>
    public static bool NeedsFinishNudge(IReadOnlyList<TodoItem> items) =>
        items.Count > 0 && items.Any(i => !i.IsCompleted);

    /// <summary>
    /// 待办收尾兜底提示:作为伪用户消息注入对话。
    /// 以 [系统] 开头,历史重画按伪用户识别,画成时间线里的一行提示而不起新轮。
    /// </summary>
    public const string FinishNudgePrompt =
        "[系统] 待办清单还有未收尾的项(进行中或待开始)。给出最终答复前先调用 update_todos 更新清单:已做完的标 completed,确实没做完的保留原状态并在答复里说明。";

    public static string Execute(ToolCall call, ToolContext context)
    {
        if (!TryParse(call.Function.Arguments, out var items, out var error))
            return "参数无效: " + error;
        context.UpdateTodos?.Invoke(items);
        return Summarize(items);
    }

    public static bool TryParse(string? json, out List<TodoItem> items, out string? error)
    {
        items = new List<TodoItem>();
        error = null;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "参数必须是 JSON 对象";
                return false;
            }
            if (!TryGetArray(root, out var array))
            {
                error = "缺少 items 数组";
                return false;
            }

            var index = 0;
            foreach (var element in array.EnumerateArray())
            {
                index++;
                if (element.ValueKind != JsonValueKind.Object)
                {
                    error = "第 " + index + " 项不是对象";
                    return false;
                }
                var content = ReadString(element, "content") ?? ReadString(element, "title") ?? ReadString(element, "text");
                if (string.IsNullOrWhiteSpace(content))
                {
                    error = "第 " + index + " 项缺少 content";
                    return false;
                }
                content = content.Trim();
                if (content.Length > MaxContentChars)
                    content = content[..MaxContentChars];

                items.Add(new TodoItem
                {
                    Content = content,
                    Status = TodoStatus.Normalize(ReadString(element, "status")),
                });
                if (items.Count >= MaxItems)
                    break;
            }
            return true;
        }
        catch (JsonException ex)
        {
            error = "JSON 解析失败: " + ex.Message;
            return false;
        }
    }

    public static string Summarize(IReadOnlyList<TodoItem> items)
    {
        if (items.Count == 0)
            return "待办已清空。";

        var done = items.Count(i => i.IsCompleted);
        var doing = items.Count(i => i.IsInProgress);
        var sb = new StringBuilder();
        sb.Append("待办已更新: ").Append(items.Count).Append(" 项,").Append(done).Append(" 项已完成");
        if (doing > 0)
            sb.Append(", ").Append(doing).Append(" 项进行中");
        sb.Append('。');
        for (var i = 0; i < items.Count; i++)
        {
            var mark = items[i].IsCompleted ? "[x]" : items[i].IsInProgress ? "[>]" : "[ ]";
            sb.Append('\n').Append(i + 1).Append(". ").Append(mark).Append(' ').Append(items[i].Content);
        }
        return sb.ToString();
    }

    private static bool TryGetArray(JsonElement root, out JsonElement array)
    {
        if (root.TryGetProperty("items", out array) && array.ValueKind == JsonValueKind.Array)
            return true;
        if (root.TryGetProperty("todos", out array) && array.ValueKind == JsonValueKind.Array)
            return true;
        array = default;
        return false;
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
