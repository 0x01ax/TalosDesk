using System.IO;
using TalosDesk.Agent;
using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// BM25 检索与混合打分的本地部分。内存注入数据,不碰用户目录、不碰网络。
/// </summary>
public class KnowledgeSearchTests
{
    private static KnowledgeDoc Doc(string name, params string[] chunks) =>
        new() { Id = name, Name = name, Chunks = chunks.ToList() };

    [Fact]
    public void Bm25RanksTheRelevantChunkFirst()
    {
        var index = Bm25Index.Build(new[]
        {
            Doc("手册", "nginx 反向代理配置:proxy_pass 指向后端服务。", "磁盘扩容步骤:先扩分区再扩文件系统。"),
            Doc("故障记录", "昨晚 nginx 502,原因是后端连接池耗尽。"),
        });

        var hits = index.Score(Chunker.Tokenize("nginx 502")).OrderByDescending(h => h.Score).ToList();

        Assert.NotEmpty(hits);
        Assert.Equal("故障记录", hits[0].DocName);
        Assert.Contains("502", hits[0].Text);
    }

    [Fact]
    public void ChineseQueryHitsViaBigrams()
    {
        var index = Bm25Index.Build(new[]
        {
            Doc("手册", "端口转发用于把远端服务映射到本地。", "密钥登录需要先把公钥放进 authorized_keys。"),
        });

        var hits = index.Score(Chunker.Tokenize("端口转发")).ToList();

        Assert.Single(hits);
        Assert.Equal(0, hits[0].ChunkIndex);
    }

    [Fact]
    public void NoMatchGivesNoHits()
    {
        var index = Bm25Index.Build(new[] { Doc("手册", "nginx 配置") });
        Assert.Empty(index.Score(Chunker.Tokenize("数据库")));
    }

