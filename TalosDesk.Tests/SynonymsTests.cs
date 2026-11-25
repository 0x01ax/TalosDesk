using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>同义词召回:命中组就补其余说辞,一个组都不命中则不动查询。</summary>
public class SynonymsTests
{
    [Fact]
    public void HitGroupAddsOtherTermsButNotTheGivenOne()
    {
        var extra = Synonyms.Expand("重启");
        Assert.Contains("restart", extra);
        Assert.Contains("reboot", extra);
        Assert.Contains("重新启动", extra);
        // 已出现在查询里的说辞不再重复补。
        Assert.DoesNotContain("重启", extra);
    }

    [Fact]
    public void NoHitGroupExpandsToNothing()
    {
        Assert.Empty(Synonyms.Expand("数据库"));
        Assert.Empty(Synonyms.Expand(""));
    }

    [Fact]
    public void ChineseQueryRecallsEnglishOnlyDocument()
    {
        // 端到端价值:资料只写了英文 restart,用户查「重启」也该命中。
        var store = new KnowledgeStore
        {
            Docs = new List<KnowledgeDoc>
            {
                new() { Id = "d1", Name = "手册", Chunks = new List<string> { "restart the nginx service after config" } },
            },
        };

        var hits = store.SearchBm25("重启");
        Assert.NotEmpty(hits);
        Assert.Equal("手册", hits[0].DocName);
    }
}
