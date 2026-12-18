using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>预制厂商目录:选厂商要能带出正确的地址/格式/模型清单。</summary>
public class ProviderCatalogTests
{
    [Fact]
    public void KnownProvidersResolveToTheirEndpoints()
    {
        Assert.Equal("https://api.deepseek.com/v1", ProviderCatalog.ById("deepseek").BaseUrl);
        Assert.Equal("https://dashscope.aliyuncs.com/compatible-mode/v1", ProviderCatalog.ById("qwen").BaseUrl);
        Assert.Equal("https://token.sensenova.cn/v1", ProviderCatalog.ById("sensenova").BaseUrl);
        Assert.Equal("https://api.moonshot.cn/v1", ProviderCatalog.ById("kimi").BaseUrl);
        Assert.Equal("https://open.bigmodel.cn/api/paas/v4", ProviderCatalog.ById("zhipu").BaseUrl);
    }

    [Fact]
    public void OnlyAnthropicUsesAnthropicProtocol()
    {
        Assert.Equal(ChatFormat.Anthropic, ProviderCatalog.ById("anthropic").Format);
        foreach (var preset in ProviderCatalog.All.Where(p => p.Id != "anthropic"))
            Assert.Equal(ChatFormat.OpenAi, preset.Format);
    }

    [Fact]
    public void LegacyClaudeIdParsesAsAnthropic()
    {
        Assert.Equal(ChatFormat.Anthropic, ChatFormats.Parse("claude"));
        Assert.Equal(ChatFormat.Anthropic, ChatFormats.Parse("ANTHROPIC"));
        Assert.Equal(ChatFormat.OpenAi, ChatFormats.Parse("openai"));
        Assert.Equal(ChatFormat.OpenAi, ChatFormats.Parse("乱填的"));
        Assert.Equal("anthropic", ChatFormats.Id(ChatFormat.Anthropic));
    }

    [Fact]
    public void VisionCapabilityFollowsModelFamilyAndProvider()
    {
        // 有就是有、没有就是没有:不做厂商级一刀切,只认模型名里的视觉系家族字样。
        Assert.True(ModelCapabilities.SupportsVision("openai", "gpt-4o"));
        Assert.True(ModelCapabilities.SupportsVision("openai", "gpt-5"));
        Assert.True(ModelCapabilities.SupportsVision("qwen", "qwen-vl-max"));
        Assert.True(ModelCapabilities.SupportsVision("anthropic", "claude-sonnet-4-5"));
        Assert.True(ModelCapabilities.SupportsVision("google", "gemini-2.5-pro"));
        Assert.True(ModelCapabilities.SupportsVision("sensenova", "sensenova-vl-6.8"));
        // 商汤 6.x flash / U1 系官方定位原生多模态,能读图。
        Assert.True(ModelCapabilities.SupportsVision("sensenova", "sensenova-6.7-flash-lite"));
        Assert.True(ModelCapabilities.SupportsVision("sensenova", "sensenova-6.8-flash-lite"));
        Assert.True(ModelCapabilities.SupportsVision("sensenova", "sensenova-u1.5-lite"));
        // 认不出视觉系字样一律不支持:deepseek / glm 数字系 / kimi 主系都是纯文本。
        Assert.False(ModelCapabilities.SupportsVision("deepseek", "deepseek-chat"));
        Assert.False(ModelCapabilities.SupportsVision("deepseek", "deepseek-v4-flash"));
        Assert.False(ModelCapabilities.SupportsVision("qwen", "qwen-plus"));
        Assert.False(ModelCapabilities.SupportsVision("zhipu", "glm-5.3"));
    }

    [Fact]
    public void ThinkingCapabilityFollowsProtocolAndFamily()
    {
        Assert.True(ModelCapabilities.SupportsThinking("anthropic", ChatFormat.Anthropic, "claude-haiku-4-5"));
        Assert.True(ModelCapabilities.SupportsThinking("deepseek", ChatFormat.OpenAi, "deepseek-chat"));
        Assert.True(ModelCapabilities.SupportsThinking("qwen", ChatFormat.OpenAi, "qwen-plus"));
        Assert.True(ModelCapabilities.SupportsThinking("openai", ChatFormat.OpenAi, "o4-mini"));
        // 商汤是预制厂商里显式声明了思考接线(EFFORT)的一家:其下模型全按供应商字段给思考强度,
        // 包括网关上的 deepseek-flash 和 flash-lite,不依赖模型名。
        Assert.True(ModelCapabilities.SupportsThinking("sensenova", ChatFormat.OpenAi, "sensenova-6.9-flash"));
        Assert.True(ModelCapabilities.SupportsThinking("sensenova", ChatFormat.OpenAi, "sensenova-6.8-flash"));
        Assert.True(ModelCapabilities.SupportsThinking("sensenova", ChatFormat.OpenAi, "sensenova-6.8-flash-lite"));
        Assert.True(ModelCapabilities.SupportsThinking("sensenova", ChatFormat.OpenAi, "deepseek-flash"));
        // 自定义网关不逐家适配:乐观当作能发思考字段(显示思考行),被网关全拒后学习成不支持;
        // 模型名命中的推理系当然也开。
        Assert.True(ModelCapabilities.SupportsThinking("custom", ChatFormat.OpenAi, "deepseek-v4.1-flash"));
        Assert.True(ModelCapabilities.SupportsThinking("custom", ChatFormat.OpenAi, "gpt-4.1"));
        Assert.True(ModelCapabilities.SupportsThinking("custom", ChatFormat.OpenAi, "deepseek-reasoner"));
        Assert.False(ModelCapabilities.SupportsThinking("openai", ChatFormat.OpenAi, "gpt-4.1"));
        Assert.False(ModelCapabilities.SupportsThinking("zhipu", ChatFormat.OpenAi, "glm-4-flash"));
    }

