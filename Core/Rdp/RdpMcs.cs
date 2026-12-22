using System.Collections.Generic;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// MCS(T.125)连接阶段:组 Connect Initial。纯 TLS(SSL)方案下 NLA 非强制,
/// 所以这里是「TLS 握手之后的第一段」。分层:
///   TPKT / X.224 Data → BER 编码的 ConnectInitial →
///   三份 BER DomainParameters(target/min/max)+ userData(OCTET STRING) →
///   userData 里是 T.124 的 GCC ConferenceCreateRequest(PER 编码)。
/// GCC 头里有两处长度必须按实际内容算:connectPDU 长度(整块 - 9)与
/// userData 值长度(各 CS_* 结构之和)。CS_* 的 length 字段 = 数据长 + 4(含自身 4 字节头)。
/// 参照 MS-RDPBCGR 2.2.1.3 的官方字节样板。
/// </summary>
public static class RdpMcs
{
    private const ushort CsCore = 0xC001;
    private const ushort CsSecurity = 0xC002;
    private const ushort CsNet = 0xC003;
    private const ushort CsCluster = 0xC004;

    /// <summary>CS_MONITOR 的 GCC 块类型(扩展客户端数据块;只有服务端声明支持扩展客户端数据时才发)。</summary>
    public const ushort CsMonitor = 0xC005;

    /// <summary>CS_MCS_MSGCHANNEL 的 GCC 块类型:声明支持 MCS 消息通道(服务端 Initiates Multitransport Request 走它)。</summary>
    private const ushort CsMessageChannel = 0xC006;

    /// <summary>SC_MCS_MSGCHANNEL 的 GCC 块类型:服务端回的消息通道号(2 字节)。</summary>
    private const ushort ScMessageChannel = 0x0C04;

    /// <summary>动态虚拟通道管理器的通道名。显示器布局(改分辨率)挂在它下面。</summary>
    public const string DrdynvcChannelName = "drdynvc";

    /// <summary>剪贴板通道名。文本的来回复制粘贴走它(MS-RDPECLIP)。</summary>
    public const string CliprdrChannelName = "cliprdr";

    /// <summary>设备重定向通道名。驱动器/打印机/串口映射走它(MS-RDPEFS)。</summary>
    public const string RdpdrChannelName = "rdpdr";

    /// <summary>声音重定向通道名。服务端把系统声音的 PCM 推过来(MS-RDPEA)。</summary>
    public const string RdpSndChannelName = "rdpsnd";

    /// <summary>
    /// CS_NET 里按顺序声明的静态通道。
    /// 服务端 Connect Response 只回一串通道号,顺序与这里的声明顺序一致 ——
    /// 所以「名字 → 通道号」靠下标对:StaticChannels 的下标就是 VirtualChannels 的下标。
    ///
    /// 四个选项值都照真实的系统自带远程桌面的 CS_NET 抄:rdpdr 0x80800000、cliprdr 0xC0A00000、
    /// rdpsnd 0xC0000000、drdynvc 0xC0800000。只有 cliprdr 含 CHANNEL_OPTION_SHOW_PROTOCOL
    /// (0x00200000),它的通道帧 flags 也就只有它带 0x10。
    /// </summary>
    public static readonly (string Name, uint Options)[] StaticChannels =
    [
        ("rdpdr", 0x80800000),
        (CliprdrChannelName, 0xC0A00000),
        (RdpSndChannelName, 0xC0000000),
        (DrdynvcChannelName, 0xC0800000),
    ];

    /// <summary>
    /// CS_CORE 的两个「传统」位深字段。规范要求它们恒为 8bpp ——
    /// 真正的位深由 <c>highColorDepth</c> + <c>supportedColorDepths</c> + <c>earlyCapabilityFlags</c> 决定。
    /// 之前这两个字段写成 0xCA04(24bpp) 不合规范,服务端直接当无效值、退回 16bpp。
    /// </summary>
    private const ushort ColorDepth8Bpp = 0xCA01;

    /// <summary>
    /// highColorDepth 的合法取值(注意不是 0x00xx 随便编):
    /// 0x0004=15bpp、0x0008=16bpp、0x000F=24bpp、0x0018=32bpp。
    /// </summary>
    private const ushort HighColorDepth32Bpp = 0x0018;

