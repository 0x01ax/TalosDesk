using System.IO;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Remote;

/// <summary>用户自定义的一条远程组合键:显示名 + keysym 序列(按下顺序)。</summary>
public sealed class RemoteKeyEntry
{
    public string Label { get; set; } = "";

    public List<int> Keysyms { get; set; } = new();
}

/// <summary>
/// 自定义远程组合键的落盘(ApplicationData\TalosDesk\remote-keys.json)。
///
/// 【为什么不塞进 preferences.json】
/// 那份文件是「窗口外观」偏好,加一个按键清单会把两个互不相干的东西绑在一起;
/// 设备/转发/代理各有自己的 json,这里跟随同一套约定。
///
/// 【为什么存 keysym 而不是「Ctrl+Alt+F5」文本】
/// 文本要再解析一次,单按 Win 这类修饰键还翻不回来(Key 枚举里没有 "Win");
/// 直接用 keysym 序列,发送路径原样就能用,存什么发什么。
/// </summary>
public static class RemoteKeyStore
{
    /// <summary>最多留这么多条,防止配置文件被灌爆后菜单长得没法用。</summary>
    internal const int MaxEntries = 16;

    /// <summary>keysym 序列最长这么多个键(修饰键最多 4 个 + 主键)。</summary>
    internal const int MaxKeysyms = 6;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "remote-keys.json");

    /// <summary>读清单。读不出来就当没配过,不该因为配置文件坏了就连远程会话都用不了。</summary>
    public static List<RemoteKeyEntry> Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return [];

            var list = JsonSerializer.Deserialize<List<RemoteKeyEntry>>(File.ReadAllText(FilePath), JsonOptions);
            return list is null ? [] : Sanitize(list);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取自定义远程按键失败: {ex.Message}");
            return [];
        }
    }

    /// <summary>整组写回(先写临时文件再替换),返回真正落盘的干净清单。</summary>
    public static List<RemoteKeyEntry> Save(IEnumerable<RemoteKeyEntry> entries)
    {
        var clean = Sanitize(entries);
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(clean, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存自定义远程按键失败: {ex.Message}");
        }

        return clean;
    }

    /// <summary>
    /// 配置文件是用户能手改的:丢掉空键码、超长的、重复的,名字补齐。
    /// 同一组 keysym 只留第一条 —— 重复项在菜单里看着就是「点了没区别」。
    /// </summary>
    internal static List<RemoteKeyEntry> Sanitize(IEnumerable<RemoteKeyEntry> entries)
    {
        var clean = new List<RemoteKeyEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (clean.Count >= MaxEntries)
                break;
            if (entry is null)
                continue;

            var keysyms = (entry.Keysyms ?? [])
                .Where(k => k > 0 && k <= 0x10FFFF)
                .Take(MaxKeysyms)
                .ToList();
            if (keysyms.Count == 0)
                continue;

            var signature = string.Join(',', keysyms);
            if (!seen.Add(signature))
                continue;

            var label = (entry.Label ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (label.Length == 0)
                label = RemoteKeys.DescribeKeysyms(keysyms);
            if (label.Length > 32)
                label = label[..32];

            clean.Add(new RemoteKeyEntry { Label = label, Keysyms = keysyms });
        }

        return clean;
    }
}
