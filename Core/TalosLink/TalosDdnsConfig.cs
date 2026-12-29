using System.Globalization;
using System.Text.Json.Serialization;

namespace TalosDesk.TalosLink;

/// <summary>
/// TalosLink 外网 DDNS 配置:服务商、域名、外部端口、服务商凭据,以及上次检测到的公网 IP / 更新时间。
/// 整份配置由 <see cref="TalosDdnsStore"/> 加密落盘,绝不写进 preferences.json 或日志。
/// </summary>
public sealed record TalosDdnsConfig
{
    public const int DefaultExternalPort = TalosServer.DefaultPort;

    /// <summary>「允许外网连接」开关,随 DDNS 配置一起持久化。</summary>
    public bool Enabled { get; init; }
    /// <summary>可选自建中继，随网络设置整体加密。连接方使用中继无需开启本机入站。</summary>
    public TalosRelaySettings? Relay { get; init; }

    /// <summary>服务商 Id,取值见 <see cref="TalosDdnsProviders"/>;未知值按手动域名处理。</summary>
    public string ProviderId { get; init; } = TalosDdnsProviders.ManualId;

    /// <summary>已规范化的域名(小写、无末尾点);空表示尚未配置。</summary>
    public string Hostname { get; init; } = "";

    /// <summary>对外端口(路由器端口映射指向本地监听端口),与本地监听端口解耦。</summary>
    public int ExternalPort { get; init; } = DefaultExternalPort;

    /// <summary>服务商凭据,键取自 <see cref="IDdnsProvider.Fields"/>。</summary>
    public Dictionary<string, string> Credentials { get; init; } = new(StringComparer.Ordinal);

    /// <summary>上次更新成功(或手动域名校验通过)的公网 IPv4。</summary>
    public string LastPublicIp { get; init; } = "";

    /// <summary>上次更新成功(或手动域名校验通过)的时间。</summary>
    public DateTimeOffset? LastUpdatedAt { get; init; }

    [JsonIgnore]
    public bool Configured => NormalizeHostname(Hostname).Length > 0;

    public string GetCredential(string key) =>
        Credentials.TryGetValue(key, out var value) ? value ?? "" : "";

    /// <summary>
    /// 域名规范化:去空白、转小写、去末尾点;拒绝带协议、路径、端口、查询串的输入。
    /// 合法返回规范化域名,非法(或未填写)返回空串。
    /// </summary>
    public static string NormalizeHostname(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return "";

        var value = text.Trim();
        foreach (var ch in value)
            if (char.IsWhiteSpace(ch) || ch is ':' or '/' or '\\' or '?' or '#' or '@')
                return "";

        value = value.TrimEnd('.').ToLowerInvariant();
        if (value.Length is 0 or > 253)
            return "";

        var labels = value.Split('.');
        // 单段名称只可能是内网机器名或写错的输入,公网 DDNS 至少要有主域 + 前缀两段。
        if (labels.Length < 2)
            return "";

        foreach (var label in labels)
        {
            if (label.Length is 0 or > 63 || label[0] == '-' || label[^1] == '-')
                return "";
            foreach (var ch in label)
                if (!char.IsAsciiLetterLower(ch) && !char.IsAsciiDigit(ch) && ch != '-')
                    return "";
        }

        // 末段全数字只可能是写错的 IP,不当域名放行。
        var tld = labels[^1];
        foreach (var ch in tld)
            if (!char.IsAsciiDigit(ch))
                return value;
        return "";
    }

    /// <summary>端口校验:十进制整数且落在 1..65535。</summary>
    public static bool TryParsePort(string? text, out int port)
    {
        port = 0;
        var value = text?.Trim() ?? "";
        return value.Length > 0
            && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out port)
            && port is > 0 and <= 65535;
    }
}