    /// <summary>组「X.224 Data + MCS Connect Initial」(不含 TPKT 头,交给 WriteTpkt 封)。</summary>
    /// <param name="serverSelectedProtocol">CS_CORE.serverSelectedProtocol 的实际选型值:
    /// 纯 TLS 为 PROTOCOL_SSL=0x01,CredSSP/Hybrid 为 PROTOCOL_HYBRID=0x02,HybridEx 为 0x08。
    /// 必须回写服务端在 X.224 协商里真正选中的那一个,否则 NLA 会话下服务端会在 MCS 交接处直接断开。</param>
    public static byte[] BuildConnectInitial(ushort width, ushort height, ushort highColorDepth = HighColorDepth32Bpp, uint serverSelectedProtocol = 0x00000001, bool multitransport = false, IReadOnlyList<RdpMonitor>? monitors = null)
    {
        var userData = BuildGccUserData(width, height, highColorDepth, serverSelectedProtocol, multitransport, monitors);

        var content = new RdpWriter()
            // callingDomainSelector / calledDomainSelector:两个都是 0x01
            .Byte(0x04).Byte(0x01).Byte(0x01)
            .Byte(0x04).Byte(0x01).Byte(0x01)
            .Byte(0x01).Byte(0x01).Byte(0xFF)     // upwardFlag = TRUE
            .Raw(TargetParameters())
            .Raw(MinimumParameters())
            .Raw(MaximumParameters())
            .Byte(0x04).Raw(BerLength(userData.Length)).Raw(userData)
            .ToArray();

        var connectInitial = new RdpWriter()
            .Byte(0x7F).Byte(0x65)                // [APPLICATION 101] Connect-Initial
            .Raw(BerLength(content.Length))
            .Raw(content)
            .ToArray();

        return new RdpWriter()
            .Byte(0x02).Byte(0xF0).Byte(0x80)     // X.224 Data(eOT=0x80)
            .Raw(connectInitial)
            .ToArray();
    }

    /// <summary>T.124 GCC ConferenceCreateRequest:object 头 + connectPDU 长 + 固定 12 字节 + userData 值长 + 各 CS 结构。</summary>
    private static byte[] BuildGccUserData(ushort width, ushort height, ushort highColorDepth, uint serverSelectedProtocol, bool multitransport, IReadOnlyList<RdpMonitor>? monitors)
    {
        var core = BuildClientCoreData(width, height, highColorDepth, serverSelectedProtocol);
        var cluster = BuildClientClusterData();
        var security = BuildClientSecurityData();
        var network = BuildClientNetworkData();

        // 顺序与官方样板一致:CS_CORE → CS_CLUSTER → CS_SECURITY → CS_NET。
        var csEntries = new RdpWriter();
        AppendGccEntry(csEntries, CsCore, core);
        AppendGccEntry(csEntries, CsCluster, cluster);
        AppendGccEntry(csEntries, CsSecurity, security);
        AppendGccEntry(csEntries, CsNet, network);
        // CS_MONITOR 是扩展客户端数据块:多显示器会话才带,是否可发由调用方按服务端声明门控。
        if (monitors is { Count: > 0 })
            AppendGccEntry(csEntries, CsMonitor, BuildClientMonitorData(monitors));
        // CS_MULTITRANSPORT 只有在显式启用 RDP-UDP 且服务端协商支持扩展客户端数据时才声明。
        // 系统自带远程桌面与 FreeRDP 都是先声明 CS_MCS_MSGCHANNEL(0xC006,flags=0) 再发
        // CS_MULTITRANSPORT;Windows 服务端只有在客户端声明了消息通道时才回 SC_MULTITRANSPORT
        // 与 SC_MCS_MSGCHANNEL,且 Server Initiate Multitransport Request / 客户端回执都走这条消息通道
        //(实测只发 CS_MULTITRANSPORT 不发消息通道时,服务端永远不回 SC_MULTITRANSPORT)。
        if (multitransport)
        {
            AppendGccEntry(csEntries, CsMessageChannel, new byte[4]);
            AppendGccEntry(csEntries, RdpMultitransport.CsMultitransport, RdpMultitransport.BuildClientCapabilities());
        }
        var cs = csEntries.ToArray();

        // 固定 12 字节:T.124 ConferenceCreateRequest 头 + H.221 键 "Duca"。
        byte[] fixedHeader =
        [
            0x00, 0x08, 0x00, 0x10, 0x00, 0x01, 0xC0, 0x00,
            0x44, 0x75, 0x63, 0x61,
        ];

        // object 头 7 字节,connectPDU 长 2 字节,固定 12,userData 值长 2。
        var objectHeader = new byte[] { 0x00, 0x05, 0x00, 0x14, 0x7C, 0x00, 0x01 };
        var connectPduLen = PerLength(7 + 2 + fixedHeader.Length + 2 + cs.Length - 9); // = 整块 - 9
        var userDataLen = PerLength(cs.Length);

        var writer = new RdpWriter();
        writer.Raw(objectHeader);
        writer.Raw(connectPduLen);
        writer.Raw(fixedHeader);
        writer.Raw(userDataLen);
        writer.Raw(cs);
        return writer.ToArray();
    }

