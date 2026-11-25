using TalosDesk.Agent;
using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// list_knowledge / 检索库全貌:修「Agent 被问有什么资料时,只凭一次检索片段以偏概全」。
/// 实证:检索本身跨全部文档打分,缺的是列举能力。
/// </summary>
public class KnowledgeListTests
{
    private static KnowledgeStore StoreWith(params string[] names)
    {
        var store = new KnowledgeStore
        {
            Docs = names.Select((n, i) => new KnowledgeDoc
            {
                Id = "d" + i,
                Name = n,
                Chunks = new List<string> { "块" },
                AddedUtc = DateTime.UtcNow,
            }).ToList(),
        };
        return store;
    }

    [Fact]
    public void ListDocumentsListsEveryDoc()
    {
        var store = StoreWith(
            "AF8.0.107版本API帮助文档.pdf",
            "使用NETCONF配置设备操作指导书.pdf",
            "H3C园区交换机M-LAG配置指导书.pdf",
            "S5560X配置指导.pdf");

        var text = KnowledgeTool.ListDocuments(store);

        Assert.Contains("共 4 份资料", text);
        Assert.Contains("AF8.0.107版本API帮助文档.pdf", text);
        Assert.Contains("使用NETCONF配置设备操作指导书.pdf", text);
        Assert.Contains("H3C园区交换机M-LAG配置指导书.pdf", text);
        Assert.Contains("S5560X配置指导.pdf", text);
    }

    [Fact]
    public void LibrarySummaryNamesEveryDoc()
    {
        var store = StoreWith("AF", "NETCONF", "M-LAG", "S5560X");
        var summary = KnowledgeTool.LibrarySummary(store);

        Assert.Contains("共 4 份资料", summary);
        Assert.Contains("AF", summary);
        Assert.Contains("NETCONF", summary);
        Assert.Contains("M-LAG", summary);
        Assert.Contains("S5560X", summary);
    }

    [Fact]
    public void EmptyLibraryIsHonest()
    {
        var store = StoreWith();
        Assert.Contains("空的", KnowledgeTool.ListDocuments(store));
        Assert.Equal("[知识库是空的]", KnowledgeTool.LibrarySummary(store));
    }

    [Fact]
    public void ListKnowledgeIsReadOnly()
    {
        Assert.True(ApprovalPolicy.IsReadOnlyTool("list_knowledge"));
    }
}
