using System.IO;
using TalosDesk.Tunnel;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 订阅源清单的落盘形态:地址里的 token 等价于机场账号口令,文件里只能是 DPAPI 密文。
/// 这里用临时目录走一遍真实的存盘/读盘,不碰 %APPDATA% 里那一份。
/// </summary>
public class SubscriptionStoreTests
{
    private const string Url = "https://sub.example.com/api/v1/client/subscribe?token=token123";

    [Fact]
    public void UrlIsSealedOnDiskAndComesBackIntact()
    {
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "subscriptions.json");

        var store = new SubscriptionStore(new[] { new SubscriptionSource { Name = "机场", Url = Url } });
        store.Save(path);

        var json = File.ReadAllText(path);
        Assert.DoesNotContain("token123", json);
        Assert.Contains("UrlCipher", json);

        var loaded = Assert.Single(SubscriptionStore.Read(path));
        Assert.Equal(Url, loaded.Url);
        Assert.Equal("机场", loaded.Name);
    }

    [Fact]
    public void LegacyPlaintextUrlLoadsAndGetsSealedOnNextSave()
    {
        // 升级前的文件里是明文 "url":读得出来,存一次就转成密文。
        using var dir = new TempDir();
        var path = Path.Combine(dir.Path, "subscriptions.json");
        File.WriteAllText(path, """
            [{"Id":"a","Name":"旧的","url":"https://old.example.com/sub?token=legacy9","AutoSync":true,"IntervalMinutes":720}]
            """);

        var loaded = SubscriptionStore.Read(path);
        var source = Assert.Single(loaded);
        Assert.Equal("https://old.example.com/sub?token=legacy9", source.Url);

        new SubscriptionStore(loaded).Save(path);

        var json = File.ReadAllText(path);
        Assert.DoesNotContain("legacy9", json);
        Assert.DoesNotContain("\"url\":", json);
    }

    [Fact]
    public void UnreadableCipherFallsBackToEmptyAndFlagsItself()
    {
        // 换了机器/用户,DPAPI 解不开:宁可当没填,也不能拿乱码去请求订阅。
        var source = new SubscriptionSource { UrlCipher = "bm90LWEtcmVhbC1jaXBoZXI=" };

        Assert.Equal("", source.Url);
        Assert.True(source.UrlUnreadable);
        Assert.Equal("", source.UrlCipher); // 再存盘时不会把垃圾原样写回去
    }

    [Fact]
    public void DefaultIntervalIsSixHours()
    {
        var source = new SubscriptionSource();

        Assert.True(source.AutoSync);
        Assert.Equal(360, source.IntervalMinutes);
        Assert.Equal("每 6 小时", source.IntervalText);
    }

    [Fact]
    public void MaskedUrlKeepsOnlyTheHost()
    {
        var source = new SubscriptionSource { Url = Url };

        Assert.Equal("sub.example.com/…", source.MaskedUrl);
        Assert.Equal("sub.example.com/…", source.DisplayName); // 没起名字就显打码地址
    }

    private sealed class TempDir : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), "talos-sub-" + Guid.NewGuid().ToString("N")[..8]);

        public TempDir() => Directory.CreateDirectory(Path);

        public void Dispose()
        {
            try { Directory.Delete(Path, recursive: true); } catch { /* 清不掉就算了 */ }
        }
    }
}