    private static void AppendGccEntry(RdpWriter writer, ushort key, byte[] value)
    {
        // CS_* 的 length 字段 = 数据长 + 4(含自身 4 字节头),这是 RDP 的约定。
        writer.UInt16(key).UInt16(value.Length + 4).Raw(value);
    }

    /// <summary>
    /// target DomainParameters(T.125 规定的 8 个 INTEGER,顺序固定):
    /// maxChannelIds / maxUserIds / maxTokenIds / numPriorities / minThroughput /
    /// maxHeight / maxMCSPDUsize / protocolVersion。后四项恒为 1/0/1/2,与 FreeRDP 一致。
    /// 少了任一 INTEGER,服务端按 8 个读会跨过 SEQUENCE 声明长度去取下一个字段,整段 BER 解析错位。
    /// </summary>
    private static byte[] TargetParameters()
    {
        return new RdpWriter()
            .Byte(0x30).Byte(0x19)                          // SEQUENCE,内容 25 字节
            .Int(0x22)                                       // maxChannelIds = 34
            .Int(0x02)                                       // maxUserIds = 2
            .Int(0x00)                                       // maxTokenIds = 0
            .Int(0x01)                                       // numPriorities = 1
            .Int(0x00)                                       // minThroughput = 0
            .Int(0x01)                                       // maxHeight = 1
            .Byte(0x02).Byte(0x02).Byte(0xFF).Byte(0xFF)     // maxMCSPDUsize = 65535
            .Int(0x02)                                       // protocolVersion = 2
            .ToArray();
    }

    /// <summary>minimum DomainParameters(8 个 INTEGER):maxChannelIds/maxUserIds/maxTokenIds=1,maxMCSPDUsize=0x0420。</summary>
    private static byte[] MinimumParameters()
    {
        return new RdpWriter()
            .Byte(0x30).Byte(0x19)                          // SEQUENCE,内容 25 字节
            .Int(0x01).Int(0x01).Int(0x01)                   // maxChannelIds/maxUserIds/maxTokenIds = 1
            .Int(0x01).Int(0x00).Int(0x01)                   // numPriorities/minThroughput/maxHeight = 1/0/1
            .Byte(0x02).Byte(0x02).Byte(0x04).Byte(0x20)     // maxMCSPDUsize = 1056
            .Int(0x02)                                       // protocolVersion = 2
            .ToArray();
    }

    /// <summary>maximum DomainParameters(8 个 INTEGER,28 字节内容):各项取 16 位上限。</summary>
    private static byte[] MaximumParameters()
    {
        return new RdpWriter()
            .Byte(0x30).Byte(0x1C)                          // SEQUENCE,内容 28 字节
            .Byte(0x02).Byte(0x02).Byte(0xFF).Byte(0xFF)     // maxChannelIds = 65535
            .Byte(0x02).Byte(0x02).Byte(0xFC).Byte(0x17)     // maxUserIds = 64535
            .Byte(0x02).Byte(0x02).Byte(0xFF).Byte(0xFF)     // maxTokenIds = 65535
            .Int(0x01).Int(0x00).Int(0x01)                   // numPriorities/minThroughput/maxHeight = 1/0/1
            .Byte(0x02).Byte(0x02).Byte(0xFF).Byte(0xFF)     // maxMCSPDUsize = 65535
            .Int(0x02)                                       // protocolVersion = 2
            .ToArray();
    }

