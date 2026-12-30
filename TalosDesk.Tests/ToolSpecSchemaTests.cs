using System.Text.Json;
using TalosDesk.Agent;
using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 发给模型的每个工具 schema 必须是合法 JSON 对象。
/// 写坏的 schema 到了 BuildPayload 里会被 JsonNode.Parse 拒掉,整轮对话直接报错 ——
/// 1.1.65 把 Loc.T(...) 写进了 """ 原始字符串,剪贴板/转发的 schema 因此全成了非法 JSON。
/// </summary>
public class ToolSpecSchemaTests
{
    public static IEnumerable<object[]> AllSpecs() => All().Select(s => new object[] { s.Name, s.ParametersJson });

    private static IEnumerable<ToolSpec> All() =>
        TerminalTools.Specs
            .Concat(ConnectTools.Specs)
            .Concat(HostTools.Specs)
            .Concat(ForwardTools.Specs)
            .Concat(ClipboardTools.Specs)
            .Concat(DiagTools.Specs)
            .Concat(SftpTools.Specs)
            .Concat(RemoteTools.Specs)
            .Concat(new[]
            {
                KnowledgeTool.Spec,
                KnowledgeTool.ListSpec,
                KnowledgeWriter.SaveKnowledgeSpec,
                KnowledgeWriter.SaveLessonSpec,
                ExecTools.Spec,
                LessonTools.ManageSpec,
            });

    [Theory]
    [MemberData(nameof(AllSpecs))]
    public void EveryToolSchemaIsValidJsonObject(string name, string schema)
    {
        using var doc = JsonDocument.Parse(schema);
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Object, root.ValueKind);
        Assert.True(root.TryGetProperty("type", out var type), $"{name}: schema 缺 type");
        Assert.Equal("object", type.GetString());
        Assert.True(root.TryGetProperty("properties", out var props), $"{name}: schema 缺 properties");
        Assert.Equal(JsonValueKind.Object, props.ValueKind);
    }

    [Fact]
    public void LocalizedSchemaTextIsQuotedAsJsonString()
    {
        Assert.Equal("\"监听端口\"", ToolSpec.Quote("监听端口"));
        Assert.Equal("\"a\\\"b\\\\c\"", ToolSpec.Quote("a\"b\\c"));
    }
}
