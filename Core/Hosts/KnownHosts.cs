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
/// Pin 用于首次写入;Replace 用于严格模式人工确认或自动更新策略下的替换。
/// 所有写入都先 Flush(true) 再原子替换,避免断电留下半份 JSON。
/// </summary>
public static class KnownHosts
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;

    private static string? _testFilePath;

    private static string FilePath => _testFilePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "known_hosts.json");

    /// <summary>单测隔离到临时目录;生产代码没有调用方。</summary>
    internal static void ResetForTests(string? filePath)
    {
        lock (Sync)
        {
            _testFilePath = filePath;
            Map.Clear();
            _loaded = false;
        }
    }

    public static string? Get(string host, int port)
    {
        lock (Sync)
        {
            EnsureLoaded();
            return Map.TryGetValue(Key(host, port), out var fingerprint) ? fingerprint : null;
        }
    }

    /// <summary>首次写入;已有不同指纹时拒绝覆盖。</summary>
    public static bool Pin(string host, int port, string fingerprint)
    {
        lock (Sync)
        {
            EnsureLoaded();
            var key = Key(host, port);
            if (Map.TryGetValue(key, out var existing))
            {
                if (string.Equals(existing, fingerprint, StringComparison.Ordinal))
                    return false;
                throw new InvalidOperationException($"{host}:{port} 已 Pin 其它主机密钥,不能自动覆盖");
            }

            Map[key] = fingerprint;
            try
            {
                Persist();
            }
            catch
            {
                Map.Remove(key);
                throw;
            }
            return true;
        }
    }

    /// <summary>严格模式人工确认或自动更新策略下的受控替换。</summary>
    public static void Replace(string host, int port, string fingerprint)
    {
        lock (Sync)
        {
            EnsureLoaded();
            var key = Key(host, port);
            var existed = Map.TryGetValue(key, out var previous);
            Map[key] = fingerprint;
            try
            {
                Persist();
            }
            catch
            {
                if (existed)
                    Map[key] = previous!;
                else
                    Map.Remove(key);
                throw;
            }
        }
    }

    /// <summary>兼容旧调用方;语义收紧为 Pin,不再覆盖不同指纹。</summary>
    public static void Set(string host, int port, string fingerprint) => Pin(host, port, fingerprint);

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
            var key = Key(host, port);
            if (!Map.Remove(key, out var previous))
                return;
            try
            {
                Persist();
            }
            catch
            {
                Map[key] = previous;
                throw;
            }
        }
    }

    private static void Persist()
    {
        var path = FilePath;
        var directory = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(directory);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = new UTF8Encoding(false).GetBytes(
                    JsonSerializer.Serialize(Map, new JsonSerializerOptions { WriteIndented = true }));
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temp))
                    File.Delete(temp);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                AppLog.Write($"清理主机指纹临时文件失败: {ex.Message}");
            }
            throw;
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

    private static string Key(string host, int port) =>
        $"{host.Trim().TrimEnd('.').ToLowerInvariant()}:{port}";
}