    /// <summary>
    /// TS_UD_CS_MONITOR 的载荷:flags(=0) + monitorCount + TS_MONITOR_DEF 数组。
    /// 每项 20 字节:left/top/right/bottom(右下角含,闭区间) + flags(主显示器 1)。
    /// </summary>
    public static byte[] BuildClientMonitorData(IReadOnlyList<RdpMonitor> monitors)
    {
        if (monitors.Count == 0 || monitors.Count > RdpDynamicChannel.MaxMonitorCount)
            throw new ArgumentOutOfRangeException(nameof(monitors), "显示器数量要在 1..16 之间");

        var writer = new RdpWriter()
            .UInt32(0) // flags:保留,规范要求为 0
            .UInt32((uint)monitors.Count);
        foreach (var monitor in monitors)
        {
            var width = Math.Clamp(monitor.Width & ~1, RdpDynamicChannel.MinMonitorSize, RdpDynamicChannel.MaxMonitorSize);
            var height = Math.Clamp(monitor.Height & ~1, RdpDynamicChannel.MinMonitorSize, RdpDynamicChannel.MaxMonitorSize);
            // right/bottom 是闭区间(包含右下角像素),比 EDISP 的宽高少 1。
            writer
                .UInt32((uint)monitor.Left)
                .UInt32((uint)monitor.Top)
                .UInt32((uint)(monitor.Left + width - 1))
                .UInt32((uint)(monitor.Top + height - 1))
                .UInt32(monitor.Primary ? 1u : 0u);
        }
        return writer.ToArray();
    }

    /// <summary>Client Core Data(version 0x00080004),按 spec 补全到 serverSelectedProtocol。</summary>
    private static byte[] BuildClientCoreData(ushort width, ushort height, ushort highColorDepth, uint serverSelectedProtocol)
    {
        var writer = new RdpWriter()
            .UInt32(RdpDiagnostics.ClientVersionOverride ?? 0x00080004u) // version(默认 RDP 5.0)
            .UInt16(width)
            .UInt16(height)
            .UInt16(ColorDepth8Bpp)    // colorDepth:规范要求写 8bpp
            .UInt16(0xAA03)            // SASSequence
            .UInt32(0x00000409)        // keyboardLayout = 美式
            .UInt32(0x00000ED8);       // clientBuild = 3790

        WriteFixedWide(writer, "TalosDesk", 16);   // clientName:固定 32 字节(16 个 WCHAR)
        writer
            .UInt32(0x00000004)        // keyboardType = IBM 增强
            .UInt32(0x00000000)        // keyboardSubType
            .UInt32(0x0000000C);       // keyboardFunctionKey = 12
        WriteFixedWide(writer, "", 32);            // imeFileName:固定 64 字节(31 个 WCHAR + null terminator)

        writer
            .UInt16(ColorDepth8Bpp)    // postBeta2ColorDepth:规范要求写 8bpp
            .UInt16(0x0001)            // clientProductId
            .UInt32(0x00000000)        // serialNumber
            .UInt16(highColorDepth)    // highColorDepth = 32bpp(服务端按它定会话位深)
            .UInt16(0x000F)            // supportedColorDepths = 15/16/24/32
            // earlyCapabilityFlags。默认 0x0143 = ERRINFO(0x01) | WANT_32BPP(0x02) |
            // MONITOR_LAYOUT(0x40) | RNS_UD_CS_SUPPORT_DYNVC_GFX_PROTOCOL(0x0100)。
            // 最后这一位不开,服务端根本就不建 Graphics 通道,画面只能走 RDPEGDI 位图 ——
            // 同机实测:老位图 12 秒 1428 条 PDU / 11 MB,GFX 约 20 条 / 80 KB。
            // TALOS_CS_EARLY_FLAGS 可整体覆盖;TALOS_GFX_OFF=1 时退回不带 GFX 的 0x0043。
            .UInt16(RdpDiagnostics.EarlyCapabilityFlagsOverride ??
                (RdpDiagnostics.GfxOff ? (ushort)0x0043 : (ushort)0x0143));
        WriteFixedWide(writer, "", 32);            // clientDigProductId:固定 64 字节(32 个 WCHAR)
        writer
            .Byte(0x00)                // connectionType
            .Byte(0x00)                // pad1octet
            .UInt32(serverSelectedProtocol); // serverSelectedProtocol(1=SSL/2=HYBRID/8=HYBRID_EX)

        return writer.ToArray();
    }

