using System.Net.Http;
using System.Text;
using System.Text.Json;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 流式解析:SSE 信封只取 data: 行;OpenAI 工具增量按 index 归位拼接。
/// 用构造的响应/增量测,不碰真实 API。
/// </summary>
public class ChatStreamTests
{
    [Fact]
    public async Task SseReaderYieldsOnlyDataLines()
    {
        const string body = "event: message\ndata: {\"a\":1}\n\n: 注释行\ndata: [DONE]\n\n";
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/event-stream"),
        };

        var items = new List<string>();
        await foreach (var data in SseReader.DataAsync(response, CancellationToken.None))
            items.Add(data);

        Assert.Equal(new[] { "{\"a\":1}", "[DONE]" }, items);
    }

    [Fact]
    public async Task SseReaderHandlesEmptyStream()
    {
        using var response = new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent("", Encoding.UTF8, "text/event-stream"),
        };

        var items = new List<string>();
        await foreach (var data in SseReader.DataAsync(response, CancellationToken.None))
            items.Add(data);

        Assert.Empty(items);
    }

    [Fact]
    public void ToolDeltasAccumulateByIndex()
    {
        // id/name 只在第一块给,arguments 一片片续传;两个调用按 index 交错。
        var into = new SortedDictionary<int, ToolCall>();

        Accumulate(into, """[{"index":0,"id":"call_1","function":{"name":"run_","arguments":"{\"co"}}]""");
        Accumulate(into, """[{"index":1,"id":"call_2","function":{"name":"read_terminal","arguments":"{}"}}]""");
        Accumulate(into, """[{"index":0,"function":{"name":"command","arguments":"mmand\":\"ls\"}"}}]""");

        Assert.Equal(2, into.Count);
        Assert.Equal("call_1", into[0].Id);
        Assert.Equal("run_command", into[0].Function.Name);
        Assert.Equal("""{"command":"ls"}""", into[0].Function.Arguments);
        Assert.Equal("call_2", into[1].Id);
        Assert.Equal("read_terminal", into[1].Function.Name);
        Assert.Equal("{}", into[1].Function.Arguments);
    }

    [Fact]
    public void ToolDeltasWithoutIndexDefaultToZero()
    {
        var into = new SortedDictionary<int, ToolCall>();

        Accumulate(into, """[{"id":"call_x","function":{"name":"list_sessions","arguments":""}}]""");
        Accumulate(into, """[{"function":{"arguments":"{}"}}]""");

        Assert.Single(into);
        Assert.Equal("list_sessions", into[0].Function.Name);
        Assert.Equal("{}", into[0].Function.Arguments);
    }

    private static void Accumulate(SortedDictionary<int, ToolCall> into, string json)
    {
        using var doc = JsonDocument.Parse(json);
        LlmClient.AccumulateToolDeltas(doc.RootElement, into);
    }
}