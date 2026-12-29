using System.Security.Cryptography;
using System.Text.Json;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>远程协助连接历史条目:只记真正连成功过的主机,协助码去重、最新在前。</summary>
public sealed record TalosHistoryEntry(string Code, string VerifyCode, string Address, DateTimeOffset LastUsedUtc, bool Direct = false);

/// <summary>
/// TalosLink 连接历史加密落盘(taloslink-history.dat),由平台凭据保护器整体加密。
/// 保存上次成功的验证码供双击直接重连;短期码轮换失效后由会话页重输并回填更新。
/// </summary>
public static class TalosHistoryStore
{
    private static readonly object Gate = new();
    private static List<TalosHistoryEntry> _snapshot = new();

    public const string FileName = "taloslink-history.dat";
    public const int MaxEntries = 20;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };

    /// <summary>历史有写入时触发(可能在后台线程),界面订阅后自行切回 UI 线程。</summary>
    public static event Action? Changed;

    public static List<TalosHistoryEntry> Load()
    {
        if (PlatformServices.Secrets is not { } secrets || PlatformServices.Paths?.DataDirectory is not { } root)
            return new List<TalosHistoryEntry>();
        var list = LoadFrom(Path.Combine(root, FileName), secrets);
        lock (Gate) _snapshot = list.ToList();
        return list;
    }

    public static List<TalosHistoryEntry> Current()
    {
        lock (Gate) return _snapshot.ToList();
    }

    public static void Record(string code, string verifyCode, string address, bool direct = false)
    {
        try
        {
            var secrets = PlatformServices.Secrets ?? throw new InvalidOperationException("设备凭据保护器未注册");
            var root = PlatformServices.Paths?.DataDirectory ?? throw new InvalidOperationException("应用数据目录未注册");
            var path = Path.Combine(root, FileName);
            List<TalosHistoryEntry> merged;
            lock (Gate)
            {
                merged = Merge(LoadFrom(path, secrets), new TalosHistoryEntry(code, verifyCode, address, DateTimeOffset.UtcNow, direct));
                SaveTo(path, merged, secrets);
                _snapshot = merged.ToList();
            }
            Changed?.Invoke();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or CryptographicException)
        {
            AppLog.Write("保存 TalosLink 连接历史失败: " + ex.Message);
        }
    }

    internal static List<TalosHistoryEntry> Merge(IEnumerable<TalosHistoryEntry>? existing, TalosHistoryEntry incoming)
    {
        var result = Sanitize(new List<TalosHistoryEntry> { incoming });
        if (result.Count == 0) return Sanitize(existing);
        var entry = result[0];
        var rest = new List<TalosHistoryEntry> { entry };
        if (existing is not null)
        {
            foreach (var item in existing)
            {
                if (item is null || string.Equals(item.Code, entry.Code, StringComparison.Ordinal)) continue;
                rest.Add(item);
            }
        }
        return Sanitize(rest);
    }

    internal static List<TalosHistoryEntry> LoadFrom(string path, ISecretProtector secrets)
    {
        try
        {
            if (!File.Exists(path)) return new List<TalosHistoryEntry>();
            var json = secrets.Unprotect(File.ReadAllText(path));
            var items = JsonSerializer.Deserialize<List<TalosHistoryEntry>>(json, JsonOptions);
            return Sanitize(items);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or FormatException or JsonException)
        {
            AppLog.Write("读取 TalosLink 连接历史失败: " + ex.Message);
            return new List<TalosHistoryEntry>();
        }
    }

    internal static void SaveTo(string path, IEnumerable<TalosHistoryEntry> entries, ISecretProtector secrets)
    {
        var clean = Sanitize(entries);
        var cipher = secrets.Protect(JsonSerializer.Serialize(clean, JsonOptions));
        lock (Gate)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, cipher);
            File.Move(temp, path, overwrite: true);
        }
    }

    private static List<TalosHistoryEntry> Sanitize(IEnumerable<TalosHistoryEntry>? source)
    {
        var clean = new List<TalosHistoryEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (source is not null)
        {
            foreach (var item in source.OrderByDescending(i => i?.LastUsedUtc ?? DateTimeOffset.MinValue))
            {
                if (item is null) continue;
                var code = TalosAssistCode.Normalize(item.Code ?? "");
                if (code.Length is < 6 or > 64 || !seen.Add(code)) continue;
                var verify = TalosVerifyCode.Normalize(item.VerifyCode);
                if (!TalosVerifyCode.IsValid(verify)) verify = "";
                var address = (item.Address ?? "").Trim();
                if (address.Length > 128) address = address[..128];
                clean.Add(new TalosHistoryEntry(code, verify, address, item.LastUsedUtc, item.Direct));
                if (clean.Count >= MaxEntries) break;
            }
        }
        return clean;
    }
}
