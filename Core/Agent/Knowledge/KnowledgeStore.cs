using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.Agent.Knowledge;

/// <summary>入库的一份资料:原文已分块,块是检索的最小单位。</summary>
public sealed class KnowledgeDoc
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public DateTime AddedUtc { get; set; }
    public List<string> Chunks { get; set; } = new();

    /// <summary>原文内容指纹(SHA256)。重复导入同内容时靠它幂等去重。</summary>
    public string ContentHash { get; set; } = "";
}

/// <summary>一条命中:出处 + 块文本 + 分数。</summary>
public sealed record KnowledgeHit(string DocName, int ChunkIndex, string Text, double Score);

/// <summary>
/// 知识库:本地 BM25 为主,选配 embedding 后升级为混合检索。
///
/// 存储 %APPDATA%\TalosDesk\knowledge\default\:docs.json(分块正文)+
/// vectors.json(可选向量)。索引在内存里按需重建 —— 运维资料库体量小,
/// 不值得引一个嵌入式数据库。
/// </summary>
public sealed class KnowledgeStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // 向量文件不缩进:上千维 float 逐个换行缩进能把文件撑大几倍,
    // 读写都慢。正文 docs.json 保留缩进方便人看。
    private static readonly JsonSerializerOptions VectorJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };

    // internal set:单测直接注入内存数据,不碰用户目录里的那份库。
    public List<KnowledgeDoc> Docs { get; internal set; } = new();

    /// <summary>块向量。键 = docId:块序号。没配 embedding 时为空。</summary>
    public Dictionary<string, float[]> Vectors { get; internal set; } = new();

    private Bm25Index? _index;
    private readonly object _indexGate = new();

    public static string Root => Path.Combine(Settings.Directory, "knowledge", "default");

    private static string DocsPath => Path.Combine(Root, "docs.json");
    private static string VectorsPath => Path.Combine(Root, "vectors.json");

    public static KnowledgeStore Load()
    {
        var store = new KnowledgeStore();
        try
        {
            if (File.Exists(DocsPath))
                store.Docs = JsonSerializer.Deserialize<List<KnowledgeDoc>>(File.ReadAllText(DocsPath), JsonOptions) ?? new();
            if (File.Exists(VectorsPath))
                store.Vectors = JsonSerializer.Deserialize<Dictionary<string, float[]>>(File.ReadAllText(VectorsPath), JsonOptions) ?? new();
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取知识库失败: {ex.Message}");
        }
        return store;
    }

    // ---- 进程级共享缓存(检索是高频路径) ----
    private static KnowledgeStore? _shared;
    private static DateTime _sharedStamp;
    private static readonly object SharedGate = new();

    /// <summary>
    /// 检索用的共享实例:按文件最后写入时间失效,BM25 索引随实例复用 ——
    /// 每轮 search_knowledge 不再全量读盘 + 重建索引。
    /// 只读检索走这里;写入请用 <see cref="Load"/> 独立实例(写盘会失效缓存)。
    /// </summary>
    public static KnowledgeStore LoadShared()
    {
        var docs = StampOf(DocsPath);
        var vectors = StampOf(VectorsPath);
        var latest = docs > vectors ? docs : vectors;
        lock (SharedGate)
        {
            if (_shared is not null && _sharedStamp == latest)
                return _shared;
            var store = Load();
            _shared = store;
            _sharedStamp = latest;
            return store;
        }
    }

    private static DateTime StampOf(string path) =>
        File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;

    private static void InvalidateShared()
    {
        lock (SharedGate) { _shared = null; _sharedStamp = DateTime.MinValue; }
    }

    /// <summary>有没有资料(工具注册用,不加载全文)。</summary>
    public static bool HasDocuments() => HasDocuments(DocsPath);

    /// <summary>路径重载:单测落临时文件,不碰用户真实知识库。</summary>
    internal static bool HasDocuments(string docsPath)
    {
        try
        {
            if (!File.Exists(docsPath))
                return false;

            // 每轮对话都会问一次,不能整文件读:docs.json 可能几 MB。
            // 首份资料的 id 就在文件开头,读前 8KB 足够判定。
            using var stream = File.OpenRead(docsPath);
            var buffer = new byte[8192];
            var read = stream.Read(buffer, 0, buffer.Length);
            return Encoding.UTF8.GetString(buffer, 0, read).Contains("\"id\"", StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    public void Save() => Save(Root);

    /// <summary>路径重载:单测落临时目录,不碰用户真实知识库。</summary>
    internal void Save(string root)
    {
        try
        {
            Directory.CreateDirectory(root);
            AtomicWrite(Path.Combine(root, "docs.json"), JsonSerializer.Serialize(Docs, JsonOptions));
            AtomicWrite(Path.Combine(root, "vectors.json"), JsonSerializer.Serialize(Vectors, VectorJsonOptions));
            // 写到了真实库 → 共享缓存下次重读,新资料才能被后续检索命中。
            if (string.Equals(Path.GetFullPath(root), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase))
                InvalidateShared();
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存知识库失败: {ex.Message}");
        }
    }

    /// <summary>先落临时文件再改名:崩溃不会留半截 JSON 毁掉整库。</summary>
    private static void AtomicWrite(string path, string text)
    {
        var tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, text);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            throw;
        }
    }

    public KnowledgeDoc AddDocument(string name, string text) => AddDocument(name, text, Root);

    /// <summary>路径重载:单测落临时目录,不碰用户真实知识库。</summary>
    internal KnowledgeDoc AddDocument(string name, string text, string root)
    {
        // 同内容重复导入:幂等返回已有那份,不堆第二份、不重算向量。
        var hash = DocumentParser.ContentHash(text);
        var existing = Docs.FirstOrDefault(d => d.ContentHash.Length > 0 && d.ContentHash == hash);
        if (existing is not null)
            return existing;

        var doc = new KnowledgeDoc
        {
            Id = Guid.NewGuid().ToString("N")[..12],
            Name = name,
            AddedUtc = DateTime.UtcNow,
            Chunks = Chunker.Split(text).ToList(),
            ContentHash = hash,
        };
        Docs.Add(doc);
        _index = null;
        Save(root);
        return doc;
    }

    public void RemoveDocument(string id)
    {
        Docs.RemoveAll(d => d.Id == id);
        foreach (var key in Vectors.Keys.Where(k => k.StartsWith(id + ":", StringComparison.Ordinal)).ToList())
            Vectors.Remove(key);
        _index = null;
        Save();
    }

    public void Clear()
    {
        Docs.Clear();
        Vectors.Clear();
        _index = null;
        Save();
    }

    public int ChunkCount => Docs.Sum(d => d.Chunks.Count);

    // ---- 检索 ----

    /// <summary>纯本地 BM25。离线可用,零 API 费用。</summary>
    public IReadOnlyList<KnowledgeHit> SearchBm25(string query, int topK = 5)
    {
        if (Docs.Count == 0)
            return Array.Empty<KnowledgeHit>();

        // 共享实例会被多个检索线程并发用:索引构建加锁,建好后 _entries 只读可并行打分。
        if (_index is null)
        {
            lock (_indexGate) { _index ??= Bm25Index.Build(Docs); }
        }
        var index = _index;
        var tokens = Chunker.Tokenize(query).ToList();
        // 同义说法扩展:跨语言/跨叫法召回(「重启」也命中 reboot)。只增不改,原查询词照常打分。
        foreach (var extra in Synonyms.Expand(query))
            tokens.AddRange(Chunker.Tokenize(extra));
        if (tokens.Count == 0)
            return Array.Empty<KnowledgeHit>();

        return index.Score(tokens)
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score)
            .Take(topK)
            .ToList();
    }

    /// <summary>
    /// 混合检索:BM25 归一化 + 向量余弦各占一半。
    /// 没配 embedding 或向量缺失时自动退回纯 BM25 —— 本地永远兜底。
    /// </summary>
    public async Task<IReadOnlyList<KnowledgeHit>> SearchAsync(
        string query, Settings settings, int topK, CancellationToken ct)
    {
        var local = SearchBm25(query, Math.Max(topK * 3, 15));
        if (!settings.IsEmbeddingConfigured || Vectors.Count == 0 || local.Count == 0)
            return local.Take(topK).ToList();

        float[] queryVector;
        try
        {
            var vectors = await EmbeddingClient.EmbedAsync(settings, new[] { query }, ct);
            queryVector = vectors[0];
        }
        catch (Exception ex)
        {
            // 向量接口挂了不该连累本地检索。
            AppLog.Write($"知识库向量检索失败,退回本地: {ex.Message}");
            return local.Take(topK).ToList();
        }

        var maxBm25 = local.Max(h => h.Score);
        // 名字→id 一次建表:原来每个命中都 FirstOrDefault 扫全库,
        // 命中数×资料数白扫。重名取第一份,和旧行为一致。
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var d in Docs)
            byName.TryAdd(d.Name, d.Id);
        var fused = local.Select(h =>
        {
            var key = KeyOf(h, byName);
            var bm25Norm = maxBm25 > 0 ? h.Score / maxBm25 : 0;
            if (!Vectors.TryGetValue(key, out var vector))
                return h with { Score = bm25Norm * 0.5 };

            var cosine = Cosine(queryVector, vector);
            return h with { Score = (bm25Norm * 0.5) + (Math.Max(0, cosine) * 0.5) };
        });

        return fused.OrderByDescending(h => h.Score).Take(topK).ToList();
    }

    /// <summary>给一份资料的块算向量(入库时调,配了 embedding 才有)。</summary>
    public async Task EmbedDocumentAsync(KnowledgeDoc doc, Settings settings, CancellationToken ct)
    {
        if (!settings.IsEmbeddingConfigured || doc.Chunks.Count == 0)
            return;

        var vectors = await EmbeddingClient.EmbedAsync(settings, doc.Chunks, ct);
        for (var i = 0; i < vectors.Length && i < doc.Chunks.Count; i++)
            Vectors[$"{doc.Id}:{i}"] = vectors[i];
        Save();
    }

    internal static string KeyOf(KnowledgeHit hit, Dictionary<string, string> byName)
        => byName.TryGetValue(hit.DocName, out var id) ? $"{id}:{hit.ChunkIndex}" : $":{hit.ChunkIndex}";

    internal static double Cosine(float[] a, float[] b)
    {
        if (a.Length != b.Length || a.Length == 0)
            return 0;

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }
}

