using System.ComponentModel;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Hosts;

namespace TalosDesk.Tunnel;

/// <summary>
/// 一个订阅源。地址里的 token 等价于机场账号口令:内存里是明文,
/// 落盘走 DPAPI 密文(<see cref="UrlCipher"/>),界面上展示时把 token 段打码。
/// </summary>
public sealed class SubscriptionSource
{
    private string _url = "";

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";

    /// <summary>内存里的明文地址。不落盘 —— 见 <see cref="UrlCipher"/>。</summary>
    [JsonIgnore]
    public string Url
    {
        get => _url;
        set => _url = value is null ? "" : value.Trim();
    }

    /// <summary>
    /// 落盘字段:DPAPI 密文。卡上显示的是打码地址,同步时用 <see cref="Url"/> 的明文。
    /// 换机器/换用户解不开时回落成空,让用户重新填一次,而不是拿乱码去请求。
    /// </summary>
    public string UrlCipher
    {
        get => string.IsNullOrEmpty(_url) ? "" : SecretProtector.Protect(_url);
        set
        {
            _url = "";
            UrlUnreadable = false;
            if (string.IsNullOrEmpty(value))
                return;

            try
            {
                _url = SecretProtector.Unprotect(value).Trim();
            }
            catch (Exception ex) when (ex is FormatException or Win32Exception or System.Security.Cryptography.CryptographicException)
            {
                UrlUnreadable = true;
                AppLog.Write($"订阅地址解密失败,需要重新填一次: {ex.Message}");
            }
        }
    }

    /// <summary>密文解不开(换了机器/用户)。界面据此提示「请重新填地址」。</summary>
    [JsonIgnore]
    public bool UrlUnreadable { get; private set; }

    /// <summary>
    /// 升级前版本把地址明文写在 "url" 里。读进来当明文用,下次存盘自动转成密文;
    /// get 永远返回 null,叠加 WhenWritingNull 后就不会再往文件里写明文。
    /// </summary>
    [JsonPropertyName("url")]
    public string? LegacyUrl
    {
        get => null;
        set
        {
            if (!string.IsNullOrWhiteSpace(value) && _url.Length == 0)
                _url = value.Trim();
        }
    }

    /// <summary>定时同步开着还是只有手动刷新。默认开:订阅的意义就在于「它变了我也跟着变」。</summary>
    public bool AutoSync { get; set; } = true;

    /// <summary>刷新间隔,分钟。用户可以自己填,不给一堆固定档位。默认 6 小时。</summary>
    public int IntervalMinutes { get; set; } = 360;

    public DateTime? LastSync { get; set; }

    /// <summary>上次失败的原因;成功就清空。</summary>
    public string LastError { get; set; } = "";

    /// <summary>连续失败次数,用于退避。</summary>
    public int FailureCount { get; set; }

    /// <summary>下一次该试的时间(含退避)。</summary>
    public DateTime? NextAttempt { get; set; }

    /// <summary>上次同步的一句话结果,卡片上直接显示。</summary>
    public string LastSummary { get; set; } = "";

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? MaskedUrl : Name;

    /// <summary>
    /// 打码后的地址:只留机场域名。订阅地址里的 token 等于口令,
    /// 连前缀都不该出现在卡片上 —— 要区分多个源就给它起个名字。
    /// </summary>
    [JsonIgnore]
    public string MaskedUrl
    {
        get
        {
            if (string.IsNullOrWhiteSpace(Url))
                return "(还没填地址)";

            if (Uri.TryCreate(Url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
                return uri.Host + "/…";

            return Url.Length <= 24 ? Url : Url[..24] + "…";
        }
    }

    [JsonIgnore]
    public string IntervalText => IntervalMinutes switch
    {
        <= 0 => "不定时",
        < 60 => $"每 {IntervalMinutes} 分钟",
        < 1440 when IntervalMinutes % 60 == 0 => $"每 {IntervalMinutes / 60} 小时",
        _ when IntervalMinutes % 1440 == 0 => $"每 {IntervalMinutes / 1440} 天",
        _ => $"每 {IntervalMinutes / 60} 小时 {IntervalMinutes % 60} 分",
    };
}

/// <summary>订阅源清单,落在 %APPDATA%\TalosDesk\subscriptions.json。</summary>
public sealed class SubscriptionStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        // 只为让 LegacyUrl(get 恒 null) 不被写出去;其余字段都有默认值,不受影响。
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly List<SubscriptionSource> _sources = new();

    public SubscriptionStore()
    {
    }

    /// <summary>带着一份清单起一个临时实例 —— 单测存到临时路径时用,不碰单例。</summary>
    internal SubscriptionStore(IEnumerable<SubscriptionSource> seed) => _sources.AddRange(seed);

    public static SubscriptionStore Instance { get; } = new();

    public IReadOnlyList<SubscriptionSource> Sources => _sources;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "subscriptions.json");

    public void Load()
    {
        _sources.Clear();
        _sources.AddRange(Read(FilePath));
    }

    /// <summary>只读地读出一份清单,不碰单例(单测用临时路径走这里)。</summary>
    internal static List<SubscriptionSource> Read(string path)
    {
        try
        {
            if (!File.Exists(path))
                return new List<SubscriptionSource>();

            return JsonSerializer.Deserialize<List<SubscriptionSource>>(File.ReadAllText(path), JsonOptions)
                   ?? new List<SubscriptionSource>();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取订阅源失败: {ex.Message}");
            return new List<SubscriptionSource>();
        }
    }

    public void Save() => Save(FilePath);

    internal void Save(string path)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_sources, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存订阅源失败: {ex.Message}");
        }
    }

    public SubscriptionSource? Find(string? id) => string.IsNullOrWhiteSpace(id)
        ? null
        : _sources.FirstOrDefault(s => s.Id == id);

    public void Upsert(SubscriptionSource source)
    {
        var index = _sources.FindIndex(s => s.Id == source.Id);
        if (index >= 0)
            _sources[index] = source;
        else
            _sources.Add(source);
        Save();
    }

    /// <summary>删订阅源;已经导进来的代理设置不动 —— 那是用户手里的东西,不是订阅的一部分。</summary>
    public void Remove(SubscriptionSource source)
    {
        if (_sources.RemoveAll(s => s.Id == source.Id) > 0)
            Save();
    }
}
