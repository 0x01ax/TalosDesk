using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 思考参数装配:各厂商×格式×强度。装错了接口直接 400,
/// 所以每个分支都钉住 —— 尤其 DeepSeek 的模型切换和 OpenAI 系的「普通模型不收 reasoning_effort」。
/// </summary>
public class ThinkingWireTests
{
    private static ModelEndpoint Make(string provider, string model, bool thinking, string level = "medium", string format = "openai") =>
        new(provider, "https://x/v1", "k", model, ChatFormats.Parse(format), thinking, level);

    [Fact]
    public void DeepSeekThinkingSwitchesToReasoner()
    {
        var plan = ThinkingWire.Build(Make("deepseek", "deepseek-chat", thinking: true));

        Assert.Equal("deepseek-reasoner", plan.ModelOverride);
        Assert.True(plan.DropTemperature);
        Assert.Null(plan.Extra);
    }

    [Fact]
    public void DeepSeekDisabledReasonerFallsBackToChat()
    {
        // 关着思考却选了 reasoner:换回 chat,不白烧思考 token。
        var plan = ThinkingWire.Build(Make("deepseek", "deepseek-reasoner", thinking: false));

        Assert.Equal("deepseek-chat", plan.ModelOverride);
        Assert.False(plan.DropTemperature);
    }

    [Fact]
    public void DeepSeekDisabledChatStaysUntouched()
    {
        var plan = ThinkingWire.Build(Make("deepseek", "deepseek-chat", thinking: false));

        Assert.Null(plan.ModelOverride);
        Assert.Null(plan.Extra);
        Assert.False(plan.DropTemperature);
    }

    [Theory]
    [InlineData("low", 4096)]
    [InlineData("medium", 16384)]
    [InlineData("high", 32768)]
    [InlineData("extreme", 38912)]
    public void QwenUsesEnableThinkingPlusBudget(string level, int budget)
    {
        var plan = ThinkingWire.Build(Make("qwen", "qwen-plus", thinking: true, level));

        Assert.Null(plan.ModelOverride);
        Assert.NotNull(plan.Extra);
        Assert.True((bool)plan.Extra!["enable_thinking"]!);
        Assert.Equal(budget, (int)plan.Extra["thinking_budget"]!);
    }

    [Fact]
    public void QwenDisabledTurnsOffEnableThinking()
    {
        // 千问部分模型默认开思考:关思考要显式发 enable_thinking:false。
        var plan = ThinkingWire.Build(Make("qwen", "qwen-plus", thinking: false));

        Assert.NotNull(plan.Extra);
        Assert.False((bool)plan.Extra!["enable_thinking"]!);
        Assert.Null(plan.ModelOverride);
    }

    [Theory]
    [InlineData("o4-mini")]
    [InlineData("gpt-5")]
    [InlineData("gpt-5-mini")]
    [InlineData("kimi-k2-thinking-preview")]
    [InlineData("qwq-plus")]
    public void ReasoningModelsGetReasoningEffort(string model)
    {
        var plan = ThinkingWire.Build(Make("openai", model, thinking: true, "high"));

        Assert.Equal("high", (string?)plan.Extra!["reasoning_effort"]);
        Assert.True(plan.DropTemperature);
    }

    [Fact]
    public void PlainModelsGetNoThinkingParameters()
    {
        // 普通模型收 reasoning_effort 会 400 —— 开关开着也不能发。
        var plan = ThinkingWire.Build(Make("openai", "gpt-4.1", thinking: true));

        Assert.Null(plan.Extra);
        Assert.False(plan.DropTemperature);
    }

    [Theory]
    [InlineData("low", 4096)]
    [InlineData("medium", 10240)]
    [InlineData("high", 24576)]
    [InlineData("extreme", 32768)]
    public void ClaudeUsesBudgetTokens(string level, int budget)
    {
        var plan = ThinkingWire.Build(Make("anthropic", "claude-sonnet-4-5", thinking: true, level, "claude"));

        Assert.Equal(budget, plan.ClaudeBudget);
        Assert.True(plan.DropTemperature);
        Assert.Null(plan.Extra);
    }

    [Fact]
    public void ClaudeDisabledHasNoBudget()
    {
        var plan = ThinkingWire.Build(Make("anthropic", "claude-sonnet-4-5", thinking: false, format: "claude"));

        Assert.Null(plan.ClaudeBudget);
        Assert.False(plan.DropTemperature);
    }

    [Fact]
    public void CustomClaudeFormatAlsoGetsBudget()
    {
        var plan = ThinkingWire.Build(Make(ProviderCatalog.CustomId, "任意模型", thinking: true, format: "claude"));

        Assert.Equal(10240, plan.ClaudeBudget);
    }

