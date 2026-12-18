using System.Text.Json;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 思考默认启用与字段兼容:
/// 三态开关(null=自动)让支持思考的模型默认开;旧配置的 false 一次性迁为自动;
/// 流式/整包解析同时认 reasoning_content / reasoning / thinking 三种别名。
/// </summary>
public class ThinkingDefaultTests
{
    private static ProviderSettings Provider(string model, bool? thinking = null, string format = "openai") => new()
    {
        Enabled = true,
        BaseUrl = "https://x/v1",
        ApiKey = "sk-test",
        Model = model,
        Format = format,
        ThinkingEnabled = thinking,
    };

    [Theory]
    [InlineData("deepseek", "deepseek-chat", "openai")]
    [InlineData("custom", "qwq-plus", "openai")]
    [InlineData("custom", "gpt-4.1", "openai")]
    [InlineData("anthropic", "claude-sonnet-4-5", "anthropic")]
    [InlineData("openai", "o4-mini", "openai")]
    public void AutoThinkingDefaultsOnForSupportedModels(string providerId, string model, string format)
    {
        var entry = Provider(model, thinking: null, format);

        Assert.True(entry.ToEndpoint(providerId).ThinkingEnabled);
    }

    [Theory]
    [InlineData("openai", "gpt-4.1", "openai")]
    [InlineData("zhipu", "glm-4-flash", "openai")]
    public void AutoThinkingDefaultsOffForPlainModels(string providerId, string model, string format)
    {
        var entry = Provider(model, thinking: null, format);

        Assert.False(entry.ToEndpoint(providerId).ThinkingEnabled);
    }

    [Fact]
    public void ExplicitChoiceBeatsAutoDefault()
    {
        // 支持思考也显式关掉:用户说了算。
        var off = Provider("deepseek-chat", thinking: false);
        Assert.False(off.ToEndpoint("deepseek").ThinkingEnabled);

        // 普通模型显式打开:交给 ThinkingWire 判断该不该发参数。
        var on = Provider("gpt-4.1", thinking: true);
        Assert.True(on.ToEndpoint("custom").ThinkingEnabled);
    }

    [Fact]
    public void AutoThinkingReachesWireAsEnabled()
    {
        // 自动档经 ActiveEndpoint 落到 ThinkingWire:DeepSeek 该切 reasoner。
        var settings = new Settings
        {
            ActiveProviderId = "deepseek",
            Providers =
            {
                ["deepseek"] = new ProviderSettings
                {
                    Enabled = true,
                    BaseUrl = "https://d/v1",
                    ApiKey = "sk-d",
                    Model = "deepseek-chat",
                },
            },
        };

        var plan = ThinkingWire.Build(settings.ActiveEndpoint());

        Assert.Equal("deepseek-reasoner", plan.ModelOverride);
        Assert.True(plan.DropTemperature);
    }

    [Fact]
    public void AutoNullSurvivesRoundTrip()
    {
        var settings = new Settings
        {
            ActiveProviderId = "deepseek",
            Providers = { ["deepseek"] = Provider("deepseek-chat", thinking: null) },
        };

        var loaded = Settings.FromJson(settings.ToJson());

        Assert.Null(loaded.Providers["deepseek"].ThinkingEnabled);
        Assert.True(loaded.ActiveEndpoint().ThinkingEnabled);
    }

    [Fact]
    public void ExplicitOffSurvivesRoundTrip()
    {
        var settings = new Settings
        {
            ActiveProviderId = "deepseek",
            Providers = { ["deepseek"] = Provider("deepseek-chat", thinking: false) },
        };

        var loaded = Settings.FromJson(settings.ToJson());

        Assert.False(loaded.Providers["deepseek"].ThinkingEnabled);
        Assert.False(loaded.ActiveEndpoint().ThinkingEnabled);
    }

    [Fact]
    public void ThinkingLevelDefaultsToAuto()
    {
        Assert.Equal("auto", new ProviderSettings().ThinkingLevel);
        Assert.Equal("auto", new Settings().ProviderOf("deepseek").ThinkingLevel);
    }

    [Fact]
    public void LegacyMediumThinkingLevelMigratesToAuto()
    {
        // 旧版默认强度是 medium;没有迁移标记时一次性归为 auto,显式高档不动。
        var loaded = Settings.FromJson(
            """{"activeProviderId":"deepseek","providers":{"deepseek":{"enabled":true,"baseUrl":"https://d/v1","model":"deepseek-chat","thinkingLevel":"medium"},"qwen":{"enabled":true,"baseUrl":"https://q/v1","model":"qwen-plus","thinkingLevel":"high"}}}""");

        Assert.Equal("auto", loaded.Providers["deepseek"].ThinkingLevel);
        Assert.Equal("high", loaded.Providers["qwen"].ThinkingLevel);
        Assert.True(loaded.ThinkingLevelAutoMigrated);
    }

