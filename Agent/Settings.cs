using System.IO;
using System.Text.Json;

namespace TalosDesk.Agent;

/// <summary>
/// 模型接入配置。放在用户目录而不是程序目录:
/// 免安装版可能被放在只读路径下,而 key 也不该跟着仓库走。
/// </summary>
public sealed class Settings
{
    public string BaseUrl { get; set; } = "https://api.openai.com/v1";
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = "";

    /// <summary>一次对话里最多往返几步。防止模型陷在「看输出再试一次」里出不来。</summary>
    public int MaxSteps { get; set; } = 8;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(BaseUrl)
        && !string.IsNullOrWhiteSpace(ApiKey)
        && !string.IsNullOrWhiteSpace(Model);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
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
            var json = File.ReadAllText(FilePath);
            return JsonSerializer.Deserialize<Settings>(json, JsonOptions) ?? new Settings();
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
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, JsonOptions));
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存模型配置失败: {ex.Message}");
        }
    }
}
