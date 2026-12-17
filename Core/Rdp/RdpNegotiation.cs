namespace TalosDesk.Rdp;

/// <summary>
/// X.224 协商里请求/选定的安全协议(MS-RDPBCGR 2.2.1.2.1 的 requestedProtocols / selectedProtocol)。
/// 取值必须和规范的 selectedProtocol 一一对应 —— 这些值会原样写进
/// CS_CORE.serverSelectedProtocol 回给服务端,标错一位服务端就在 MCS 交接处直接断连。
/// </summary>
[Flags]
public enum RdpProtocol
{
    /// <summary>老式 RDP 标准安全层:RC4 + 自己协商密钥,没有证书。PROTOCOL_RDP = 0。</summary>
    Standard = 0x00000000,

    /// <summary>直接在上面跑 TLS。PROTOCOL_SSL = 0x01。</summary>
    Tls = 0x00000001,

    /// <summary>CredSSP(就是常说的 NLA,先做用户认证再建会话)。PROTOCOL_HYBRID = 0x02。</summary>
    Hybrid = 0x00000002,

    /// <summary>CredSSP 的别名 —— 同一套协议,只是叫法不同,方便按语义写。</summary>
    CredSsp = 0x00000002,

    /// <summary>RDSTLS。PROTOCOL_RDSTLS = 0x04(这一层没有实现)。</summary>
    Rdstls = 0x00000004,

    /// <summary>
    /// CredSSP + 提前把凭据验证结果带出来(Windows 8.1+)。PROTOCOL_HYBRID_EX = 0x08。
    /// </summary>
    HybridEx = 0x00000008,

    /// <summary>RDS-AAD-Auth。PROTOCOL_RDSAAD = 0x10(这一层没有实现)。</summary>
    RdsAad = 0x00000010,
}

/// <summary>服务端拒绝时给的失败码。</summary>
public enum RdpNegotiationFailure
{
    SslRequiredByServer = 1,
    SslNotAllowedByServer = 2,
    SslCertNotOnServer = 3,
    InconsistentFlags = 4,
    HybridRequiredByServer = 5,
    SslWithUserAuthRequiredByServer = 6,
}

/// <summary>连接确认里服务端选定的结果。</summary>
public sealed class RdpConnectResult
{
    /// <summary>X.224 里回来的报文类型:0xD0 = Connection Confirm,0x0E 之类是拒绝。</summary>
    public byte X224Code { get; init; }

    /// <summary>服务端选中的安全协议。</summary>
    public RdpProtocol Protocol { get; init; }

    /// <summary>
    /// 服务端在 RDP_NEG_RSP 里回的 selectedProtocol 原值。
    ///
    /// MS-RDPBCGR 2.2.1.3.1 要求客户端把服务端选中的这个值原样写进
    /// CS_CORE.serverSelectedProtocol 回给服务端;映射到枚举再转回去容易错一位
    /// (比如服务端选 0x08 = PROTOCOL_HYBRID_EX,写成 0x02 = PROTOCOL_HYBRID 就会被当场断连),
    /// 所以这里留着原值,回写时直接用它。
    /// </summary>
    public uint SelectedProtocolRaw { get; init; }

    /// <summary>服务端拒绝时的失败码,null 表示成功。</summary>
    public RdpNegotiationFailure? Failure { get; init; }

    public bool IsFailure => Failure is not null || X224Code != 0xD0;

    /// <summary>服务端是否声明支持扩展客户端数据(RDP_NEG_RSP.flags 的 0x01)。</summary>
    public bool ExtendedClientData { get; init; }
}

/// <summary>
/// 握手第一段:TPKT + X.224 Connection Request/Confirm,外加 RDP Negotiation。
/// 这一段不需要任何加密,可以单独拿来验证「服务端到底要求什么安全层」。
/// </summary>
public static class RdpNegotiation
{
    public const byte TypeRequest = 0x01;
    public const byte TypeResponse = 0x02;
    public const byte TypeFailure = 0x03;

