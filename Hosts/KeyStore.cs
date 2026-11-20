using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>
/// 一条私钥登记。只存路径与解析结果,不存密钥内容本身 ——
/// 私钥留在磁盘原处,权限由文件系统管,拷走 devices.json/keys.json 拿不到任何私密材料。
/// </summary>
public sealed class KeyRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";

    public string Path { get; set; } = "";

    /// <summary>登记时解析出的算法名,如 ssh-ed25519 / rsa-sha2-256。</summary>
    public string Algorithm { get; set; } = "";

    /// <summary>给人看的一句话,如 ED25519 / RSA 3072。</summary>
    public string Summary { get; set; } = "";

    /// <summary>公钥指纹 SHA256:base64,和 OpenSSH 的显示格式一致。</summary>
    public string Fingerprint { get; set; } = "";

    public string Note { get; set; } = "";

    public DateTime AddedAt { get; set; } = DateTime.Now;

    [JsonIgnore]
    public bool Exists => !string.IsNullOrWhiteSpace(Path) && File.Exists(Path);

    [JsonIgnore]
    public string DisplayName => string.IsNullOrWhiteSpace(Name) ? System.IO.Path.GetFileName(Path) : Name;
}

/// <summary>私钥库,落在 %APPDATA%\TalosDesk\keys.json。</summary>
public sealed class KeyStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<KeyRecord> _keys = new();

    public static KeyStore Instance { get; } = new();

    public IReadOnlyList<KeyRecord> Keys => _keys;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "keys.json");

    public void Load()
    {
        _keys.Clear();
        try
        {
            if (!File.Exists(FilePath))
                return;

            var list = JsonSerializer.Deserialize<List<KeyRecord>>(File.ReadAllText(FilePath), JsonOptions);
            if (list is not null)
                _keys.AddRange(list);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取密钥库失败: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_keys, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存密钥库失败: {ex.Message}");
        }
    }

    /// <summary>同一个路径只登记一次:改了备注就更新那一条。</summary>
    public KeyRecord Upsert(string path, string name, string note = "")
    {
        var (algorithm, summary, fingerprint) = Describe(path);
        var existing = _keys.FirstOrDefault(k => string.Equals(k.Path, path, StringComparison.OrdinalIgnoreCase));

        if (existing is not null)
        {
            existing.Name = name;
            existing.Note = note;
            existing.Algorithm = algorithm;
            existing.Summary = summary;
            existing.Fingerprint = fingerprint;
            Save();
            return existing;
        }

        var record = new KeyRecord
        {
            Name = name,
            Path = path,
            Algorithm = algorithm,
            Summary = summary,
            Fingerprint = fingerprint,
            Note = note,
        };
        _keys.Add(record);
        Save();
        return record;
    }

    public void Remove(KeyRecord record)
    {
        _keys.RemoveAll(k => k.Id == record.Id);
        Save();
    }

    public KeyRecord? FindByPath(string path) => string.IsNullOrWhiteSpace(path)
        ? null
        : _keys.FirstOrDefault(k => string.Equals(k.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 解析一个私钥文件。带密码的 OpenSSH 新格式这里会抛异常并说明怎么转格式 ——
    /// 这正是我们要的:登记时就说清楚,而不是等到连接时才发现选错了文件。
    /// </summary>
    public static (string Algorithm, string Summary, string Fingerprint) Describe(string path)
    {
        var key = SshPrivateKey.Load(path, "");
        var fingerprint = key.PublicBlob.Length == 0
            ? ""
            : "SHA256:" + Convert.ToBase64String(SHA256.HashData(key.PublicBlob)).TrimEnd('=');
        return (key.Algorithm, key.Summary, fingerprint);
    }
}
