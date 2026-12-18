using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 思考字段自适应:从 400/422 错误报文里学出被拒字段与允许枚举,
/// 下一次装配自动收窄/换值;学到的能力随配置落盘。
/// </summary>
public class ThinkingAdaptTests
{
    private static ModelEndpoint Make(string provider, string model, bool thinking, string level = "high",
        string format = "openai") =>
        new(provider, "https://x/v1", "k", model, ChatFormats.Parse(format), thinking, level);

    [Fact]
    public void GenericInvalidArgumentsPrunesChatTemplateFirst()
    {
        const string provider = "custom-adapt-prune";
        try
        {
            var ep = Make(provider, "m", thinking: true);
            Assert.True(ThinkingWire.Build(ep).Extra!.ContainsKey("chat_template_kwargs"));

            Assert.True(ThinkingAdapt.TryAdapt(ep, """{"error":{"message":"invalid arguments","type":"invalid_request_error"}}"""));

            var cap = ThinkingCapabilities.Get(provider, "m")!;
            Assert.False(cap.ChatTemplate);
            Assert.Null(cap.EnableThinking);
            var after = ThinkingWire.Build(ep).Extra!;
            Assert.False(after.ContainsKey("chat_template_kwargs"));
            Assert.True(after.ContainsKey("enable_thinking"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void RepeatedGenericRejectionEventuallyDropsAllFields()
    {
        const string provider = "custom-adapt-chain";
        try
        {
            var ep = Make(provider, "m", thinking: true);
            for (var i = 0; i < 4; i++)
                Assert.True(ThinkingAdapt.TryAdapt(ep, "invalid arguments"));

            Assert.Null(ThinkingWire.Build(ep).Extra);
            Assert.False(ModelCapabilities.SupportsThinking(provider, ChatFormat.OpenAi, "m"));
            Assert.False(ThinkingAdapt.TryAdapt(ep, "invalid arguments"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void NamedFieldRejectionOnlyDropsThatField()
    {
        const string provider = "custom-adapt-named";
        try
        {
            var ep = Make(provider, "m", thinking: true);

            Assert.True(ThinkingAdapt.TryAdapt(
                ep, "Unrecognized request argument supplied: chat_template_kwargs"));

            var cap = ThinkingCapabilities.Get(provider, "m")!;
            Assert.False(cap.ChatTemplate);
            Assert.Null(cap.EnableThinking);
            var after = ThinkingWire.Build(ep).Extra!;
            Assert.False(after.ContainsKey("chat_template_kwargs"));
            Assert.Equal("high", (string?)after["reasoning_effort"]);
            Assert.True(after.ContainsKey("enable_thinking"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void EffortEnumErrorLearnsAllowedValuesAndRemaps()
    {
        const string provider = "custom-adapt-effort";
        try
        {
            // 极致档原本会发 max;网关只认 low/medium/high。
            var ep = Make(provider, "m", thinking: true, "extreme");
            Assert.Equal("max", (string?)ThinkingWire.Build(ep).Extra!["reasoning_effort"]);

            Assert.True(ThinkingAdapt.TryAdapt(
                ep, """{"error":{"message":"reasoning_effort should be one of: low, medium, high"}}"""));

            var cap = ThinkingCapabilities.Get(provider, "m")!;
            Assert.Equal(new[] { "low", "medium", "high" }, cap.Efforts);
            Assert.Equal("high", (string?)ThinkingWire.Build(ep).Extra!["reasoning_effort"]);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void PydanticStyleEnumErrorLeavesThinkingUsable()
    {
        const string provider = "custom-adapt-pydantic";
        try
        {
            var ep = Make(provider, "m", thinking: true, "extreme");

            Assert.True(ThinkingAdapt.TryAdapt(
                ep,
                """{"detail":[{"loc":["body","reasoning_effort"],"msg":"Input should be 'none', 'minimal', 'low', 'medium', 'high', 'xhigh'","type":"literal_error"}]}"""));

            var cap = ThinkingCapabilities.Get(provider, "m")!;
            Assert.Null(cap.Effort);
            Assert.Contains("xhigh", cap.Efforts!);
            Assert.Equal("xhigh", (string?)ThinkingWire.Build(ep).Extra!["reasoning_effort"]);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void ThinkingTypeEnumErrorLearnsAllowedTypes()
    {
        const string provider = "custom-adapt-types";
        try
        {
            // 发出的 enabled 不在允许集里;网关只认 auto / disabled。
            var ep = Make(provider, "m", thinking: true);

            Assert.True(ThinkingAdapt.TryAdapt(
                ep, "thinking.type: Input should be 'auto' or 'disabled'"));

            var cap = ThinkingCapabilities.Get(provider, "m")!;
            Assert.Equal(new[] { "auto", "disabled" }, cap.ThinkingTypes);
            var after = ThinkingWire.Build(ep).Extra!;
            Assert.Equal("auto", (string?)after["thinking"]!["type"]);
            Assert.True(after.ContainsKey("reasoning_effort"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void UnrelatedBadRequestDoesNotLearn()
    {
        const string provider = "custom-adapt-unrelated";
        try
        {
            var ep = Make(provider, "m", thinking: true);

            Assert.False(ThinkingAdapt.TryAdapt(ep, """{"error":{"message":"max_tokens must be less than 4096"}}"""));
            Assert.Null(ThinkingCapabilities.Get(provider, "m"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void AnthropicFormatIsNotAdapted()
    {
        const string provider = "custom-adapt-claude";
        try
        {
            var ep = Make(provider, "m", thinking: true, format: "claude");

            Assert.False(ThinkingAdapt.TryAdapt(ep, "invalid arguments"));
            Assert.Null(ThinkingCapabilities.Get(provider, "m"));
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, "m");
        }
    }

    [Fact]
    public void CapabilitiesRoundTripThroughSettingsJson()
    {
        const string provider = "custom-persist-json";
        const string model = "m";
        try
        {
            var key = Settings.ModelKey(provider, model);
            var settings = new Settings
            {
                ThinkingCaps =
                {
                    [key] = new ThinkingCapability
                    {
                        ChatTemplate = false,
                        Efforts = new List<string> { "low", "high" },
                    },
                },
            };

            var back = Settings.FromJson(settings.ToJson());

            Assert.True(back.ThinkingCaps.TryGetValue(key, out var cap));
            Assert.False(cap!.ChatTemplate);
            Assert.Equal(new[] { "low", "high" }, cap.Efforts);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, model);
        }
    }

    [Fact]
    public void SeedAndSnapshotCarryLearnedCapabilities()
    {
        const string provider = "custom-persist-seed";
        const string model = "m";
        try
        {
            var key = Settings.ModelKey(provider, model);
            ThinkingCapabilities.Seed(new Dictionary<string, ThinkingCapability>
            {
                [key] = new ThinkingCapability { EnableThinking = false, Efforts = new List<string> { "high" } },
            });

            var snapshot = ThinkingCapabilities.Snapshot();
            Assert.True(snapshot.TryGetValue(key, out var cap));
            Assert.False(cap!.EnableThinking);
            Assert.Equal(new[] { "high" }, cap.Efforts);

            // 快照是拷贝:改快照不影响内存里学到的能力。
            snapshot[key].Efforts!.Clear();
            Assert.Equal(new[] { "high" }, ThinkingCapabilities.Get(provider, model)!.Efforts);
        }
        finally
        {
            ThinkingCapabilities.Forget(provider, model);
        }
    }
}
