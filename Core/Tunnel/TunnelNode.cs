using System.Text.Json.Serialization;
using TalosDesk.Hosts;
using TalosDesk.Quic;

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

    /// <summary>
    /// Hysteria2。与前四种不是同一层的东西:TLS 跑在 QUIC 里,目标地址走自定义帧。
    /// 端口可以是一个列表(端口跳跃),我们只取第一个能连的。
    /// </summary>
    Hysteria2,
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

    /// <summary>
    /// 证书钉扎:叶子证书 DER 的 SHA-256,小写十六进制。空 = 不钉扎。
    ///
    /// 【两个名字一个值】Hysteria2 的 pinSHA256 与代理配置里的 fingerprint 都是
    /// 「整张叶子证书的 SHA-256」(openssl x509 -fingerprint -sha256),不是公钥指纹。
    ///
    /// 【与 insecure 的关系】pin 命中就不再查 CA 链 —— 这是代理软件的语义,
    /// 也是订阅里 fingerprint 单独生效的前提。hysteria 参考实现把 pin 叠加在
    /// insecure 上(必须同时写 insecure=1);这里有意取其宽的那一半,
    /// 安全性不降:钉扎比 CA 链更强。没有指纹可钉的自签节点仍靠 insecure。
    /// </summary>
    public string PinSha256 { get; set; } = "";

    public TunnelTransport Transport { get; set; } = TunnelTransport.Tcp;

    /// <summary>WebSocket 的路径,默认 /。</summary>
    public string Path { get; set; } = "";

    /// <summary>WebSocket 的 Host 头(CDN 回源常用);空就用 SNI / Server。</summary>
    public string HostHeader { get; set; } = "";

    /// <summary>gRPC 的 serviceName。</summary>
    public string ServiceName { get; set; } = "";

    /// <summary>Hysteria2 的混淆类型。目前只做 salamander;空就是裸 QUIC。</summary>
    public string Obfs { get; set; } = "";

    /// <summary>Hysteria2 的混淆口令(与认证口令是两回事)。DPAPI 密文。</summary>
    public string? ObfsPasswordCipher { get; set; }

    /// <summary>
    /// REALITY 的服务端公钥(pbk),固定 32 字节。非空即表示这个节点走 REALITY 握手。
    /// 订阅里是 base64,解析阶段就解成字节 —— 留到拨号时再解只会把错误推到手背上。
    /// </summary>
    public byte[]? RealityPublicKey { get; set; }

    /// <summary>
    /// REALITY 的 shortId(十六进制串,最多 16 位)。服务端用它在一堆客户端里认你;
    /// 空就是 8 字节全零 —— 少数服务端允许全零,多数不允许。
    /// </summary>
    public string RealityShortId { get; set; } = "";

    /// <summary>
    /// 伪装用的 TLS 指纹名字(firefox / safari / ios / chrome…)。空 = chrome。
    /// 它只决定 ClientHello 按哪套扩展模板拼,不影响能不能握手。
    /// </summary>
    public string ClientFingerprint { get; set; } = "";

    /// <summary>订阅来源的 id;手填的节点为空。</summary>
    public string SourceId { get; set; } = "";

    /// <summary>订阅里原始的 type 字样(vmess/ss/trojan/hysteria2…),用于「暂不支持」的展示与诊断。</summary>
    public string RawType { get; set; } = "";

    /// <summary>
    /// 只在这一次拨号里生效:连节点服务器那一跳改走系统 HTTP 代理(CONNECT)。不落盘。
    ///
    /// 产品里没有地方会置上它 —— 测延迟与设备会话都直连,和真实会话同口径;
    /// 只留给诊断探针复现「经系统代理拨号」时那种被代理链改写目的地的情况。
    /// </summary>
    [JsonIgnore]
    public bool ViaSystemProxy { get; set; }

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
        TunnelProtocol.Hysteria2 => "Hysteria2",
        _ => "VMess",
    };

    [JsonIgnore]
    public string Endpoint => string.IsNullOrWhiteSpace(Server) ? Loc.T("(还没填地址)") : $"{Server}:{Port}";

    /// <summary>这个节点要不要走 REALITY(能不能用另说,见 <see cref="TunnelRules"/>)。</summary>
    [JsonIgnore]
    public bool Reality => RealityPublicKey is { Length: 32 };

    /// <summary>
    /// 这个 VLESS 节点要不要走 xtls-rprx-vision 流控(订阅里写在 flow 里)。
    /// 它只改报文的分帧方式,不换协议 —— 但服务端会把「账号配了 vision 而请求没声明」
    /// 的连接当作伪装流量丢掉,所以声明与否必须与服务端一致。
    /// </summary>
    [JsonIgnore]
    public bool Vision => Protocol == TunnelProtocol.Vless
        && Method.Contains("vision", StringComparison.OrdinalIgnoreCase);

    /// <summary>描述传输层:给人看的 "TLS+WS" 这种短标签。</summary>
    [JsonIgnore]
    public string TransportName
    {
        get
        {
            // Hysteria2 自带 TLS,而且只活在 QUIC 里,没有「再叠一层 TLS」这种说法。
            if (Protocol == TunnelProtocol.Hysteria2)
                return Obfs.Length > 0 ? $"QUIC+{Obfs}" : "QUIC";

            var parts = new List<string>();
            if (Reality)
                parts.Add("REALITY");
            else if (UseTls)
                parts.Add("TLS");
            if (Transport == TunnelTransport.WebSocket)
                parts.Add("WS");
            else if (Transport == TunnelTransport.Grpc)
                parts.Add("gRPC");
            // vision 改的是「里面怎么分帧」,与 TCP/WS 那一层并列给人看最直观。
            if (Vision)
                parts.Add("vision");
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

    public string? ReadObfsPassword() => string.IsNullOrEmpty(ObfsPasswordCipher)
        ? null
        : SecretProtector.Unprotect(ObfsPasswordCipher);

    public void WriteObfsPassword(string password)
    {
        ObfsPasswordCipher = string.IsNullOrEmpty(password) ? null : SecretProtector.Protect(password);
    }

    public TunnelNode Clone() => (TunnelNode)MemberwiseClone();
}

/// <summary>
/// 「这个节点现在能不能用」的判定,纯函数。
///
/// 导入时就把不能用的原因说清楚(而不是等到建连失败):订阅里混着
/// hysteria2 / REALITY / xtls-vision 这些特别组合,默默丢进列表只会让用户以为工具坏了。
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

        // pinSHA256 只在 Hysteria2 的 QUIC 握手里接了。别的协议静默忽略它,
        // 用户会以为「钉住了」而实际什么都没查 —— 宁可在这里说清楚。
        if (node.PinSha256.Length > 0 && !CertificatePin.IsSha256Hex(CertificatePin.Normalize(node.PinSha256)))
            return $"pinSHA256 不是 64 位十六进制:{node.PinSha256}";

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
                if (node.Method.Length > 0 && !node.Vision)
                    return $"不支持 VLESS 的 {node.Method} 流控";
                if (node.Vision)
                {
                    // vision 在填充结束后要越过外层 TLS 直接从 socket 拿字节,
                    // 自研连路里只有 REALITY 能交出那条裸流;WS/gRPC 更无从谈起。
                    if (!node.Reality)
                        return "xtls-rprx-vision 只在 REALITY 节点上支持";
                    if (node.Transport != TunnelTransport.Tcp)
                        return "xtls-rprx-vision 只能跑在裸 TCP 上";
                }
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

            case TunnelProtocol.Hysteria2:
                if (string.IsNullOrEmpty(node.ReadPassword()))
                    return "Hysteria2 缺少认证口令";

                // 混淆只做了 salamander:它在 UDP 层按口令重写每个包的字节,
                // 与 Hysteria2 的版本无关,不需要额外握手协商。
                if (node.Obfs.Length > 0 && !node.Obfs.Equals("salamander", StringComparison.OrdinalIgnoreCase))
                    return $"不支持 Hysteria2 的 {node.Obfs} 混淆(只做了 salamander)";

                if (node.Obfs.Length > 0 && string.IsNullOrEmpty(node.ReadObfsPassword()))
                    return $"{node.Obfs} 混淆缺少 obfs-password";

                // 参考实现要求口令至少 4 字节;少了服务端只会丢包,表现为「握手超时」。
                if (node.Obfs.Length > 0 && node.ReadObfsPassword() is { } obfsKey
                    && System.Text.Encoding.UTF8.GetByteCount(obfsKey) < Salamander.MinSecretLength)
                    return $"{node.Obfs} 混淆口令至少要 {Salamander.MinSecretLength} 字节";

                return null;
        }

        if (node.Transport == TunnelTransport.Grpc && string.IsNullOrWhiteSpace(node.ServiceName))
            return "gRPC 传输缺少 serviceName";

        if (node.PinSha256.Length > 0)
            return "pinSHA256 目前只支持 Hysteria2 节点";

        // REALITY 的认证材料缺一样都握不上手,而症状全是「对面给了一张真证书」——
        // 分不清是配置错还是被探测,所以这里逐项查。
        if (node.Reality)
        {
            if (string.IsNullOrWhiteSpace(node.Sni))
                return "REALITY 缺少伪装域名(sni)";

            if (node.Transport != TunnelTransport.Tcp)
                return "REALITY 只能跑在裸 TCP 上";

            if (node.RealityShortId.Length > 0 && !IsHex(node.RealityShortId))
                return $"REALITY 的 shortId 不是十六进制:{node.RealityShortId}";
        }

        return null;
    }

    private static bool IsHex(string text)
    {
        if (text.Length is 0 or > 16 || text.Length % 2 != 0)
            return false;

        foreach (var c in text)
        {
            if (!Uri.IsHexDigit(c))
                return false;
        }

        return true;
    }

    public static bool IsUsable(TunnelNode node) => Unusable(node) is null;

    /// <summary>
    /// 从订阅里的 type 字样判断协议。认不出返回 null —— 由调用方记成「暂不支持」。
    /// hysteria / tuic 都会落到 null;reality 不是一个 type,而是 vless/trojan 的 security。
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
            "hysteria2" or "hy2" => TunnelProtocol.Hysteria2,
            _ => null,
        };
    }
}
