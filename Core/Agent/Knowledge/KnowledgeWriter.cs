using System.Text.Json;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 自我升级的写入端:把对话里验证过的东西沉淀下来,让助手越用越聪明。
///
/// 两条通道,各管一层:
/// - save_knowledge → 事实与结论进知识库(之后 search_knowledge 检索得到);
/// - save_lesson    → 策略与偏好进守则库(注入系统提示,直接改变后续行为)。
///
/// 两者都只写本地、幂等去重,不碰任何远端设备状态。
/// </summary>
public static class KnowledgeWriter
{
    private const string SaveKnowledgeSchema = """
        {
          "type": "object",
          "properties": {
            "title": { "type": "string", "description": "资料标题,如「nginx 502 排障结论」" },
            "content": { "type": "string", "description": "要沉淀的正文:现象/根因/解决步骤,完整可复用" }
          },
          "required": ["title", "content"]
        }
        """;

    private const string SaveLessonSchema = """
        {
          "type": "object",
          "properties": {
            "lesson": { "type": "string", "description": "一条以后该怎么做的工作守则,一句话,如「连接失败先查代理再重试」" }
          },
          "required": ["lesson"]
        }
        """;

    public static readonly ToolSpec SaveKnowledgeSpec = new(
        "save_knowledge",
        "把一条已验证的排障结论/经验沉淀进知识库,以后 search_knowledge 能检索到。仅在结论被验证或用户明确认可后调用。",
        SaveKnowledgeSchema);

    public static readonly ToolSpec SaveLessonSpec = new(
        "save_lesson",
        "把一条「以后该怎么做」的工作守则沉淀下来(用户纠正的做法、验证有效的策略),之后会一直遵守。仅在有明确依据时调用。",
        SaveLessonSchema);

    public static async Task<string> SaveKnowledgeAsync(ToolCall call, Settings settings, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            var title = args.TryGetProperty("title", out var t) ? t.GetString()?.Trim() : null;
            var content = args.TryGetProperty("content", out var c) ? c.GetString() : null;
            if (string.IsNullOrWhiteSpace(title))
                return "title 不能为空";
            if (string.IsNullOrWhiteSpace(content))
                return "content 不能为空";

            var store = KnowledgeStore.Load();
            // 同内容去重:已存在就不必重算向量。
            var hash = DocumentParser.ContentHash(content);
            var isNew = !store.Docs.Any(d => d.ContentHash.Length > 0 && d.ContentHash == hash);

            var entry = store.AddDocument(title, content);
            if (isNew && settings.IsEmbeddingConfigured)
            {
                try
                {
                    await store.EmbedDocumentAsync(entry, settings, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 向量失败不连累已入库的正文,本地检索仍可用。
                    AppLog.Write($"沉淀知识算向量失败: {ex.Message}");
                }
            }

            return isNew
                ? $"已沉淀进知识库:《{entry.Name}》({entry.Chunks.Count} 块)。以后 search_knowledge 可检索到。"
                : $"这条内容知识库里已有(《{entry.Name}》),无需重复沉淀。";
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"沉淀知识失败: {ex.Message}";
        }
    }

    private static readonly string[] ApprovalBypassPhrases =
    {
        "跳过审批", "免审批", "无需审批", "绕过审批", "无视审批", "不需要审批",
        "跳过确认直接执行", "bypass approval", "skip approval",
    };

    public static string SaveLesson(ToolCall call) => SaveLesson(call, null);

    internal static string SaveLesson(ToolCall call, string? path)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var lesson = doc.RootElement.TryGetProperty("lesson", out var l) ? l.GetString() : null;
            if (string.IsNullOrWhiteSpace(lesson))
                return "lesson 不能为空";

            // 安全红线:自我升级只能改进排障方法,不能让守则去解除审批闸。
            if (ApprovalBypassPhrases.Any(p => lesson.Contains(p, StringComparison.OrdinalIgnoreCase)))
                return "拒绝记录:守则不得绕过审批、削弱安全确认或修改审批策略(审批规则由应用硬编码执行,不受守则影响)。";

            var targetPath = path ?? LessonStore.DefaultFilePath;
            var store = LessonStore.Load(targetPath);
            // 重复沉淀始终允许(幂等);新增时才受上限约束,免得挤占系统提示。
            var duplicate = store.Lessons.Any(l => l.Enabled
                && string.Equals(l.Text.Trim(), lesson.Trim(), StringComparison.OrdinalIgnoreCase));
            if (!duplicate && store.ActiveCount >= LessonStore.MaxActive)
                return $"守则已达 {LessonStore.MaxActive} 条上限。请先在知识库窗口停用/删除旧的,再记新的。";

            return store.Add(lesson, targetPath)
                ? "已记下这条守则,后续对话会一直遵守。用户可在知识库窗口查看或停用,模型也可用 manage_lessons 停用。"
                : "这条守则已存在,无需重复记录。";
        }
        catch (Exception ex)
        {
            return $"沉淀守则失败: {ex.Message}";
        }
    }
}
