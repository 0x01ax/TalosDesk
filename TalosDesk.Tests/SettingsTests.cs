using System.IO;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 模型配置的落盘形态:密钥按厂商隔离,内存里是明文,文件里只能是 DPAPI 密文。
/// 这里用 <c>ToJson</c>/<c>FromJson</c> 走一遍真实序列化,不碰用户目录里的那份配置。
/// </summary>
public class SettingsTests
{
    private static Settings WithProvider(string id, string key, string model = "m") => new()
    {
        ActiveProviderId = id,
        Providers =
        {
            [id] = new ProviderSettings
            {
                Enabled = true,
                BaseUrl = "https://x/v1",
                ApiKey = key,
                Model = model,
            },
        },
    };

    [Fact]
    public void KeyNeverAppearsInPlaintextOnDisk()
    {
        var settings = WithProvider("openai", "sk-不应该出现在文件里", "gpt-x");

        var json = settings.ToJson();

        Assert.DoesNotContain("不应该出现在文件里", json);
        Assert.Contains("apiKeyCipher", json);
    }

    [Fact]
    public void CipherRoundTripsBackToTheSameKey()
    {
        var saved = WithProvider("openai", "sk-round-trip", "gpt-x").ToJson();

        var loaded = Settings.FromJson(saved);

        Assert.Equal("sk-round-trip", loaded.Providers["openai"].ApiKey);
        Assert.Equal("gpt-x", loaded.Providers["openai"].Model);
        Assert.True(loaded.IsConfigured);
        Assert.Equal("gpt-x", loaded.ActiveEndpoint().Model);
    }

    [Fact]
    public void EmptyKeyWritesNoCipher()
    {
        var json = new Settings().ToJson();

        // 没配密钥就不该留个空的 apiKeyCipher 让人以为配过。
        Assert.DoesNotContain("apiKeyCipher", json);
    }

    [Fact]
    public void PerProviderKeysStayIsolated()
    {
        var settings = new Settings
        {
            Providers =
            {
                ["deepseek"] = new ProviderSettings { Enabled = true, BaseUrl = "https://d/v1", ApiKey = "sk-deep", Model = "deepseek-chat" },
                ["qwen"] = new ProviderSettings { Enabled = true, BaseUrl = "https://q/v1", ApiKey = "sk-qwen", Model = "qwen-plus" },
            },
        };

        var loaded = Settings.FromJson(settings.ToJson());

        // 每家的密钥回自家,绝不串。
        Assert.Equal("sk-deep", loaded.Providers["deepseek"].ApiKey);
        Assert.Equal("sk-qwen", loaded.Providers["qwen"].ApiKey);

        // 当前选中的厂商没配密钥时,接入点就是空的 —— 不会捡别家的钥匙。
        loaded.ActiveProviderId = "zhipu";
        Assert.Equal("", loaded.ActiveEndpoint().ApiKey);
        Assert.False(loaded.IsConfigured);
    }

    [Fact]
    public void LegacySingleProviderConfigMigratesIntoProviders()
    {
        // 1.0.53 及以前写出来的样子:顶层一份厂商配置 + 明文密钥。
        var loaded = Settings.FromJson(
            """{"providerId":"deepseek","apiKey":"sk-old","baseUrl":"https://x/v1","model":"m","format":"openai"}""");

        Assert.Equal("sk-old", loaded.Providers["deepseek"].ApiKey);
        Assert.True(loaded.Providers["deepseek"].Enabled);
        Assert.Equal("deepseek", loaded.ActiveProviderId);
        Assert.True(loaded.IsConfigured);

        // 再存一次就只剩密文了 —— 迁移不会把明文带回去。
        Assert.DoesNotContain("sk-old", loaded.ToJson());
    }

    [Fact]
    public void LegacyClaudeFormatMigratesToAnthropic()
    {
        var loaded = Settings.FromJson(
            """{"providerId":"anthropic","apiKeyCipher":"bm90LWEtcmVhbC1jaXBoZXI=","baseUrl":"https://a/v1","model":"claude-sonnet-4-5","format":"claude"}""");

        // 老的 "claude" 格式 id 归到 anthropic 协议。
        Assert.Equal("anthropic", loaded.Providers["anthropic"].Format);
        Assert.Equal(ChatFormat.Anthropic, loaded.ActiveEndpoint().Format);
    }

