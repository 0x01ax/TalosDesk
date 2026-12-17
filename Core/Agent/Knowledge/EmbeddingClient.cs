using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// OpenAI 兼容的 /embeddings 客户端。千问 text-embedding-v3、OpenAI
/// text-embedding-3-small 等都认这个形状。分批送(一批 16 条),
/// 部分服务对单请求条数有上限。
/// </summary>
public static class EmbeddingClient
{
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(60);

    public static async Task<float[][]> EmbedAsync(Settings settings, IReadOnlyList<string> texts, CancellationToken ct)
    {
        var result = new float[texts.Count][];
        if (texts.Count == 0)
            return result;

        // 分批(16 条/批)并行送,限流 3 路 —— 部分服务对单请求条数与并发都有限。
        // 大文档入库不再一批一批干等。
        var offsets = Enumerable.Range(0, (texts.Count + 15) / 16).Select(i => i * 16);
        using var gate = new SemaphoreSlim(3);
        await Task.WhenAll(offsets.Select(offset => EmbedBatchAsync(settings, texts, offset, result, gate, ct)));

        // 缺的块补零向量,调用方按下标取不会越界。
        for (var i = 0; i < result.Length; i++)
            result[i] ??= Array.Empty<float>();
        return result;
    }

    private static async Task EmbedBatchAsync(
        Settings settings, IReadOnlyList<string> texts, int offset, float[][] result, SemaphoreSlim gate, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var batch = texts.Skip(offset).Take(16).ToList();
            var payload = new JsonObject
            {
                ["model"] = settings.EmbeddingModel,
                ["input"] = new JsonArray(batch.Select(t => (JsonNode)t).ToArray()),
            };

            var endpoint = settings.EmbeddingBaseUrl.Trim().TrimEnd('/');
            if (!endpoint.EndsWith("/embeddings", StringComparison.OrdinalIgnoreCase))
                endpoint += "/embeddings";

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json"),
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.EmbeddingApiKey);

            using var response = await ApiTransport
                .For(settings.ProxyId, FetchTimeout)
                .SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                throw new InvalidOperationException($"embedding 接口返回 {(int)response.StatusCode}: {Shorten(body)}");

            using var doc = JsonDocument.Parse(body);
            if (!doc.RootElement.TryGetProperty("data", out var data))
                throw new InvalidOperationException("embedding 返回里没有 data");

            foreach (var item in data.EnumerateArray())
            {
                var index = item.TryGetProperty("index", out var i) && i.TryGetInt32(out var iv) ? iv : 0;
                if (!item.TryGetProperty("embedding", out var embedding))
                    continue;

                var vector = new float[embedding.GetArrayLength()];
                var p = 0;
                foreach (var value in embedding.EnumerateArray())
                    vector[p++] = (float)value.GetDouble();

                if (offset + index < result.Length)
                    result[offset + index] = vector;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Shorten(string text) =>
        text.Length <= 300 ? text : text[..300] + "…";
}

/// <summary>交给模型的知识库检索工具。知识库非空时注册。</summary>
public static class KnowledgeTool
{
    private const string Schema = """
        {
          "type": "object",
          "properties": {
            "query": { "type": "string", "description": "检索问题或关键词,用资料里可能出现的说法" },
            "top_k": { "type": "integer", "description": "返回条数,默认 5" }
          },
          "required": ["query"]
        }
        """;

    public static readonly ToolSpec Spec = new(
        "search_knowledge",
        "在用户内置知识库里检索资料(运维手册/配置文档等),返回最相关的原文片段与出处。回答专业问题前先查它。想看库里收录了哪些资料用 list_knowledge,不要用本工具猜。",
        Schema);

    public static readonly ToolSpec ListSpec = new(
        "list_knowledge",
        "列出知识库收录了哪些资料(名称/块数/导入时间)。被问「你有什么资料」「知识库里有什么」时用它列全,不要用 search_knowledge 以偏概全。",
        """{ "type": "object", "properties": {} }""");

    public static async Task<string> ExecuteAsync(ToolCall call, Settings settings, CancellationToken ct)
    {
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(call.Function.Arguments)
                ? "{}"
                : call.Function.Arguments);
            var args = doc.RootElement;

            var query = args.TryGetProperty("query", out var q) ? q.GetString() : null;
            if (string.IsNullOrWhiteSpace(query))
                return "query 不能为空";

            var topK = 5;
            if (args.TryGetProperty("top_k", out var k) && k.TryGetInt32(out var kv))
                topK = Math.Clamp(kv, 1, 10);

            var store = KnowledgeStore.LoadShared();
            var hits = await store.SearchAsync(query!, settings, topK, ct);
            // 结果头部附库全貌:否则 topK 集中在一篇时,模型会误以为库里只有这一篇。
            var summary = LibrarySummary(store);
            if (hits.Count == 0)
                return "(知识库里没有相关内容)\n" + summary;

            var body = string.Join("\n\n", hits.Select((h, i) =>
                $"[{i + 1}] 出处: {h.DocName} 第{h.ChunkIndex + 1}块\n{h.Text}"));
            return summary + "\n\n" + body;
        }
        catch (OperationCanceledException)
        {
            return "已取消";
        }
        catch (Exception ex)
        {
            return $"知识库检索失败: {ex.Message}";
        }
    }

    /// <summary>list_knowledge:列出全部资料,让模型能如实回答「库里有什么」。</summary>
    public static string ListDocuments() => ListDocuments(KnowledgeStore.LoadShared());

    internal static string ListDocuments(KnowledgeStore store)
    {
        if (store.Docs.Count == 0)
            return "(知识库是空的,还没导入任何资料)";

        var sb = new StringBuilder();
        sb.AppendLine($"知识库共 {store.Docs.Count} 份资料 / {store.ChunkCount} 块:");
        for (var i = 0; i < store.Docs.Count; i++)
        {
            var d = store.Docs[i];
            sb.AppendLine($"{i + 1}. {d.Name} —— {d.Chunks.Count} 块,导于 {d.AddedUtc.ToLocalTime():yyyy-MM-dd HH:mm}");
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>库全貌一行:数量 + 资料名(截断)。附在检索结果前,防模型以偏概全。</summary>
    internal static string LibrarySummary(KnowledgeStore store)
    {
        if (store.Docs.Count == 0)
            return "[知识库是空的]";
        var names = store.Docs.Select(d => ShortName(d.Name)).ToList();
        var shown = string.Join("、", names.Take(10));
        var more = store.Docs.Count > 10 ? $" 等 {store.Docs.Count} 份" : "";
        return $"[库内共 {store.Docs.Count} 份资料: {shown}{more}]";
    }

    private static string ShortName(string name) => name.Length <= 24 ? name : name[..24] + "…";
}