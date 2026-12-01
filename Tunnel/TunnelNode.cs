using System.Text.Json.Serialization;
using TalosDesk.Hosts;

namespace TalosDesk.Tunnel;

/// <summary>隧道节点的协议。这里每一项都有一个自己写的实现,不依赖外部内核。</summary>
public enum TunnelProtocol
{
    /// <summary>Shadowsocks 经典 AEAD(aes-256-gcm / aes-128-gcm / chacha20-ietf-poly1305)。</summary>
    Shadowsocks,

    /// <summary>Shadowsocks 2022(blake3 派生子密钥)。</summary>
    Shadowsocks2022,

    /// <summary>Trojan(TLS + 口令哈希前缀)。</summary>
    Trojan,

    /// <summary>VLESS(无加密头 + 可选 TLS/WS/gRPC)。</summary>
    Vless,

    /// <summary>VMess(AEAD 头 + 分块加密)。</summary>
    Vmess,
}

/// <summary>节点外层用什么传:裸 TCP、WebSocket、gRPC。TLS 由 <see cref="TunnelNode.UseTls"/> 单独管。</summary>
public enum TunnelTransport
{
    Tcp,
    WebSocket,
    Grpc,
}

/// <summary>
/// 一份订阅节点的完整描述。
///
/// 【为什么字段这么杂】
/// 五种协议 + 三种传输层的字段全部摊在这里,而不是每协议一个子类:
/// 订阅解析出来的就是一个扁平记录,分类保存会让「换协议」变成删了重建;
/// 各协议实现只读自己那几个字段,多余的字段它不看。
///
/// 【密钥怎么放】
/// 密码走 DPAPI(<see cref="SecretProtector"/>),和设备密码一样只有当前用户能解;
/// UUID 与加密方法保持明文 —— 它们是可读的标识,不是口令。
/// </summary>
public sealed class TunnelNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string Name { get; set; } = "";

    public TunnelProtocol Protocol { get; set; } = TunnelProtocol.Shadowsocks;

    public string Server { get; set; } = "";

    public int Port { get; set; }

    /// <summary>
    /// SS 的加密方法(如 aes-256-gcm);VLESS/VMess 的 security(如 aes-128-gcm / none)。
    /// 两种语义共用一个字段,因为订阅里它们都叫 method/cipher/security,且互斥使用。
    /// </summary>
    public string Method { get; set; } = "";

    /// <summary>SS / Trojan 的口令。DPAPI 密文。</summary>
    public string? PasswordCipher { get; set; }

    /// <summary>VLESS / VMess 的用户 id。</summary>
    public string Uuid { get; set; } = "";

    /// <summary>VMess 的 alterId(经典头才用;AEAD 头强制 0)。</summary>
    public int AlterId { get; set; }

    /// <summary>是否自己再套一层 TLS。</summary>
    public bool UseTls { get; set; }

    /// <summary>TLS 的 SNI;空就用 Server。</summary>
    public string Sni { get; set; } = "";

    /// <summary>ALPN,逗号分隔;空就不声明。</summary>
    public string Alpn { get; set; } = "";

    /// <summary>跳过证书校验(自签中转站常见)。</summary>
    public bool AllowInsecure { get; set; }

    public TunnelTransport Transport { get; set; } = TunnelTransport.Tcp;

    /// <summary>WebSocket 的路径,默认 /。</summary>
    public string Path { get; set; } = "";

    /// <summary>WebSocket 的 Host 头(CDN 回源常用);空就用 SNI / Server。</summary>
    public string HostHeader { get; set; } = "";

    /// <summary>gRPC 的 serviceName。</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>订阅来源的 id;手填的节点为空。</summary>
    public string SourceId { get; set; } = "";

    /// <summary>订阅里原始的 type 字样(vmess/ss/trojan/hysteria2…),用于「暂不支持」的展示与诊断。</summary>
    public string RawType { get; set; } = "";

    /// <summary>原始节点行(口令已打码),导入预览与排障时给人看。</summary>
    public string RawLine { get; set; } = "";

    /// <summary>订阅刷新时用来认「还是同一个节点」:协议 + 地址 + 端口 + 口令指纹。</summary>
    [JsonIgnore]
    public string Identity => $"{Protocol}|{Server.ToLowerInvariant()}|{Port}|{Fingerprint}";

    /// <summary>口令指纹只用于比对,不落盘。</summary>
    [JsonIgnore]
    public string Fingerprint
    {
        get
        {
            var secret = ReadPassword() ?? Uuid;
            if (string.IsNullOrEmpty(secret))
                return "";
            var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(secret));
            return Convert.ToHexString(hash, 0, 4);
        }
    }

    [JsonIgnore]
    public string ProtocolName => Protocol switch
    {
        TunnelProtocol.Shadowsocks => "Shadowsocks",
        TunnelProtocol.Shadowsocks2022 => "SS2022",
        TunnelProtocol.Trojan => "Trojan",
        TunnelProtocol.Vless => "VLESS",
        _ => "VMess",
    };

    [JsonIgnore]
    public string Endpoint => string.IsNullOrWhiteSpace(Server) ? "(还没填地址)" : $"{Server}:{Port}";

    /// <summary>描述传输层:给人看的 "TLS+WS" 这种短标签。</summary>
    [JsonIgnore]
    public string TransportName
    {
        get
        {
            var parts = new List<string>();
            if (UseTls)
                parts.Add("TLS");
            if (Transport == TunnelTransport.WebSocket)
                parts.Add("WS");
            else if (Transport == TunnelTransport.Grpc)
                parts.Add("gRPC");
            return parts.Count == 0 ? "TCP" : string.Join("+", parts);
        }
    }

    [JsonIgnore]
    public string MenuLabel => $"{Name} —— {ProtocolName} {TransportName} {Endpoint}";

    public string? ReadPassword() => string.IsNullOrEmpty(PasswordCipher)
        ? null
        : SecretProtector.Unprotect(PasswordCipher);

    public void WritePassword(string password)
    {
        PasswordCipher = string.IsNullOrEmpty(password) ? null : SecretProtector.Protect(password);
    }

    public TunnelNode Clone() => (TunnelNode)MemberwiseClone();
}