    /// <summary>Client Cluster Data(12 字节):声明支持重定向。服务端会按此决定是否下发集群信息。</summary>
    private static byte[] BuildClientClusterData()
    {
        const uint redirectionSupported = 0x00000001;
        const uint redirectionVersion4 = 0x00000003;
        const uint flags = ((redirectionVersion4 << 2) | redirectionSupported) & 0x0F;
        return new RdpWriter()
            .UInt32(flags)             // Flags = 0x0D
            .UInt32(0)                 // RedirectedSessionID
            .ToArray();
    }

    /// <summary>
    /// Client Security Data:encryptionMethods = 0x1B(40/56/128 位 + FIPS),
    /// extEncryptionMethods = 0 —— 与官方样板一致;走 TLS 时这两个字段被忽略。
    /// </summary>
    private static byte[] BuildClientSecurityData()
    {
        return new RdpWriter().UInt32(0x0000001B).UInt32(0).ToArray();
    }

    /// <summary>Client Network Data:按 <see cref="StaticChannels"/> 声明静态通道。</summary>
    private static byte[] BuildClientNetworkData()
    {
        var writer = new RdpWriter().UInt32((uint)StaticChannels.Length);   // channelCount
        foreach (var (name, _) in StaticChannels)
            AppendChannel(writer, name, DeclaredChannelOptions(name));
        return writer.ToArray();
    }

    /// <summary>CHANNEL_OPTION_SHOW_PROTOCOL:声明了它,之后每一片通道帧的 flags 也要带 0x10。</summary>
    public const uint ChannelOptionShowProtocol = 0x00200000;

    /// <summary>
    /// CS_NET 里某个静态通道**实际**声明出去的选项(把诊断开关算进去)。
    /// 发帧那一侧按它决定要不要在 CHANNEL_PDU_HEADER 上打 SHOW_PROTOCOL ——
    /// 声明与帧上的位必须一致,否则对端会把 8 字节通道头当正文读。
    /// </summary>
    public static uint DeclaredChannelOptions(string name)
    {
        var options = 0xC0000000u;
        foreach (var (declaredName, declared) in StaticChannels)
        {
            if (declaredName == name)
            {
                options = declared;
                break;
            }
        }

        if (name != CliprdrChannelName)
            return options;

        // 诊断开关(定义在 RdpDiagnostics):抹掉 cliprdr 声明里的某一位再报,用来做逐位 A/B。
        //
        // SHOW_PROTOCOL(0x00200000):真实的系统自带远程桌面对 cliprdr 声明了它,而且每一片出站帧都带 0x10;
        //   它没有声明这一位的 rdpdr/drdynvc 发的就是 0x03。以前这里把它误记成 PERSISTENT。
        // ENCRYPT_RDP(0x40000000):要求这条通道的数据用 RDP 安全层加密。我们走的是
        //   TLS/NLA,所有通道数据都是明文发出去的;而唯一双向可用的 rdpdr 恰好是
        //   0x80800000(不含这一位),cliprdr/drdynvc/rdpsnd 全都含。如果服务端对
        //   标了加密的通道硬要去解密,拿到的就是垃圾,直接丢掉 —— 那正好是
        //   「服务端能写给我们、我们发的它一条都不读」这个半通状态。
        // 整条换掉:不是抹某一位,而是照抄 rdpdr 的摆法。
        if (RdpDiagnostics.CliprdrRdpdrOptions)
            return 0x80800000;

        if (RdpDiagnostics.CliprdrDropPersistent)
            options &= ~ChannelOptionShowProtocol;
        if (RdpDiagnostics.CliprdrDropEncrypt)
            options &= ~0x40000000u;
        if (RdpDiagnostics.CliprdrDropShowProtocol)
            options &= ~ChannelOptionShowProtocol;
        return options;
    }

    private static void AppendChannel(RdpWriter writer, string name, uint options)
    {
        var nameBytes = new byte[8];
        var encoded = Encoding.ASCII.GetBytes(name);
        Array.Copy(encoded, nameBytes, Math.Min(encoded.Length, nameBytes.Length));
        writer.Raw(nameBytes).UInt32(options);
    }

    private static void WriteFixedWide(RdpWriter writer, string text, int chars)
    {
        var bytes = new byte[chars * 2];
        var encoded = Encoding.Unicode.GetBytes(text);
        Array.Copy(encoded, bytes, Math.Min(encoded.Length, bytes.Length));
        writer.Raw(bytes);
    }

