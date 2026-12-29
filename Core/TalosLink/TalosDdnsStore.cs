using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>
/// TalosLink DDNS 配置的加密落盘(taloslink-ddns.dat)。
///
/// 【整份加密】域名、外部端口、服务商令牌与「允许外网连接」开关放在同一份配置里,
/// 由平台凭据保护器(DPAPI / AES-GCM)整体保护;明文绝不进 preferences.json,也绝不进日志。
/// 【原子替换】先写带随机后缀的临时文件再 move 覆盖,写一半断电最多丢掉这次改动,旧配置仍可读。
/// </summary>
public static class TalosDdnsStore
{
    private static readonly object Gate = new();

    public const string FileName = "taloslink-ddns.dat";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>读配置。没有配置、文件损坏或密钥换了解不开,一律当作未配置,不影响其他功能。</summary>
    public static TalosDdnsConfig Load()
    {
        if (PlatformServices.Secrets is not { } secrets || PlatformServices.Paths?.DataDirectory is not { } root)
            return new TalosDdnsConfig();
        return LoadFrom(Path.Combine(root, FileName), secrets);
    }

    /// <summary>整份写回(加密 + 临时文件原子替换)。</summary>
    public static void Save(TalosDdnsConfig config)
    {
        var secrets = PlatformServices.Secrets ?? throw new InvalidOperationException("设备凭据保护器未注册");
        var root = PlatformServices.Paths?.DataDirectory ?? throw new InvalidOperationException("应用数据目录未注册");
        SaveTo(Path.Combine(root, FileName), config, secrets);
    }

    /// <summary>指定路径读:测试注入临时文件与假保护器,不碰全局注册状态。</summary>
    internal static TalosDdnsConfig LoadFrom(string path, ISecretProtector secrets)
    {
        try
        {
            if (!File.Exists(path))
                return new TalosDdnsConfig();
            var json = secrets.Unprotect(File.ReadAllText(path));
            var loaded = JsonSerializer.Deserialize<TalosDdnsConfig>(json, JsonOptions);
            return Sanitize(loaded);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or InvalidOperationException or FormatException or JsonException)
        {
            AppLog.Write("读取 TalosLink DDNS 设置失败: " + ex.Message);
            return new TalosDdnsConfig();
        }
    }

    /// <summary>指定路径写:清洗 → 序列化 → 加密 → 临时文件 → 原子替换。</summary>
    internal static void SaveTo(string path, TalosDdnsConfig config, ISecretProtector secrets)
    {
        var clean = Sanitize(config);
        var cipher = secrets.Protect(JsonSerializer.Serialize(clean, JsonOptions));
        lock (Gate)
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, cipher, new UTF8Encoding(false));
            File.Move(temp, path, overwrite: true);
        }
    }

    /// <summary>落盘/加载时清洗:未知服务商回到手动域名、域名重新规范化、端口越界回默认、丢弃空凭据。</summary>
    internal static TalosDdnsConfig Sanitize(TalosDdnsConfig? config)
    {
        if (config is null)
            return new TalosDdnsConfig();

        var credentials = new Dictionary<string, string>(StringComparer.Ordinal);
        if (config.Credentials is not null)
        {
            foreach (var (key, value) in config.Credentials)
            {
                var name = key?.Trim() ?? "";
                var text = value?.Trim() ?? "";
                if (name.Length > 0 && text.Length > 0)
                    credentials[name] = text;
            }
        }

        // 严格 IPv4:拒绝 "8.8.8" 这类会被 TryParse 补全的简写。
        var lastIp = "";
        if (TalosDdnsIpDetector.ParseIpv4(config.LastPublicIp?.Trim()) is { } parsed)
            lastIp = parsed.ToString();

        return config with
        {
            ProviderId = TalosDdnsProviders.Get(config.ProviderId).Id,
            Hostname = TalosDdnsConfig.NormalizeHostname(config.Hostname),
            ExternalPort = config.ExternalPort is > 0 and <= 65535 ? config.ExternalPort : TalosDdnsConfig.DefaultExternalPort,
            Credentials = credentials,
            Relay = config.Relay is { Valid: true } relay ? relay : null,
            LastPublicIp = lastIp,
        };
    }
}