    [Fact]
    public void UndecryptableCipherIsTreatedAsNotConfigured()
    {
        // 换机器/换用户之后密文解不开:当作没配,让用户重新填,而不是抛出去。
        var loaded = Settings.FromJson(
            """{"providerId":"openai","apiKeyCipher":"bm90LWEtcmVhbC1jaXBoZXI=","baseUrl":"https://x/v1","model":"m"}""");

        Assert.Equal("", loaded.Providers["openai"].ApiKey);
        Assert.False(loaded.IsConfigured);
    }

    [Fact]
    public void VisionAndEmbeddingKeysAlsoStayCipherOnly()
    {
        var settings = new Settings
        {
            VisionApiKey = "sk-视觉明文不该落盘",
            EmbeddingApiKey = "sk-向量明文不该落盘",
        };

        var json = settings.ToJson();

        Assert.DoesNotContain("视觉明文", json);
        Assert.DoesNotContain("向量明文", json);
        Assert.Contains("visionApiKeyCipher", json);
        Assert.Contains("embeddingApiKeyCipher", json);

        var loaded = Settings.FromJson(json);
        Assert.Equal("sk-视觉明文不该落盘", loaded.VisionApiKey);
        Assert.Equal("sk-向量明文不该落盘", loaded.EmbeddingApiKey);
    }

    [Fact]
    public void VisionRequiresAllThreeFields()
    {
        var settings = new Settings { VisionBaseUrl = "https://x/v1", VisionModel = "vl" };
        Assert.False(settings.IsVisionConfigured);

        settings.VisionApiKey = "sk-x";
        Assert.True(settings.IsVisionConfigured);
    }

    [Fact]
    public void EmbeddingRequiresAllThreeFields()
    {
        var settings = new Settings { EmbeddingBaseUrl = "https://x/v1", EmbeddingApiKey = "sk-x" };
        Assert.False(settings.IsEmbeddingConfigured);

        settings.EmbeddingModel = "embed";
        Assert.True(settings.IsEmbeddingConfigured);
    }

    [Fact]
    public void VisionEndpointCopiesVisionFieldsAndDisablesThinking()
    {
        var settings = new Settings
        {
            ActiveProviderId = "deepseek",
            Providers = { ["deepseek"] = new ProviderSettings { Enabled = true, ThinkingEnabled = true } },
            VisionBaseUrl = "https://vl/v1",
            VisionModel = "vl-model",
            VisionApiKey = "sk-vl",
            VisionFormat = "claude",
        };

        var vision = settings.VisionEndpoint();

        Assert.Equal("https://vl/v1", vision.BaseUrl);
        Assert.Equal("vl-model", vision.Model);
        Assert.Equal("sk-vl", vision.ApiKey);
        Assert.Equal(ChatFormat.Anthropic, vision.Format);
        Assert.False(vision.ThinkingEnabled);
        Assert.Equal(ProviderCatalog.CustomId, vision.ProviderId);
    }

    [Fact]
    public void ModelParamsOverrideBeatsKnownReference()
    {
        var settings = new Settings();

        // 没设过 → 回落到内置参考值(claude 200K),最大输出为 null。
        var (ctx0, max0) = settings.EffectiveModelParams("anthropic", "claude-sonnet-4-5");
        Assert.Equal(200_000, ctx0);
        Assert.Null(max0);

        // 用户改过 → 覆盖值压过参考值。
        settings.SetModelParams("anthropic", "claude-sonnet-4-5", 1234, 567);
        var (ctx1, max1) = settings.EffectiveModelParams("anthropic", "claude-sonnet-4-5");
        Assert.Equal(1234, ctx1);
        Assert.Equal(567, max1);

        // 两个都清空 → 这条被删掉,又回落到参考值。
        settings.SetModelParams("anthropic", "claude-sonnet-4-5", null, null);
        Assert.False(settings.ModelParams.ContainsKey(Settings.ModelKey("anthropic", "claude-sonnet-4-5")));
        Assert.Equal(200_000, settings.EffectiveModelParams("anthropic", "claude-sonnet-4-5").ContextWindow);
    }

    [Fact]
    public void ModelParamsRoundTripThroughJson()
    {
        var settings = new Settings();
        settings.SetModelParams("custom", "my-model", 32000, 4096);

        var loaded = Settings.FromJson(settings.ToJson());

        var (ctx, maxOut) = loaded.EffectiveModelParams("custom", "my-model");
        Assert.Equal(32000, ctx);
        Assert.Equal(4096, maxOut);
    }