    /// <summary>MCS Connect Response 里客户端后续要用到的信息。</summary>
    /// <param name="ChannelChunkSize">SC_NET 的 channelChunkSize:客户端往服务端发通道数据时按它拆片。
    /// 服务端没写(或读不出来)就按规范默认的 1600。</param>
    /// <param name="MultitransportFlags">SC_MULTITRANSPORT 的能力位;服务端没回就是 0。</param>
    public sealed record McsConnectInfo(
        uint Result, ushort MaxMcspduSize, ushort IoChannelId, ushort[] VirtualChannels,
        uint ChannelChunkSize = RdpChannelChunker.DefaultChunkSize,
        uint MultitransportFlags = 0,
        ushort MessageChannelId = 0)
    {
        public override string ToString() =>
            $"result={Result} maxMCSPDU={MaxMcspduSize} IO通道={IoChannelId} 虚拟通道=[{string.Join(",", VirtualChannels)}] " +
            (MessageChannelId != 0 ? $"消息通道={MessageChannelId} " : "") +
            $"分块={ChannelChunkSize} multitransport=0x{MultitransportFlags:X}";
    }

    /// <summary>X.224 Data + MCS Erect Domain Request,字节取自 MS-RDPBCGR 2.2.1.5 官方样板。</summary>
    public static byte[] BuildErectDomainRequest() =>
        new RdpWriter()
            .Byte(0x02).Byte(0xF0).Byte(0x80)
            .Byte(DomainPduErectDomainRequest).Byte(0x01).Byte(0x00)   // subHeight
            .Byte(0x01).Byte(0x00)                                      // subInterval
            .ToArray();

    /// <summary>
    /// 域 PDU 首字节 = T.125 的 PDU 类型 &lt;&lt; 2:EDRQ(1)=0x04、AURQ(10)=0x28、
    /// CJRQ(14)=0x38、SendData(25)=0x64。官方样板里 mcsAUrq 就是 1 字节。
    /// </summary>
    private const byte DomainPduErectDomainRequest = 0x04;
    private const byte DomainPduAttachUserRequest = 0x28;
    private const byte DomainPduChannelJoinRequest = 0x38;
    private const byte DomainPduSendDataRequest = 0x64;
    private const byte DomainPduSendDataIndication = 0x68;

    /// <summary>
    /// X.224 Data + MCS Send Data Request:把 RDP 业务数据(payload)发到某个通道。
    /// 头部固定 6 字节:initiator(客户端 userId)、channelId、dataPriority+segmentation(0x70),
    /// 后面紧跟 userData 的 PER 长度字段 —— 漏了它服务端会把首字节当长度而丢弃整帧。
    /// </summary>
    public static byte[] BuildSendDataRequest(ushort userId, ushort channelId, byte[] payload) =>
        new RdpWriter()
            .Byte(0x02).Byte(0xF0).Byte(0x80)
            .Byte(DomainPduSendDataRequest)
            .UInt16Big(userId)
            .UInt16Big(channelId)
            .Byte(0x70)
            .Raw(PerLength(payload.Length))
            .Raw(payload)
            .ToArray();

    /// <summary>
    /// MCS Disconnect Provider Ultimatum:客户端主动断开时发给服务端(T.125 BASIC-PER 对齐变体)。
    /// 载荷 <c>02 F0 80 21 80</c> = X.224 Data + <c>0x21 0x80</c>(disconnectProviderUltimatum,
    /// reason=rn-user-requested);TPKT 头由 <see cref="RdpConnection.WriteTpkt"/> 套上,整包 9 字节。
    /// 模板字节对照 MS-RDPBCGR 2.2.1.21 / FreeRDP 对同一条 PDU 的注释。
    /// </summary>
    public static byte[] BuildDisconnectProviderUltimatum() => [0x02, 0xF0, 0x80, 0x21, 0x80];

    /// <summary>从服务端帧中取 RDP 业务数据:剥 TPKT / X.224 / Send Data Indication 头(含 userData 长度)。</summary>
    public static byte[] StripServerEnvelope(byte[] pdu)
    {
        int i = 7;                                        // TPKT(4) + X.224(3)
        if (i < pdu.Length && pdu[i] == DomainPduSendDataIndication)
        {
            i += 1 + 2 + 2 + 1;                           // initiator + channelId + priority
            i = SkipPerLength(pdu, i);                    // userData 长度字段
        }
        return i < pdu.Length ? pdu[i..] : [];
    }