/// <summary>
/// 「这个节点现在能不能用」的判定,纯函数。
///
/// 导入时就把不能用的原因说清楚(而不是等到建连失败):订阅里混着
/// hysteria2 / REALITY / xtls-vision 这些我们明确不做的组合,
/// 默默丢进列表只会让用户以为工具坏了。
/// </summary>
public static class TunnelRules
{
    /// <summary>SS 经典 AEAD 里我们实现了的方法。</summary>
    private static readonly string[] SsAeadMethods =
    {
        "aes-128-gcm", "aes-256-gcm", "chacha20-ietf-poly1305",
    };

    /// <summary>SS2022 里我们实现了的方法。</summary>
    private static readonly string[] Ss2022Methods =
    {
        "2022-blake3-aes-128-gcm", "2022-blake3-aes-256-gcm", "2022-blake3-chacha20-poly1305",
    };

    /// <summary>返回不能用的原因;能用就是 null。</summary>
    public static string? Unusable(TunnelNode node)
    {
        if (string.IsNullOrWhiteSpace(node.Server) || node.Port is < 1 or > 65535)
            return "地址或端口不完整";

        switch (node.Protocol)
        {
            case TunnelProtocol.Shadowsocks:
                if (!SsAeadMethods.Contains(node.Method, StringComparer.OrdinalIgnoreCase))
                    return $"不支持 SS 加密方式 {node.Method}(只做 {string.Join(" / ", SsAeadMethods)})";
                if (string.IsNullOrEmpty(node.ReadPassword()))
                    return "缺少口令";
                break;

            case TunnelProtocol.Shadowsocks2022:
                if (!Ss2022Methods.Contains(node.Method, StringComparer.OrdinalIgnoreCase))
                    return $"不支持 SS2022 加密方式 {node.Method}";
                if (string.IsNullOrEmpty(node.ReadPassword()))
                    return "缺少口令";
                break;

            case TunnelProtocol.Trojan:
                if (string.IsNullOrEmpty(node.ReadPassword()))
                    return "缺少口令";
                if (!node.UseTls)
                    return "Trojan 必须走 TLS";
                break;

            case TunnelProtocol.Vless:
                if (node.Uuid.Length is not (32 or 36))
                    return "VLESS 缺少合法的用户 id";
                // vision 要在 TLS 记录层做特殊填充,我们没有实现 —— 直连会握手失败,不如提前说清。
                if (node.Method.Contains("vision", StringComparison.OrdinalIgnoreCase))
                    return "VLESS 的 xtls-rprx-vision 流控暂不支持";
                break;

            case TunnelProtocol.Vmess:
                if (node.Uuid.Length is not (32 or 36))
                    return "VMess 缺少合法的用户 id";
                // 只做 aes-128-gcm(含 auto)与 zero:chacha 要 32 字节 body key,
                // 与 v2ray 的 16 字节约定对不上,宁可不支持也不猜着发。
                if (!node.Method.Equals("auto", StringComparison.OrdinalIgnoreCase)
                    && !node.Method.Equals("aes-128-gcm", StringComparison.OrdinalIgnoreCase)
                    && !node.Method.Equals("zero", StringComparison.OrdinalIgnoreCase)
                    && !node.Method.Equals("none", StringComparison.OrdinalIgnoreCase))
                    return $"不支持 VMess 加密方式 {node.Method}(只做 aes-128-gcm / zero)";
                break;
        }

        if (node.Transport == TunnelTransport.Grpc && string.IsNullOrWhiteSpace(node.ServiceName))
            return "gRPC 传输缺少 serviceName";

        return null;
    }

    public static bool IsUsable(TunnelNode node) => Unusable(node) is null;

    /// <summary>
    /// 从订阅里的 type 字样判断协议。认不出返回 null —— 由调用方记成「暂不支持」。
    /// hysteria / hysteria2 / tuic / reality 都会落到 null。
    /// </summary>
    public static TunnelProtocol? ParseProtocol(string? rawType)
    {
        var type = (rawType ?? "").Trim().ToLowerInvariant();
        return type switch
        {
            "ss" or "shadowsocks" => TunnelProtocol.Shadowsocks,
            "ss2022" or "shadowsocks2022" => TunnelProtocol.Shadowsocks2022,
            "trojan" => TunnelProtocol.Trojan,
            "vless" => TunnelProtocol.Vless,
            "vmess" => TunnelProtocol.Vmess,
            _ => null,
        };
    }
}
