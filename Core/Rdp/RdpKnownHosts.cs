using System.IO;
using System.Text;
using System.Text.Json;

namespace TalosDesk.Rdp;

/// <summary>一条已记录的 RDP 服务端证书指纹(SHA-256 大写十六进制)。</summary>
public sealed record RdpKnownHostEntry(string Host, int Port, string Fingerprint)
{
    public string Target => $"{Host}:{Port}";
}

/// <summary>
/// 记住见过的 RDP 服务端证书指纹,按 host:port 存(TOFU)。
///
/// 与 SSH 的 KnownHosts 分开一个文件:两边指纹格式不同(这里是 SHA-256 大写十六进制),
/// 而且 RDP 的语义是「指纹变化必须人工确认」,不是 SSH 默认自动替换。
/// 所有写入都先 Flush(true) 再原子替换,避免断电留下半份 JSON。
/// </summary>
public static class RdpKnownHosts
{
    private static readonly object Sync = new();
    private static readonly Dictionary<string, string> Map = new(StringComparer.OrdinalIgnoreCase);
    private static bool _loaded;
    private static string? _testFilePath;

    private static string FilePath => _testFilePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "rdp_certs.json");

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
                if (string.Equals(existing, fingerprint, StringComparison.OrdinalIgnoreCase))
                    return false;
                throw new InvalidOperationException($"{host}:{port} 已记录其它 RDP 证书指纹,不能自动覆盖");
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

    /// <summary>人工确认指纹变化后替换记录。</summary>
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

    /// <summary>全部记录,按主机名排序。主机指纹页直接用。</summary>
    public static IReadOnlyList<RdpKnownHostEntry> List()
    {
        lock (Sync)
        {
            EnsureLoaded();
            var list = new List<RdpKnownHostEntry>(Map.Count);
            foreach (var pair in Map)
            {
                // host 本身可能带冒号(IPv6),所以从右边找最后一个分隔符。
                var split = pair.Key.LastIndexOf(':');
                if (split <= 0 || !int.TryParse(pair.Key[(split + 1)..], out var port))
                    continue;
                list.Add(new RdpKnownHostEntry(pair.Key[..split], port, pair.Value));
            }

            return list
                .OrderBy(e => e.Host, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Port)
                .ToList();
        }
    }

    /// <summary>移除记录(人工忘记旧指纹后重新 TOFU)。</summary>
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
                AppLog.Write($"清理 RDP 证书指纹临时文件失败: {ex.Message}");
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
            AppLog.Write($"读取 RDP 证书指纹失败: {ex.Message}");
        }
    }

    private static string Key(string host, int port) =>
        $"{host.Trim().TrimEnd('.').ToLowerInvariant()}:{port}";
}