    [Theory]
    [InlineData("auto", "auto")]
    [InlineData("low", "low")]
    [InlineData("high", "high")]
    [InlineData("medium", "medium")]
    [InlineData("extreme", "extreme")]
    [InlineData("乱填的", "auto")]
    [InlineData(null, "auto")]
    public void LevelNormalizesToFiveTiers(string? input, string expected) =>
        Assert.Equal(expected, ThinkingWire.NormalizeLevel(input));

    [Fact]
    public void ExtremeFallsBackToHighForOpenAiReasoningModels()
    {
        // OpenAI 接口只认 low/medium/high,极致档在线回落 high。
        var plan = ThinkingWire.Build(Make("openai", "gpt-5", thinking: true, "extreme"));

        Assert.Equal("high", (string?)plan.Extra!["reasoning_effort"]);
    }

    [Theory]
    [InlineData("low", "low")]
    [InlineData("medium", "medium")]
    [InlineData("high", "high")]
    [InlineData("extreme", "max")]
    public void SenseNovaThinkingModelGetsReasoningEffort(string level, string expected)
    {
        // 商汤 6.9 flash 原生档位含 max,极致档直接发 max,不回落 high。
        var plan = ThinkingWire.Build(Make("sensenova", "sensenova-6.9-flash", thinking: true, level));

        Assert.Equal(expected, (string?)plan.Extra!["reasoning_effort"]);
        Assert.True(plan.DropTemperature);
    }

    [Theory]
    [InlineData("sensenova-6.9-flash")]
    [InlineData("sensenova-6.8-flash-lite")]
    [InlineData("deepseek-flash")]
    public void SenseNovaProviderAlwaysSendsReasoningEffort(string model)
    {
        // 商汤带 token 端点平台级支持 reasoning_effort:供应商字段声明了就发,不管模型名是什么。
        var plan = ThinkingWire.Build(Make("sensenova", model, thinking: true, "high"));

        Assert.Equal("high", (string?)plan.Extra!["reasoning_effort"]);
        Assert.True(plan.DropTemperature);
    }

    [Fact]
    public void SenseNovaDisabledSendsDisableFields()
    {
        // 商汤默认开思考:关思考要发 reasoning_effort:none + thinking.type:disabled。
        var plan = ThinkingWire.Build(Make("sensenova", "sensenova-6.9-flash", thinking: false));

        Assert.NotNull(plan.Extra);
        Assert.Equal("none", (string?)plan.Extra!["reasoning_effort"]);
        Assert.Equal("disabled", (string?)plan.Extra["thinking"]!["type"]);
        Assert.False(plan.DropTemperature);
    }

    [Fact]
    public void CustomGatewayOptimisticBundleCoversAllThinkingFields()
    {
        // 自定义网关不逐家适配:先乐观把通用字段全发上,被 400/422 拒了再靠自适应剪枝。
        var plan = ThinkingWire.Build(Make(ProviderCatalog.CustomId, "deepseek-v4.1-flash", thinking: true, "high"));

        Assert.NotNull(plan.Extra);
        Assert.Equal("high", (string?)plan.Extra!["reasoning_effort"]);
        Assert.Equal("enabled", (string?)plan.Extra["thinking"]!["type"]);
        Assert.True((bool)plan.Extra["enable_thinking"]!);
        Assert.True((bool)plan.Extra["chat_template_kwargs"]!["thinking"]!);
        Assert.True(plan.DropTemperature);
    }

    [Fact]
    public void CustomGatewayDisabledBundleTurnsAllFieldsOff()
    {
        var plan = ThinkingWire.Build(Make(ProviderCatalog.CustomId, "deepseek-v4.1-flash", thinking: false));

        Assert.NotNull(plan.Extra);
        Assert.Equal("none", (string?)plan.Extra!["reasoning_effort"]);
        Assert.Equal("disabled", (string?)plan.Extra["thinking"]!["type"]);
        Assert.False((bool)plan.Extra["enable_thinking"]!);
        Assert.False((bool)plan.Extra["chat_template_kwargs"]!["thinking"]!);
        Assert.False(plan.DropTemperature);
    }