/// <summary>
/// BM25 倒排索引。k1=1.5、b=0.75 是教科书默认值,运维文档场景够用。
/// </summary>
internal sealed class Bm25Index
{
    private sealed record Entry(string DocName, int ChunkIndex, string Text, Dictionary<string, int> Tf, int Length);

    private readonly List<Entry> _entries = new();
    private readonly Dictionary<string, int> _df = new();
    private double _avgLength;

    public static Bm25Index Build(IReadOnlyList<KnowledgeDoc> docs)
    {
        var index = new Bm25Index();
        var totalLength = 0;

        foreach (var doc in docs)
        {
            for (var i = 0; i < doc.Chunks.Count; i++)
            {
                var tokens = Chunker.Tokenize(doc.Chunks[i]);
                var tf = new Dictionary<string, int>();
                foreach (var token in tokens)
                    tf[token] = tf.GetValueOrDefault(token) + 1;

                foreach (var token in tf.Keys)
                    index._df[token] = index._df.GetValueOrDefault(token) + 1;

                index._entries.Add(new Entry(doc.Name, i, doc.Chunks[i], tf, tokens.Count));
                totalLength += tokens.Count;
            }
        }

        index._avgLength = index._entries.Count > 0 ? (double)totalLength / index._entries.Count : 0;
        return index;
    }

    public IEnumerable<KnowledgeHit> Score(IReadOnlyList<string> queryTokens)
    {
        const double k1 = 1.5, b = 0.75;
        var n = _entries.Count;
        // 去重提到循环外:原来每个块都 Distinct 一遍查询词,
        // 块数×词数白分配。
        var tokens = queryTokens.Distinct().ToList();

        foreach (var entry in _entries)
        {
            var score = 0.0;
            foreach (var token in tokens)
            {
                if (!entry.Tf.TryGetValue(token, out var tf))
                    continue;

                var df = _df.GetValueOrDefault(token);
                var idf = Math.Log(1 + (n - df + 0.5) / (df + 0.5));
                var norm = tf * (k1 + 1) / (tf + k1 * (1 - b + b * entry.Length / Math.Max(1, _avgLength)));
                score += idf * norm;
            }

            if (score > 0)
                yield return new KnowledgeHit(entry.DocName, entry.ChunkIndex, entry.Text, score);
        }
    }
}