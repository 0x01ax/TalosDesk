using System.Net;
using System.Text.Json;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 模型目录:模型清单从厂商 GET /models 拉,不是写死在代码里。
/// 这里钉三件事:响应解析形状、两种协议各自的鉴权头、缓存与失败回落。
///
/// 【为什么用回环 HTTP 桩】鉴权头发错(OpenAI 的 Bearer 发给 Anthropic 口)
/// 接口直接 401,纯函数测试看不出来,必须真发一次请求看桩收到了什么。
/// </summary>
public class ModelCatalogTests
{
    // ---- 解析 ----

    [Fact]
    public void ParseSortsDedupsAndDropsEmptyIds()
    {
        var ids = ModelCatalog.ParseModelIds(
            """{"data":[{"id":"m-b"},{"id":"m-a"},{"id":"m-b"},{"id":""},{"id":7}]}""");

        Assert.Equal(new[] { "m-a", "m-b" }, ids);
    }

    [Fact]
    public void ParseWithoutDataArrayYieldsEmpty()
    {
        Assert.Empty(ModelCatalog.ParseModelIds("""{"object":"list"}"""));
        Assert.Empty(ModelCatalog.ParseModelIds("[]"));
    }

    [Fact]
    public void ParseThrowsOnGarbage() =>
        Assert.ThrowsAny<JsonException>(() => ModelCatalog.ParseModelIds("not json"));

    // ---- 拉取 ----

    [Fact]
    public async Task RefreshWithoutKeyFailsWithHint()
    {
        var result = await ModelCatalog.RefreshAsync("t-nokey", "https://example.invalid/v1", "", ChatFormat.OpenAi);

        Assert.False(result.Ok);
        Assert.Contains("API Key", result.Error);
    }

    [Fact]
    public async Task RefreshSendsBearerToModelsEndpointAndCachesSecondCall()
    {
        using var stub = new ModelsStub();

        var first = await ModelCatalog.RefreshAsync("t-bearer", stub.BaseUrl, "k-1", ChatFormat.OpenAi, force: true);

        Assert.True(first.Ok);
        Assert.Equal(new[] { "m-a", "m-b" }, first.Models);
        Assert.Equal("/v1/models", stub.LastPath);
        Assert.Equal("Bearer k-1", stub.LastAuth);

        var hits = stub.Hits;
        var second = await ModelCatalog.RefreshAsync("t-bearer", stub.BaseUrl, "k-1", ChatFormat.OpenAi);

        Assert.True(second.Ok);
        Assert.Equal(hits, stub.Hits); // 新鲜期内不再打接口
        Assert.Equal(new[] { "m-a", "m-b" }, ModelCatalog.Cached("t-bearer"));
    }

    [Fact]
    public async Task RefreshForAnthropicUsesItsOwnHeaders()
    {
        using var stub = new ModelsStub();

        var result = await ModelCatalog.RefreshAsync("t-anthropic", stub.BaseUrl, "sk-2", ChatFormat.Anthropic, force: true);

        Assert.True(result.Ok);
        Assert.Equal("sk-2", stub.LastApiKey);
        Assert.Equal("2023-06-01", stub.LastVersion);
        Assert.Null(stub.LastAuth); // 不该混进 OpenAI 的 Bearer
    }

    [Fact]
    public async Task RefreshFailureKeepsOldListAndReportsError()
    {
        using var stub = new ModelsStub();

        var ok = await ModelCatalog.RefreshAsync("t-flaky", stub.BaseUrl, "k-3", ChatFormat.OpenAi, force: true);
        Assert.True(ok.Ok);

        stub.Status = 500;
        var bad = await ModelCatalog.RefreshAsync("t-flaky", stub.BaseUrl, "k-3", ChatFormat.OpenAi, force: true);

        Assert.False(bad.Ok);
        Assert.Contains("500", bad.Error);
        Assert.Equal(new[] { "m-a", "m-b" }, bad.Models); // 失败也带旧清单回落
        Assert.Equal(new[] { "m-a", "m-b" }, ModelCatalog.Cached("t-flaky"));
    }

    [Fact]
    public async Task RefreshReportsFailureOnUndecodableBody()
    {
        using var stub = new ModelsStub();
        stub.Body = "not json";

        var result = await ModelCatalog.RefreshAsync("t-garbage", stub.BaseUrl, "k-4", ChatFormat.OpenAi, force: true);

        Assert.False(result.Ok);
        Assert.Equal("拉模型清单失败", result.Error);
    }

    /// <summary>回环 /models 桩:记录收到的路径与鉴权头,可配状态码与响应体。</summary>
    private sealed class ModelsStub : IDisposable
    {
        private readonly HttpListener _listener;
        private int _hits;

        public ModelsStub()
        {
            using var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            probe.Start();
            Port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            _listener = new HttpListener();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _ = Task.Run(Loop);
        }

        public int Port { get; }

        public string BaseUrl => $"http://127.0.0.1:{Port}/v1";

        public int Hits => Volatile.Read(ref _hits);

        public string? LastPath { get; private set; }

        public string? LastAuth { get; private set; }

        public string? LastApiKey { get; private set; }

        public string? LastVersion { get; private set; }

        public int Status { get; set; } = 200;

        public string Body { get; set; } = """{"data":[{"id":"m-b"},{"id":"m-a"}]}""";

        private async Task Loop()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch
                {
                    return; // 桩已关,GetContext 抛出来就收工
                }

                Interlocked.Increment(ref _hits);
                LastPath = context.Request.Url?.AbsolutePath;
                LastAuth = context.Request.Headers["Authorization"];
                LastApiKey = context.Request.Headers["x-api-key"];
                LastVersion = context.Request.Headers["anthropic-version"];

                var bytes = System.Text.Encoding.UTF8.GetBytes(Body);
                context.Response.StatusCode = Status;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