    /// <summary>
    /// 取 Send Data Indication 里的通道号。虚拟通道的数据和 I/O 通道的业务 PDU 长得一模一样,
    /// 只能靠通道号分流 —— 不区分的话,通道数据会被当会话 PDU 解析并报「无法识别」。
    /// </summary>
    public static ushort? TryReadServerChannel(byte[] pdu)
    {
        const int at = 7;
        if (pdu.Length < at + 5 || pdu[at] != DomainPduSendDataIndication)
            return null;
        return (ushort)((pdu[at + 3] << 8) | pdu[at + 4]);
    }

    /// <summary>跳过 PER 长度字段(&lt;0x80 一字节;0x8x 两字节;0xCx 三字节)。</summary>
    private static int SkipPerLength(byte[] data, int i)
    {
        if (i >= data.Length) return i;
        var first = data[i];
        if ((first & 0x80) == 0) return i + 1;
        if ((first & 0x40) == 0) return i + 2;
        return i + 3;
    }

    /// <summary>X.224 Data + MCS Attach User Request(只 1 字节 PDU:0x28)。</summary>
    public static byte[] BuildAttachUserRequest() =>
        new RdpWriter()
            .Byte(0x02).Byte(0xF0).Byte(0x80)
            .Byte(DomainPduAttachUserRequest)
            .ToArray();

    /// <summary>X.224 Data + MCS Channel Join Request(PDU 1 字节 + userId + channelId,大端)。</summary>
    public static byte[] BuildChannelJoinRequest(ushort userId, ushort channelId) =>
        new RdpWriter()
            .Byte(0x02).Byte(0xF0).Byte(0x80)
            .Byte(DomainPduChannelJoinRequest)
            .UInt16Big(userId)
            .UInt16Big(channelId)
            .ToArray();

    /// <summary>解析 MCS Connect Response:结果码、服务端 maxMCSPDU、IO 通道号与各虚拟通道号。</summary>
    public static McsConnectInfo ParseConnectResponse(byte[] pdu)
    {
        // TPKT(4) + X.224 Data(3),然后才是 BER 的 Connect-Response。
        int body = 7;
        if (pdu.Length < body + 2 || pdu[body] != 0x7F || pdu[body + 1] != 0x66)
            throw new FormatException($"不是 MCS Connect Response: {Convert.ToHexString(pdu)}");
        int i = body + 2;
        int bodyLen = ReadBerLength(pdu, ref i);
        int end = Math.Min(i + bodyLen, pdu.Length);

        uint result = ReadBerUInt(pdu, ref i, 0x0A);   // result
        ReadBerUInt(pdu, ref i, 0x02);                // calledConnectId

        ushort maxMcspdu = 0;
        if (i < end && pdu[i] == 0x30)                // DomainParameters
        {
            i++;
            int dpLen = ReadBerLength(pdu, ref i);
            int dpEnd = Math.Min(i + dpLen, end);
            for (var field = 1; i < dpEnd; field++)
            {
                var value = ReadBerUInt(pdu, ref i, 0x02);
                if (field == 7) maxMcspdu = (ushort)value;   // maxMCSPDUsize
            }
        }

        ushort ioChannel = 0;
        var chunkSize = RdpChannelChunker.DefaultChunkSize;
        var channels = new List<ushort>();
        uint multitransportFlags = 0;
        ushort messageChannel = 0;
        if (i < end && pdu[i] == 0x04)                // userData(GCC)
        {
            i++;
            int udLen = ReadBerLength(pdu, ref i);
            int udEnd = Math.Min(i + udLen, end);
            for (int p = i; p + 7 < udEnd; p++)
            {
                if (pdu[p] == 0x03 && pdu[p + 1] == 0x0C)   // SC_NET(0x0C03,小端)
                {
                    int entryLen = pdu[p + 2] | (pdu[p + 3] << 8);
                    int data = p + 4;
                    int dataEnd = Math.Min(data + entryLen - 4, udEnd);
                    if (dataEnd - data < 4) continue;
                    ioChannel = (ushort)(pdu[data] | (pdu[data + 1] << 8));
                    int count = pdu[data + 2] | (pdu[data + 3] << 8);
                    for (var c = 0; c < count; c++)
                    {
                        int off = data + 4 + c * 2;
                        if (off + 1 >= dataEnd) break;
                        channels.Add((ushort)(pdu[off] | (pdu[off + 1] << 8)));
                    }

                    // 通道号后面才是 channelChunkSize(4 字节)。个数是奇数时中间多 2 字节 PADDING ——
                    // 漏掉这 2 字节会把 PADDING 当长度读成一个很小的数,客户端发出去的分片就全是错的尺寸。
                    var at = data + 4 + count * 2;
                    if ((count & 1) == 1)
                        at += 2;
                    if (at + 3 < dataEnd)
                        chunkSize = (uint)(pdu[at] | (pdu[at + 1] << 8) | (pdu[at + 2] << 16) | (pdu[at + 3] << 24));
                    // 不能 break:同一段 GCC 里后面还可能跟着 SC_MULTITRANSPORT。
                    continue;
                }

                if (pdu[p] == (byte)(ScMessageChannel & 0xFF) && pdu[p + 1] == (byte)(ScMessageChannel >> 8))   // SC_MCS_MSGCHANNEL(0x0C04,小端)
                {
                    int entryLen = pdu[p + 2] | (pdu[p + 3] << 8);
                    int data = p + 4;
                    int dataEnd = Math.Min(data + entryLen - 4, udEnd);
                    if (dataEnd - data >= 2)
                        messageChannel = (ushort)(pdu[data] | (pdu[data + 1] << 8));
                    continue;
                }

                if (pdu[p] == 0x08 && pdu[p + 1] == 0x0C)   // SC_MULTITRANSPORT(0x0C08,小端)
                {
                    int entryLen = pdu[p + 2] | (pdu[p + 3] << 8);
                    int data = p + 4;
                    int dataEnd = Math.Min(data + entryLen - 4, udEnd);
                    if (dataEnd - data < 4) continue;
                    multitransportFlags = (uint)(pdu[data] | (pdu[data + 1] << 8) |
                                                 (pdu[data + 2] << 16) | (pdu[data + 3] << 24));
                }
            }
        }

        return new McsConnectInfo(result, maxMcspdu, ioChannel, channels.ToArray(), chunkSize,
            multitransportFlags, messageChannel);
    }

