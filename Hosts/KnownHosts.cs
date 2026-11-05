using System.IO;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Hosts;

/// <summary>一条已记录的主机密钥。指纹是 SHA256 的 base64,与日志里打的一致。</summary>
public sealed record KnownHostEntry(string Host, int Port, string Fingerprint)
{
    public string Target => $"{Host}:{Port}";
}

/// <summary>
/// 记住见过的主机密钥指纹,按 host:port 存。
///
/// 网络设备重装固件后密钥会变,所以"变了就连不上"这件事必须能关 ——
/// 关掉之后这里只记录不阻断,免得维护窗口里寸步难行。
/// </summary>
public static class KnownHosts
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "known_hosts.json");

    public static string? Get(string host, int port)
    {
        lock (Sync)
        {
            EnsureLoaded();
            return Map.TryGetValue(Key(host, port), out var fingerprint) ? fingerprint : null;
        }
    }

    public static void Set(string host, int port, string fingerprint)
    {
        lock (Sync)
        {
            EnsureLoaded();
            var key = Key(host, port);
            if (Map.TryGetValue(key, out var existing) && string.Equals(existing, fingerprint, StringComparison.Ordinal))
                return;

            Map[key] = fingerprint;
            Persist();
        }
    }

    /// <summary>全部记录,按主机名排序。Known Hosts 页面直接用。</summary>
    public static IReadOnlyList<KnownHostEntry> List()
    {
        lock (Sync)
        {
            EnsureLoaded();
            var list = new List<KnownHostEntry>(Map.Count);
            foreach (var pair in Map)
            {
                // host 本身可能带冒号(IPv6),所以从右边找最后一个分隔符。
                var split = pair.Key.LastIndexOf(':');
                if (split <= 0 || !int.TryParse(pair.Key[(split + 1)..], out var port))
                    continue;
                list.Add(new KnownHostEntry(pair.Key[..split], port, pair.Value));
            }

            return list
                .OrderBy(e => e.Host, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Port)
                .ToList();
        }
    }

    public static void Remove(string host, int port)
    {
        lock (Sync)
        {
            EnsureLoaded();
            if (!Map.Remove(Key(host, port)))
                return;
            Persist();
        }
    }

    private static void Persist()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Map, new JsonSerializerOptions { WriteIndented = true }),
                new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存主机指纹失败: {ex.Message}");
        }
    }

    private static void EnsureLoaded()
    {
        if (_loaded)
            return;
        _loaded = true;

        try
        {
            if (!File.Exists(FilePath))
                return;

            var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(FilePath));
            if (parsed is null)
                return;

            foreach (var pair in parsed)
                Map[pair.Key] = pair.Value;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取主机指纹失败: {ex.Message}");
        }
    }

    private static string Key(string host, int port) => $"{host}:{port}";
}