    [Fact]
    public void StoreSearchRespectsTopK()
    {
        var store = new KnowledgeStore
        {
            Docs = new List<KnowledgeDoc>
            {
                Doc("甲", "nginx 一", "nginx 二", "nginx 三"),
            },
        };

        var hits = store.SearchBm25("nginx", topK: 2);
        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.True(h.Score > 0));
    }

    [Fact]
    public void EmptyStoreSearchesToNothing()
    {
        var store = new KnowledgeStore();
        Assert.Empty(store.SearchBm25("nginx"));
    }

    [Fact]
    public async Task WithoutEmbeddingSearchFallsBackToLocal()
    {
        var store = new KnowledgeStore
        {
            Docs = new List<KnowledgeDoc> { Doc("手册", "nginx 反向代理配置") },
        };

        // 没配 embedding:即使有向量也不走网络,直接本地。
        var hits = await store.SearchAsync("nginx", new Settings(), 5, CancellationToken.None);

        Assert.Single(hits);
        Assert.Equal("手册", hits[0].DocName);
    }

    [Fact]
    public async Task WithEmbeddingButNoVectorsStillLocal()
    {
        var store = new KnowledgeStore
        {
            Docs = new List<KnowledgeDoc> { Doc("手册", "nginx 反向代理配置") },
        };
        var settings = new Settings
        {
            EmbeddingBaseUrl = "https://example.invalid/v1",
            EmbeddingApiKey = "sk-x",
            EmbeddingModel = "embed",
        };

        var hits = await store.SearchAsync("nginx", settings, 5, CancellationToken.None);

        Assert.Single(hits);
    }

    [Theory]
    [InlineData(new[] { 1f, 0f }, new[] { 1f, 0f }, 1.0)]
    [InlineData(new[] { 1f, 0f }, new[] { 0f, 1f }, 0.0)]
    [InlineData(new[] { 1f, 0f }, new[] { -1f, 0f }, -1.0)]
    public void CosineHandlesAlignedOrthogonalAndOpposite(float[] a, float[] b, double expected) =>
        Assert.Equal(expected, KnowledgeStore.Cosine(a, b), 6);

    [Fact]
    public void CosineOfMismatchedOrZeroVectorsIsZero()
    {
        Assert.Equal(0, KnowledgeStore.Cosine(new[] { 1f }, new[] { 1f, 2f }));
        Assert.Equal(0, KnowledgeStore.Cosine(new[] { 0f, 0f }, new[] { 1f, 2f }));
        Assert.Equal(0, KnowledgeStore.Cosine(Array.Empty<float>(), Array.Empty<float>()));
    }

    [Fact]
    public void DuplicateQueryTokensScoreSameAsDeduped()
    {
        // 去重提到循环外后,重复查询词不该改变打分。
        var index = Bm25Index.Build(new[] { Doc("手册", "nginx 反向代理配置") });
        var once = index.Score(new[] { "nginx" }).Single().Score;
        var thrice = index.Score(new[] { "nginx", "nginx", "nginx" }).Single().Score;
        Assert.Equal(once, thrice, 9);
    }

    [Fact]
    public void KeyOfPrefersFirstDocOnDuplicateNames()
    {
        // 重名取第一份,和旧 FirstOrDefault 行为一致;查不到回 ":序号"。
        var byName = new Dictionary<string, string>(StringComparer.Ordinal);
        byName.TryAdd("手册", "id-first");
        byName.TryAdd("手册", "id-second");
        var hit = new KnowledgeHit("手册", 3, "text", 1);
        Assert.Equal("id-first:3", KnowledgeStore.KeyOf(hit, byName));
        Assert.Equal(":3", KnowledgeStore.KeyOf(hit with { DocName = "不存在" }, byName));
    }

    [Fact]
    public void SaveIsAtomicAndVectorsStayCompact()
    {
        var root = Path.Combine(Path.GetTempPath(), "talos-knowledge-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KnowledgeStore
            {
                Docs = new List<KnowledgeDoc> { Doc("手册", "nginx 配置") },
                Vectors = new Dictionary<string, float[]> { ["手册:0"] = new float[1536] },
            };
            store.Save(root);

            var docsPath = Path.Combine(root, "docs.json");
            var vectorsPath = Path.Combine(root, "vectors.json");
            Assert.True(File.Exists(docsPath));
            Assert.True(File.Exists(vectorsPath));
            Assert.False(File.Exists(docsPath + ".tmp"));
            Assert.False(File.Exists(vectorsPath + ".tmp"));

            // 向量文件单行紧凑:上千维 float 不该逐个换行缩进。
            var vectorsText = File.ReadAllText(vectorsPath);
            Assert.DoesNotContain("\n", vectorsText);
            var indented = System.Text.Json.JsonSerializer.Serialize(store.Vectors,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
            Assert.True(vectorsText.Length < indented.Length / 2);

            var back = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, float[]>>(vectorsText);
            Assert.Equal(1536, back!["手册:0"].Length);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void DuplicateContentIsImportedOnce()
    {
        var root = Path.Combine(Path.GetTempPath(), "talos-dedup-" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new KnowledgeStore();
            var first = store.AddDocument("手册", "nginx 反向代理配置", root);
            var again = store.AddDocument("手册-副本", "nginx 反向代理配置", root);
            // 同内容:幂等返回第一份,不堆第二份。
            Assert.Single(store.Docs);
            Assert.Equal(first.Id, again.Id);

            var other = store.AddDocument("手册", "磁盘扩容步骤", root);
            Assert.Equal(2, store.Docs.Count);
            Assert.NotEqual(first.Id, other.Id);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }

    [Fact]
    public void HasDocumentsReadsOnlyTheHead()
    {
        var path = Path.Combine(Path.GetTempPath(), "talos-docs-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            Assert.False(KnowledgeStore.HasDocuments(path));

            File.WriteAllText(path, "[]");
            Assert.False(KnowledgeStore.HasDocuments(path));

            // 首份资料的 id 在开头,后面跟 4MB 尾巴也该判有(且只读头)。
            File.WriteAllText(path, "[ { \"id\": \"abc\", \"name\": \"手册\" } ]" + new string('x', 4 * 1024 * 1024));
            Assert.True(KnowledgeStore.HasDocuments(path));

            // id 只在 8KB 之后出现:限量读判定为无 —— 真实序列化首份 id 必在开头。
            File.WriteAllText(path, new string('x', 9000) + "\"id\"");
            Assert.False(KnowledgeStore.HasDocuments(path));
        }
        finally
        {
            try { File.Delete(path); } catch { }
        }
    }
}

/// <summary>会话解析:按 id/标题找,找不到回 null 让工具给模型一句人话。</summary>
public class HostSessionTests
{
    private static readonly IReadOnlyList<HostSession> Sessions = new[]
    {
        new HostSession("s1", "web-01", "ssh", true, null, null, null),
        new HostSession("s2", "桌面", "rdp", true, null, null, null),
    };

    [Fact]
    public void ResolvesByIdCaseInsensitive() =>
        Assert.Equal("web-01", HostSessions.Resolve(Sessions, "S1")?.Title);

    [Fact]
    public void ResolvesByTitle() =>
        Assert.Equal("s2", HostSessions.Resolve(Sessions, "桌面")?.Id);

    [Fact]
    public void IdWinsOverTitle()
    {
        var sessions = new[]
        {
            new HostSession("s1", "s2", "ssh", true, null, null, null),
            new HostSession("s2", "别的", "ssh", true, null, null, null),
        };
        // id 命中优先于标题命中:返回的是 id=s2 那台(标题「别的」),不是标题叫 s2 的那台。
        Assert.Equal("别的", HostSessions.Resolve(sessions, "s2")?.Title);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("s9")]
    public void MissingSelectorOrSessionGivesNull(string? selector) =>
        Assert.Null(HostSessions.Resolve(Sessions, selector));
}