    /// <summary>
    /// 解析 MCS Attach User Confirm:PDU 头为 0x2C | initiator 位(实测服务端发 0x2E),
    /// 紧跟 result(1 字节),userId 是末尾两字节(大端)。
    /// </summary>
    public static ushort ParseAttachUserConfirm(byte[] pdu)
    {
        if (pdu.Length < 10 || (pdu[7] & 0xFC) != 0x2C)
            throw new FormatException($"不是 MCS Attach User Confirm: {Convert.ToHexString(pdu)}");
        return (ushort)((pdu[^2] << 8) | pdu[^1]);
    }

    /// <summary>BER 长度字段(单字节或 0x81/0x82 长变体)。</summary>
    private static int ReadBerLength(byte[] data, ref int i)
    {
        var first = data[i++];
        if ((first & 0x80) == 0) return first;
        var count = first & 0x7F;
        var length = 0;
        for (var k = 0; k < count; k++) length = (length << 8) | data[i++];
        return length;
    }

    /// <summary>读一个 BER INTEGER(校验 tag 后按大端取值)。</summary>
    private static uint ReadBerUInt(byte[] data, ref int i, byte expectedTag)
    {
        if (data[i++] != expectedTag)
            throw new FormatException($"期望 BER tag 0x{expectedTag:X2},实际 0x{data[i - 1]:X2}");
        int len = ReadBerLength(data, ref i);
        uint value = 0;
        for (var k = 0; k < len; k++) value = (value << 8) | data[i++];
        return value;
    }

    /// <summary>BER 定长长度编码(0x7F 以内 1 字节;否则 0x81/0x82 前缀)。</summary>
    private static byte[] BerLength(int length)
    {
        if (length < 0x80)
            return [(byte)length];
        if (length <= 0xFF)
            return [0x81, (byte)length];
        return [0x82, (byte)(length >> 8), (byte)length];
    }

    /// <summary>PER 定长长度编码:&lt;0x80 单字节;否则 0x80|高字节 + 低字节。</summary>
    private static byte[] PerLength(int length)
    {
        if (length < 0x80)
            return [(byte)length];
        if (length <= 0x3FFF)
            return [(byte)(0x80 | (length >> 8)), (byte)length];
        return [(byte)(0x80 | (length >> 16)), (byte)(length >> 8), (byte)length];
    }
}