    [Fact]
    public void UnknownIdFallsBackToCustom()
    {
        Assert.Equal(ProviderCatalog.CustomId, ProviderCatalog.ById("不存在的厂商").Id);
        Assert.Equal(ProviderCatalog.CustomId, ProviderCatalog.ById("").Id);
    }

    [Fact]
    public void EveryPresetExceptCustomHasEndpointAndModels()
    {
        foreach (var preset in ProviderCatalog.All.Where(p => p.Id != ProviderCatalog.CustomId))
        {
            Assert.StartsWith("https://", preset.BaseUrl);
            Assert.NotEmpty(preset.Models);
            Assert.False(string.IsNullOrWhiteSpace(preset.Name));
        }
    }

    [Fact]
    public void DeepSeekListsBothChatAndReasoner()
    {
        var models = ProviderCatalog.ById("deepseek").Models;
        Assert.Contains("deepseek-chat", models);
        Assert.Contains("deepseek-reasoner", models);
    }
}

/// <summary>
/// 自定义厂商可以加多个:id 按序发、名字各自独立,
/// 设置页与对话框选择器读同一份视图。
/// </summary>
public class MultiCustomProviderTests
{
    [Fact]
    public void CustomIdsAreRecognizedAndPresetsAreNot()
    {
        Assert.True(ProviderCatalog.IsCustomId("custom"));
        Assert.True(ProviderCatalog.IsCustomId("custom-2"));
        Assert.True(ProviderCatalog.IsCustomId("custom-9"));
        Assert.False(ProviderCatalog.IsCustomId("deepseek"));
        Assert.False(ProviderCatalog.IsCustomId("openai"));
    }

    [Fact]
    public void NextCustomIdFillsGapsInOrder()
    {
        Assert.Equal("custom", Settings.NextCustomId(Array.Empty<string>()));
        Assert.Equal("custom-2", Settings.NextCustomId(new[] { "custom", "deepseek" }));
        Assert.Equal("custom-3", Settings.NextCustomId(new[] { "custom", "custom-2" }));
        // 删掉 custom-2 之后它的坑要能复用,不是一味往后加。
        Assert.Equal("custom-2", Settings.NextCustomId(new[] { "custom", "custom-3" }));
    }

    [Fact]
    public void ViewsListPresetsThenCustomsInSuffixOrder()
    {
        var settings = new Settings
        {
            Providers =
            {
                ["custom-3"] = new ProviderSettings { Enabled = true, BaseUrl = "https://c3/v1", Model = "m3" },
                ["custom"] = new ProviderSettings { Enabled = true, Name = "公司网关", BaseUrl = "https://gw/v1", Model = "m1" },
                ["deepseek"] = new ProviderSettings { Enabled = true },
            },
        };

        var views = settings.ProviderViews();
        var customs = views.Where(v => v.Custom).ToList();

        Assert.Equal(ProviderCatalog.All.Count - 1, views.Count - customs.Count);
        Assert.Equal(new[] { "custom", "custom-3" }, customs.Select(v => v.Id));
        // 起了名字的用名字;没起的按序号兜底,多个自定义也分得开。
        Assert.Equal("公司网关", customs[0].Name);
        Assert.Equal("自定义 3", customs[1].Name);
        Assert.Equal("https://gw/v1", customs[0].BaseUrl);

        // 预制视图原样带目录的名字与地址。
        var deepseek = views.Single(v => v.Id == "deepseek");
        Assert.False(deepseek.Custom);
        Assert.Equal("DeepSeek", deepseek.Name);
    }

    [Fact]
    public void CustomNameSurvivesCloneAndRoundTrip()
    {
        var entry = new ProviderSettings
        {
            Enabled = true,
            Name = "OpenRouter",
            BaseUrl = "https://or/v1",
            ApiKey = "sk",
            Model = "x",
        };
        Assert.Equal("OpenRouter", entry.Clone().Name);

        var json = new Settings { Providers = { ["custom-2"] = entry } }.ToJson();
        var back = Settings.FromJson(json);
        Assert.Equal("OpenRouter", back.Providers["custom-2"].Name);
    }
}