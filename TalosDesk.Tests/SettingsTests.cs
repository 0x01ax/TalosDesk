using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 模型密钥的落盘形态:内存里是明文,文件里只能是 DPAPI 密文。
/// 这里用 <c>ToJson</c>/<c>FromJson</c> 走一遍真实序列化,不碰用户目录里的那份配置。
/// </summary>
public class SettingsTests
{
    [Fact]
    public void KeyNeverAppearsInPlaintextOnDisk()
    {
        var settings = new Settings { ApiKey = "sk-不应该出现在文件里", Model = "gpt-x" };

        var json = settings.ToJson();

        Assert.DoesNotContain("不应该出现在文件里", json);
        Assert.DoesNotContain("\"apiKey\"", json);
        Assert.Contains("apiKeyCipher", json);
    }

    [Fact]
    public void CipherRoundTripsBackToTheSameKey()
    {
        var saved = new Settings { ApiKey = "sk-round-trip", Model = "gpt-x" }.ToJson();

        var loaded = Settings.FromJson(saved);

        Assert.Equal("sk-round-trip", loaded.ApiKey);
        Assert.Equal("gpt-x", loaded.Model);
        Assert.True(loaded.IsConfigured);
    }

    [Fact]
    public void EmptyKeyWritesNoCipher()
    {
        var json = new Settings().ToJson();

        // 没配密钥就不该留个空的 apiKeyCipher 让人以为配过。
        Assert.DoesNotContain("apiKeyCipher", json);
    }

    [Fact]
    public void LegacyPlaintextKeyIsAdopted()
    {
        // 老版本写出来的样子:apiKey 明文。
        var loaded = Settings.FromJson("""{"apiKey":"sk-old","baseUrl":"https://x/v1","model":"m"}""");

        Assert.Equal("sk-old", loaded.ApiKey);
        Assert.True(loaded.IsConfigured);

        // 再存一次就只剩密文了 —— 迁移不会把明文带回去。
        Assert.DoesNotContain("sk-old", loaded.ToJson());
    }

    [Fact]
    public void UndecryptableCipherIsTreatedAsNotConfigured()
    {
        // 换机器/换用户之后密文解不开:当作没配,让用户重新填,而不是抛出去。
        var loaded = Settings.FromJson("""{"apiKeyCipher":"bm90LWEtcmVhbC1jaXBoZXI=","model":"m"}""");

        Assert.Equal("", loaded.ApiKey);
        Assert.False(loaded.IsConfigured);
    }
}