    [Fact]
    public void ExplicitMediumAfterMigrationIsKept()
    {
        // 迁移后用户手动选回中档:落盘带标记,再读回来不再被迁成 auto。
        var migrated = Settings.FromJson(
            """{"activeProviderId":"deepseek","providers":{"deepseek":{"enabled":true,"baseUrl":"https://d/v1","model":"deepseek-chat","thinkingLevel":"medium"}}}""");

        migrated.Providers["deepseek"].ThinkingLevel = "medium";
        var reloaded = Settings.FromJson(migrated.ToJson());

        Assert.Equal("medium", reloaded.Providers["deepseek"].ThinkingLevel);
        Assert.Equal("medium", reloaded.ActiveEndpoint().ThinkingLevel);
    }

    [Fact]
    public void LegacyConfigWithoutMarkerMigratesFalseToAuto()
    {
        // 旧版 settings.json 没有 thinkingAutoMigrated,thinkingEnabled:false 是两态时代的默认关。
        var loaded = Settings.FromJson(
            """{"activeProviderId":"deepseek","providers":{"deepseek":{"enabled":true,"baseUrl":"https://d/v1","model":"deepseek-chat","format":"openai","thinkingEnabled":false}}}""");

        Assert.Null(loaded.Providers["deepseek"].ThinkingEnabled);
        Assert.True(loaded.ThinkingAutoMigrated);
        Assert.True(loaded.ActiveEndpoint().ThinkingEnabled);
    }

    [Fact]
    public void LegacyConfigExplicitTrueIsKept()
    {
        var loaded = Settings.FromJson(
            """{"activeProviderId":"deepseek","providers":{"deepseek":{"enabled":true,"baseUrl":"https://d/v1","model":"deepseek-chat","format":"openai","thinkingEnabled":true}}}""");

        Assert.True(loaded.Providers["deepseek"].ThinkingEnabled);
    }

    [Fact]
    public void ExplicitOffAfterMigrationIsNotMigratedAgain()
    {
        var migrated = Settings.FromJson(
            """{"activeProviderId":"deepseek","providers":{"deepseek":{"enabled":true,"baseUrl":"https://d/v1","model":"deepseek-chat","format":"openai","thinkingEnabled":false}}}""");

        // 迁移后用户手动关掉:落盘一次,再读回来还是关。
        migrated.Providers["deepseek"].ThinkingEnabled = false;
        var reloaded = Settings.FromJson(migrated.ToJson());

        Assert.False(reloaded.Providers["deepseek"].ThinkingEnabled);
        Assert.False(reloaded.ActiveEndpoint().ThinkingEnabled);
    }

    [Fact]
    public void LegacyTopLevelConfigMigratesThinkingToAuto()
    {
        var loaded = Settings.FromJson(
            """{"providerId":"deepseek","apiKey":"sk-old","baseUrl":"https://x/v1","model":"deepseek-chat","format":"openai","thinkingEnabled":false}""");

        Assert.Null(loaded.Providers["deepseek"].ThinkingEnabled);
        Assert.True(loaded.ActiveEndpoint().ThinkingEnabled);
    }

    // ---- 思考字段别名 ----

    [Theory]
    [InlineData("reasoning_content", "step-a")]
    [InlineData("reasoning", "step-b")]
    [InlineData("thinking", "step-c")]
    public void ParseReadsReasoningAliases(string field, string expected)
    {
        var body = "{\"choices\":[{\"message\":{\"role\":\"assistant\",\"content\":\"hi\",\""
            + field + "\":\"" + expected + "\"}}]}";

        var message = LlmClient.Parse(body);

        Assert.Equal("hi", message.Content);
        Assert.Equal(expected, message.Reasoning);
    }

    [Fact]
    public void ParsePrefersReasoningContentOverOtherAliases()
    {
        var body = """
            {"choices":[{"message":{"role":"assistant","reasoning_content":"first","reasoning":"second","thinking":"third"}}]}
            """;

        Assert.Equal("first", LlmClient.Parse(body).Reasoning);
    }

    [Fact]
    public void ParseSkipsNonStringOrEmptyAliases()
    {
        var body = """
            {"choices":[{"message":{"role":"assistant","reasoning_content":123,"reasoning":"","thinking":"finally"}}]}
            """;

        Assert.Equal("finally", LlmClient.Parse(body).Reasoning);
    }

    [Fact]
    public void ParseIgnoresNonStringThinkingObjects()
    {
        var body = """
            {"choices":[{"message":{"role":"assistant","thinking":{"type":"redacted"},"content":"ok"}}]}
            """;

        var message = LlmClient.Parse(body);

        Assert.Null(message.Reasoning);
        Assert.Equal("ok", message.Content);
    }

    [Fact]
    public void ReadReasoningReadsStreamingDelta()
    {
        using var delta = JsonDocument.Parse("""{"reasoning":"step-by-step"}""");
        using var none = JsonDocument.Parse("""{"content":"hello"}""");

        Assert.Equal("step-by-step", LlmClient.ReadReasoning(delta.RootElement));
        Assert.Null(LlmClient.ReadReasoning(none.RootElement));
    }
}