    [Fact]
    public void LearnedCapabilityPrunesRejectedFields()
    {
        const string provider = "custom-learn-prune";
        try
        {
            ThinkingCapabilities.Set(provider, "m", new ThinkingCapability
            {
                ChatTemplate = false,
                EnableThinking = false,
            });

            var plan = ThinkingWire.Build(Make(provider, "m", thinking: true, "high"));

            Assert.NotNull(plan.Extra);
            Assert.Equal("high", (string?)plan.Extra!["reasoning_effort"]);
            Assert.Equal("enabled", (string?)plan.Extra["thinking"]!["type"]);
            Assert.False(plan.Extra.ContainsKey("enable_thinking"));
            Assert.False(plan.Extra.ContainsKey("chat_template_kwargs"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void LearnedEffortEnumMapsToNearestAllowedValue()
    {
        const string provider = "custom-learn-enum";
        try
        {
            ThinkingCapabilities.Set(provider, "m", new ThinkingCapability
            {
                Efforts = new List<string> { "low", "medium", "high", "max" },
            });

            var extreme = ThinkingWire.Build(Make(provider, "m", thinking: true, "extreme"));
            var medium = ThinkingWire.Build(Make(provider, "m", thinking: true, "medium"));

            Assert.Equal("max", (string?)extreme.Extra!["reasoning_effort"]);
            Assert.Equal("medium", (string?)medium.Extra!["reasoning_effort"]);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void LearnedThinkingTypesPickAllowedValue()
    {
        const string provider = "custom-learn-types";
        try
        {
            ThinkingCapabilities.Set(provider, "m", new ThinkingCapability
            {
                ThinkingTypes = new List<string> { "auto", "disabled" },
            });

            var on = ThinkingWire.Build(Make(provider, "m", thinking: true));
            var off = ThinkingWire.Build(Make(provider, "m", thinking: false));

            Assert.Equal("auto", (string?)on.Extra!["thinking"]!["type"]);
            Assert.Equal("disabled", (string?)off.Extra!["thinking"]!["type"]);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void AllFieldsRejectedMeansNoThinkingAndNoSupport()
    {
        const string provider = "custom-learn-none";
        try
        {
            ThinkingCapabilities.Set(provider, "m", new ThinkingCapability
            {
                Effort = false,
                ThinkingType = false,
                EnableThinking = false,
                ChatTemplate = false,
            });

            var plan = ThinkingWire.Build(Make(provider, "m", thinking: true));

            Assert.Null(plan.Extra);
            Assert.False(plan.DropTemperature);
            Assert.False(ModelCapabilities.SupportsThinking(provider, ChatFormat.OpenAi, "m"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void AutoFallsBackToMediumInWireBuild()
    {
        // 没带提问文本直接装报文时,auto 落到中档;对话里由面板按本轮问题解析后再传。
        var qwen = ThinkingWire.Build(Make("qwen", "qwen-plus", thinking: true, "auto"));
        var claude = ThinkingWire.Build(Make("anthropic", "claude-sonnet-4-5", thinking: true, "auto", "claude"));

        Assert.Equal(16384, (int)qwen.Extra!["thinking_budget"]!);
        Assert.Equal(10240, claude.ClaudeBudget);
    }

    [Theory]
    [InlineData("", "medium")]
    [InlineData("你好", "low")]
    [InlineData("解释一下 TCP 三次握手", "medium")]
    [InlineData("请分析这个服务的性能问题并给出优化方案", "high")]
    [InlineData("请系统分析分布式架构的性能问题、排查死锁原因并给出完整优化方案。\n第二步还要验证全部迁移步骤；\n第三步给出压测与测试计划。", "extreme")]
    public void AutoLevelMatchesQuestionDifficulty(string question, string expected) =>
        Assert.Equal(expected, ThinkingWire.AutoLevelOf(question));

    [Fact]
    public void ResolveLevelKeepsExplicitAndResolvesAuto()
    {
        Assert.Equal("low", ThinkingWire.ResolveLevel("auto", "你好"));
        Assert.Equal("high", ThinkingWire.ResolveLevel("high", "你好"));
        Assert.Equal("medium", ThinkingWire.ResolveLevel("auto", null));
    }

    [Theory]
    [InlineData("o1-preview", true)]
    [InlineData("o3-mini", true)]
    [InlineData("deepseek-reasoner", true)]
    [InlineData("QWQ-32B", true)]
    [InlineData("gpt-4.1", false)]
    [InlineData("qwen-plus", false)]
    [InlineData("glm-4.6", false)]
    [InlineData("sensenova-6.9-flash", true)]
    [InlineData("sensenova-6.8-flash", true)]
    [InlineData("sensenova-6.8-flash-lite", false)]
    [InlineData("sensenova-6.7-flash-lite", false)]
    public void ReasoningModelDetection(string model, bool expected) =>
        Assert.Equal(expected, ThinkingWire.LooksLikeReasoningModel(model));
}