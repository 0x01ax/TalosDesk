using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Hosts;

namespace TalosDesk.Agent;

/// <summary>
/// 模型接入配置。放在用户目录而不是程序目录:
/// 免安装版可能被放在只读路径下,而 key 也不该跟着仓库走。
/// </summary>
public sealed class Settings
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";

    /// <summary>
    /// 接口密钥。只在内存里是明文:落盘一律走 <see cref="ApiKeyCipher"/>,与设备口令同一套 DPAPI,
    /// 换机器或换用户都解不开。
    /// </summary>
    [JsonIgnore]
    public string ApiKey { get; set; } = "";

    /// <summary>DPAPI 加密后的密钥,只有当前用户能解开。</summary>
    public string? ApiKeyCipher { get; set; }

    /// <summary>
    /// 老版本写在 settings.json 里的明文密钥。只为了读进来做一次迁移,
    /// 下次保存时就被 <see cref="ApiKeyCipher"/> 取代(存盘前置空)。
    /// </summary>
    [JsonPropertyName("apiKey")]
    public string? LegacyApiKey { get; set; }

    public string Model { get; set; } = "";

    /// <summary>一次对话里最多往返几步。防止模型陷在「看输出再试一次」里出不来。</summary>
    public int MaxSteps { get; set; } = 8;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(Model);

    /// <summary>读到了老版本的明文密钥:下次保存时要把它换成密文。</summary>
    private bool _plaintextKeyFound;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        // 密钥没配时 ApiKeyCipher 是 null,别把 "apiKeyCipher": null 写进文件充数。
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Directory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk");

    public static string FilePath => Path.Combine(Directory, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new Settings();

            var settings = FromJson(File.ReadAllText(FilePath));

            // 老版本的明文密钥:已经用上了,顺手重存一次换成密文,免得明文一直留在盘上。
            if (settings._plaintextKeyFound)
                settings.Save();

            return settings;
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取模型配置失败: {ex.Message}");
            return new Settings();
        }
    }

    public void Save()
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(FilePath, ToJson());
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存模型配置失败: {ex.Message}");
        }
    }

    /// <summary>把 JSON 读成配置,顺手把密钥解出来(密文解不开就当作没配)。</summary>
    internal static Settings FromJson(string json)
    {
        var settings = JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();

        if (!string.IsNullOrEmpty(settings.LegacyApiKey))
        {
            settings.ApiKey = settings.LegacyApiKey;
            settings.LegacyApiKey = null;
            settings._plaintextKeyFound = true;
        }
        else
        {
            settings.ApiKey = Open(settings.ApiKeyCipher);
        }

        return settings;
    }

    /// <summary>序列化成落盘用的 JSON:密钥只以密文出现,加密失败就宁可不存。</summary>
    internal string ToJson()
    {
        ApiKeyCipher = string.IsNullOrEmpty(ApiKey) ? null : SecretProtector.Protect(ApiKey);
        LegacyApiKey = null;
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    private static string Open(string? cipher)
    {
        if (string.IsNullOrEmpty(cipher))
            return "";

        try
        {
            return SecretProtector.Unprotect(cipher);
        }
        catch (Exception ex)
        {
            // 换了用户或换了机器就解不开 —— 这不是失败现场,提示一句让人重新填就行。
            AppLog.Write($"解密模型密钥失败: {ex.Message}");
            return "";
        }
    }
}