    /// <summary>
    /// 组一个带 RDP Negotiation Request 的 X.224 Connection Request。
    /// X.224 的 LI 字节 = 整包长度 - 5(TPKT 头 4 字节 + LI 自己 1 字节)。
    /// </summary>
    public static byte[] BuildConnectionRequest(RdpProtocol requested, bool askExtendedClientData = false)
    {
        // Negotiation 数据:type(1) + flags(1) + length(2) + requestedProtocols(4)
        var negotiation = new RdpWriter()
            .Byte(TypeRequest)
            .Byte(askExtendedClientData ? 0x01 : 0x00)
            .UInt16(8)
            .UInt32((uint)requested)
            .ToArray();

        var x224 = new RdpWriter()
            .Byte(0x06 + negotiation.Length)   // LI = 自己之后还有多少字节(code+两个 ref+class+协商数据)
            .Byte(0xE0)                       // CR
            .UInt16Big(0x0000)                // dst-ref
            .UInt16Big(0x0000)                // src-ref
            .Byte(0x00)                       // class 0
            .Raw(negotiation)
            .ToArray();

        var total = 4 + x224.Length;
        return new RdpWriter()
            .Byte(0x03)                       // TPKT version
            .Byte(0x00)                       // reserved
            .UInt16Big(total)
            .Raw(x224)
            .ToArray();
    }

    /// <summary>解析 X.224 Connection Confirm / Reject,取出选中的协议或失败码。</summary>
    public static RdpConnectResult ParseConnectionConfirm(byte[] packet)
    {
        if (packet.Length < 11 || packet[0] != 0x03)
            throw new RdpException("服务端回来的不是 TPKT 报文");

        var declared = (packet[2] << 8) | packet[3];
        if (declared > packet.Length)
            throw new RdpException($"TPKT 声明的长度 {declared} 大于实际收到的 {packet.Length}");

        var reader = new RdpReader(packet, 4);
        var li = reader.Byte();
        var code = reader.Byte();

        // X.224:LI 之后是 code + dst-ref(2) + src-ref(2) + class(1)
        if (code != 0xD0)
        {
            return new RdpConnectResult
            {
                X224Code = code,
                Protocol = RdpProtocol.Standard,
                Failure = RdpNegotiationFailure.InconsistentFlags,
            };
        }

        reader.Skip(5);   // dst-ref / src-ref / class

        // LI 后面可能没有协商数据(老服务端或选了标准安全层时不回)
        var negotiationLength = li - 6;
        if (negotiationLength < 4)
            return new RdpConnectResult { X224Code = code, Protocol = RdpProtocol.Standard };

        var type = reader.Byte();
        if (type == TypeFailure)
        {
            var flags = reader.Byte();
            _ = flags;
            reader.UInt16();                  // length
            var failure = reader.UInt32();
            return new RdpConnectResult
            {
                X224Code = code,
                Protocol = RdpProtocol.Standard,
                Failure = (RdpNegotiationFailure)failure,
            };
        }

        if (type != TypeResponse)
            throw new RdpException($"不认识的 RDP 协商报文类型 0x{type:X2}");

        var responseFlags = reader.Byte();
        reader.UInt16();                      // length
        var selected = reader.UInt32();

        return new RdpConnectResult
        {
            X224Code = code,
            Protocol = (RdpProtocol)selected,
            SelectedProtocolRaw = selected,
            ExtendedClientData = (responseFlags & 0x01) != 0,
        };
    }

    public static string Describe(RdpProtocol protocol) => protocol switch
    {
        RdpProtocol.Standard => "标准 RDP 安全层(RC4,无证书)",
        RdpProtocol.Tls => "TLS",
        RdpProtocol.Hybrid => "CredSSP(NLA)",
        RdpProtocol.Rdstls => "RDSTLS(未实现)",
        RdpProtocol.HybridEx => "CredSSP + 提前返回授权结果(HybridEx)",
        RdpProtocol.RdsAad => "RDS-AAD-Auth(未实现)",
        _ => $"未知(0x{(int)protocol:X})",
    };

    public static string Describe(RdpNegotiationFailure failure) => failure switch
    {
        RdpNegotiationFailure.SslRequiredByServer => "服务端要求 TLS",
        RdpNegotiationFailure.SslNotAllowedByServer => "服务端不允许 TLS",
        RdpNegotiationFailure.SslCertNotOnServer => "服务端没有证书",
        RdpNegotiationFailure.InconsistentFlags => "协商标志不一致",
        RdpNegotiationFailure.HybridRequiredByServer => "服务端要求 CredSSP(NLA)",
        RdpNegotiationFailure.SslWithUserAuthRequiredByServer => "服务端要求 TLS + 用户认证",
        _ => $"未知失败码 {(int)failure}",
    };
}