    [Fact]
    public void TokenFactorsRoundTripAndSeedIntoCalibration()
    {
        var settings = new Settings();
        settings.TokenFactors["deepseek::deepseek-chat"] = 1.35;

        var loaded = Settings.FromJson(settings.ToJson());
        Assert.Equal(1.35, loaded.TokenFactors["deepseek::deepseek-chat"]);

        // 灌回内存后估算器认得这个系数:重启不丢校准结果就靠这一步。
        try
        {
            TokenCalibration.Seed(loaded.TokenFactors);
            Assert.Equal(1.35, TokenCalibration.Factor("deepseek::deepseek-chat"));
        }
        finally
        {
            TokenCalibration.Reset();
        }
    }

    [Fact]
    public void ActiveEndpointCarriesModelParams()
    {
        var settings = WithProvider("custom", "sk-x", "my-model");
        settings.SetModelParams("custom", "my-model", 50000, 2048);

        var ep = settings.ActiveEndpoint();

        Assert.Equal(50000, ep.ContextWindow);
        Assert.Equal(2048, ep.MaxOutputTokens);
    }

    [Fact]
    public void UnknownModelDefaultsTo200K()
    {
        var settings = new Settings();

        // 认不出的模型也能拿到 200K 默认值,不再是 null。
        var (ctx, maxOut) = settings.EffectiveModelParams("sensenova", "sensenova-6.8-flash-lite");
        Assert.Equal(200_000, ctx);
        Assert.Null(maxOut);

        // 用户设置压过默认值。
        settings.SetModelParams("sensenova", "sensenova-6.8-flash-lite", 128_000, null);
        Assert.Equal(128_000, settings.EffectiveModelParams("sensenova", "sensenova-6.8-flash-lite").ContextWindow);
    }

    [Fact]
    public void VisionAvailableWhenActiveModelSupportsVision()
    {
        var settings = new Settings();
        settings.Providers["sensenova"] = new ProviderSettings
        {
            Enabled = true,
            BaseUrl = "https://api.example.com",
            ApiKey = "sk-test",
            Model = "sensenova-6.8-flash",
        };
        settings.ActiveProviderId = "sensenova";

        // 没配独立视觉端点,但主模型支持视觉 → IsVisionAvailable=true
        Assert.False(settings.IsVisionConfigured);
        Assert.True(settings.IsVisionAvailable);

        // EffectiveVisionEndpoint 回落到 ActiveEndpoint
        var ep = settings.EffectiveVisionEndpoint();
        Assert.Equal("sensenova-6.8-flash", ep.Model);
    }

    // ---- 模型请求的出网代理 ----

    [Fact]
    public void ProviderProxyOverridesGlobalAndCanForceDirect()
    {
        // 海外中转站与国内直连可达的厂商会同时存在,所以要有「全局默认 + 厂商覆盖」。
        var settings = new Settings { ProxyId = "global-1" };
        var entry = new ProviderSettings();

        Assert.Equal("global-1", settings.ResolveProxyId("openai", entry)); // 没选就跟随全局

        entry.ProxyId = "own-1";
        Assert.Equal("own-1", settings.ResolveProxyId("openai", entry)); // 这一家单走一条

        entry.ProxyId = Settings.DirectProxyId;
        Assert.Equal("", settings.ResolveProxyId("openai", entry)); // 全局有代理,这一家强制直连

        settings.ProxyId = "";
        Assert.Equal("", settings.ResolveProxyId("openai", new ProviderSettings()));
    }

    [Fact]
    public void ProxySelectionSurvivesRoundTrip()
    {
        var settings = WithProvider("openai", "sk-1", "gpt-x");
        settings.ProxyId = "global-1";
        settings.Providers["openai"].ProxyId = "own-1";

        var loaded = Settings.FromJson(settings.ToJson());

        Assert.Equal("global-1", loaded.ProxyId);
        Assert.Equal("own-1", loaded.Providers["openai"].ProxyId);
    }

    [Fact]
    public void SaveIsAtomicAndLeavesNoTempFile()
    {
        // 走临时路径,不碰用户目录里的那份真配置。
        var dir = Path.Combine(Path.GetTempPath(), "talos-settings-" + Guid.NewGuid().ToString("N")[..8]);
        var path = Path.Combine(dir, "settings.json");
        try
        {
            var settings = WithProvider("openai", "sk-atomic", "gpt-x");
            settings.Save(path);

            Assert.True(File.Exists(path));
            Assert.False(File.Exists(path + ".tmp"));

            // 再存一次:Move 覆盖已有文件不抛,读回来还是同一份。
            settings.Save(path);
            var loaded = Settings.FromJson(File.ReadAllText(path));
            Assert.Equal("sk-atomic", loaded.Providers["openai"].ApiKey);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 清不掉就算了 */ }
        }
    }
}
