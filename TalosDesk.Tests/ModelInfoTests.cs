using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>模型内置参考上下文窗口:只认文档明确的值,认不出回 null(界面显示未设置)。</summary>
public class ModelInfoTests
{
    [Theory]
    // 模型名里写死的尺寸最具体,优先按名字解析(k=1024)。
    [InlineData("kimi", "moonshot-v1-8k", 8 * 1024)]
    [InlineData("kimi", "moonshot-v1-32k", 32 * 1024)]
    // 旗舰模型的固定表。
    [InlineData("anthropic", "claude-sonnet-4-5", 200_000)]
    [InlineData("deepseek", "deepseek-chat", 64_000)]
    [InlineData("deepseek", "deepseek-reasoner", 64_000)]
    [InlineData("openai", "gpt-4.1", 1_047_576)]
    [InlineData("openai", "gpt-5-mini", 400_000)]
    [InlineData("openai", "o4-mini", 200_000)]
    [InlineData("zhipu", "glm-4.6", 200_000)]
    [InlineData("qwen", "qwen-max", 32_768)]
    public void KnownModelsReportReferenceWindow(string providerId, string model, int expected) =>
        Assert.Equal(expected, ModelInfo.KnownContextWindow(providerId, model));

    [Fact]
    public void UnknownModelHasNoReferenceWindow()
    {
        // 商汤 flash-lite 没有写死的尺寸、也不在固定表里 → 不瞎编,回 null。
        Assert.Null(ModelInfo.KnownContextWindow("sensenova", "sensenova-6.8-flash-lite"));
        Assert.Null(ModelInfo.KnownContextWindow("custom", "some-random-model"));
        Assert.Null(ModelInfo.KnownContextWindow("x", ""));
    }

    [Fact]
    public void SizeParsingDoesNotMisfireOnModelNumbers()
    {
        // kimi-k2 / gpt-4.1 / o4-mini 里的数字不是尺寸,不能被当成 8k/32k 解析。
        Assert.False(ModelInfo.TryParseSizeInName("kimi-k2-0905-preview", out _));
        Assert.False(ModelInfo.TryParseSizeInName("gpt-4.1", out _));
        Assert.False(ModelInfo.TryParseSizeInName("o4-mini", out _));

        Assert.True(ModelInfo.TryParseSizeInName("moonshot-v1-128k", out var tokens));
        Assert.Equal(128 * 1024, tokens);
    }

    [Fact]
    public void KimiK2FallsBackToCuratedTable()
    {
        // 名字里没有尺寸字样,走固定表:kimi-k2 系 128K。
        Assert.Equal(131_072, ModelInfo.KnownContextWindow("kimi", "kimi-k2-0905-preview"));
    }
}
