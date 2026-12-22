namespace TalosDesk.Rdp;

/// <summary>
/// 设备重定向通道 rdpdr 的报文编解码(MS-RDPEFS),纯字节、不碰网络也不碰文件系统。
///
/// 现在这一版只做能力协商那两条(服务端问、本端答),因为它是整条通道的门票:
/// 不应答,服务端就不会再往这条通道写任何东西,驱动器映射、串口、打印机全都挂在它后面。
/// 顺带它也是**静态通道出站方向的对照样本** —— cliprdr 上本端发出去服务端一句不回,
/// 拿这条有明确应答的通道一比,就能分清是"我们发的字节没到"还是"只有 rdpclip 不认"。
///
/// 头部有新旧两种,别混:
///   · 现行(2.0)是 <c>Type(2) + Id(2)</c> 共 4 字节,**没有长度字段**,整条报文多长由
///     承载它的 MCS 通道分片头说了算(和 drdynvc 一个道理);
///   · 老规范(2.2.1.1,RDP 4.0 时代)是 <c>PacketType(2) + Reserved(2) + DataLength(4)</c>。
/// Windows 服务端发的全是前一种,所以这里认的是 Type=<c>0x4472</c>("Rd")、Id 才是"哪一条报文"。
/// 拿 0x0001 那种老编号去对号会一条也认不出来。
/// </summary>
public static class RdpRdpdr
{
    /// <summary>头部固定字节数:组件(2) + 报文号(2)。注意没有长度字段。</summary>
    public const int HeaderLength = 4;

    // ---- 组件(RDPDR_HEADER::Type)----
    public const ushort TypeCore = 0x4472;
    public const ushort TypePrint = 0x5052;

    // ---- 报文号(RDPDR_HEADER::Id)----
    public const ushort PktServerAnnounce = 0x496E;      // 服务端报版本 + 客户端 id
    public const ushort PktClientIdConfirm = 0x4343;     // 本端回确认
    public const ushort PktClientName = 0x434E;          // 本端报计算机名
    public const ushort PktServerCapability = 0x5350;    // 服务端问能力
    public const ushort PktClientCapability = 0x4350;    // 本端答能力
    public const ushort PktDeviceListAnnounce = 0x4441;  // 本端报设备表
    public const ushort PktDeviceReply = 0x6472;         // 服务端逐台回是否接收
    public const ushort PktIoRequest = 0x4952;           // 服务端下发的 I/O 请求
    public const ushort PktIoCompletion = 0x4943;        // 本端交的 I/O 结果
    public const ushort PktDeviceListRemove = 0x444D;    // 本端撤设备(要 extendedPDU 那一位)
    public const ushort PktUserLoggedOn = 0x554C;        // 服务端报"用户已登录"

    // ---- 能力集类型(CAPABILITY_HEADER::CapabilityType)----
    public const ushort CapGeneral = 0x0001;
    public const ushort CapPrint = 0x0002;
    public const ushort CapPort = 0x0003;
    public const ushort CapDrive = 0x0004;
    public const ushort CapSmartCard = 0x0005;

    // ---- 设备类型(DEVICE_DECLARATION::DeviceType,MS-RDPEFS 2.2.1.3.1)----
    public const uint DtypSerial = 0x00000001;
    public const uint DtypParallel = 0x00000002;
    public const uint DtypPrint = 0x00000004;
    public const uint DtypFilesystem = 0x00000008;
    public const uint DtypSmartCard = 0x00000020;

    /// <summary>
    /// 设备表里的一条待宣告设备。
    /// <see cref="Name"/> 是 8 字节 DOS 设备名的可读部分(盘符那种,如 "C"),
    /// 非 ASCII 会被换成 '_';<see cref="Data"/> 是设备自定义数据,文件系统一般留空。
    /// </summary>
    public readonly record struct Device(uint Type, uint Id, string Name, byte[] Data);

    /// <summary>服务端对某台设备的接收判定:能对上号(id),但 status 非 0 就是没接。</summary>
    public readonly record struct DeviceReply(uint DeviceId, uint Status);

    /// <summary>
    /// 服务端下发的一条设备 I/O 请求(IRP)。剥掉 4 字节头后正文前 20 字节是定长:
    /// DeviceID(4) + FileID(4) + CompletionID(4) + MajorFunction(4) + MinorFunction(4),
    /// 再往后才是随 MajorFunction 而变的 ExtraInfo。完成响应必须回填 DeviceID 与 CompletionID
    /// 才对得上号(FileID 不进完成包,规范 2.2.2.2 就没这字段)。
    /// </summary>
    public readonly record struct IoRequest(uint DeviceId, uint FileId, uint CompletionId,
        uint Major, uint Minor, byte[] Extra);

    // ---- NTSTATUS(I/O 完成里的 IoStatus)----
    public const uint StatusSuccess = 0x00000000;
    public const uint StatusUnsuccessful = 0xC0000001;
    public const uint StatusNotImplemented = 0xC0000002;
    public const uint StatusInvalidDeviceRequest = 0xC0000010;
    public const uint StatusNoSuchFile = 0xC000000F;
    public const uint StatusNoMoreFiles = 0x80000006;
    public const uint StatusNotSupported = 0xC00000BB;
    public const uint StatusObjectNameNotFound = 0xC0000034;
    public const uint StatusAccessDenied = 0xC0000022;
    public const uint StatusDirectoryNotEmpty = 0xC0000101;
    public const uint StatusMediaWriteProtected = 0xC00000A2;
    public const uint StatusFileIsADirectory = 0xC00000BA;
    public const uint StatusNotADirectory = 0xC00000A3;
    public const uint StatusObjectNameCollision = 0xC0000035;
    public const uint StatusSharingViolation = 0xC0000043;
    public const uint StatusDiskFull = 0xC000007F;
    public const uint StatusInvalidParameter = 0xC000000D;
    public const uint StatusObjectPathNotFound = 0xC000003A;
    public const uint StatusBufferTooSmall = 0xC0000023;
    public const uint StatusTimeout = 0xC00000B5;
    public const uint StatusCancelled = 0xC0000120;
    public const uint StatusIoDeviceError = 0xC0000185;

    // ---- MajorFunction(IRP 干什么,MS-RDPEFS 2.2.2.1;取值以 FreeRDP 能互操作的枚举为准)----
    public const uint MjCreate = 0x00000000;
    public const uint MjClose = 0x00000002;
    public const uint MjRead = 0x00000003;
    public const uint MjWrite = 0x00000004;
    public const uint MjQueryInformation = 0x00000005;   // 查文件信息(基本信息等)
    public const uint MjSetInformation = 0x00000006;
    public const uint MjFlushBuffers = 0x00000009;
    public const uint MjQueryVolumeInformation = 0x0000000A;
    public const uint MjSetVolumeInformation = 0x0000000B;
    public const uint MjDirectoryControl = 0x0000000C;   // 目录枚举,靠 MinorFunction 再分
    public const uint MjDeviceControl = 0x0000000E;      // FSCTL
    public const uint MjLockControl = 0x00000011;

    // ---- MinorFunction(仅 DirectoryControl 用)----
    public const uint MnQueryDirectory = 0x00000001;
    public const uint MnNotifyChangeDirectory = 0x00000002;

    // ---- FileInformationClass(IRP_MJ_QUERY_INFORMATION,MS-FSCC)----
    public const uint FileInfoBasic = 0x04;
    public const uint FileInfoStandard = 0x05;
    public const uint FileInfoAttributeTag = 0x07;

    // ---- FileInformationClass(IRP_MJ_SET_INFORMATION,MS-FSCC)----
    public const uint FileInfoRename = 10;
    public const uint FileInfoDisposition = 13;
    public const uint FileInfoAllocation = 19;
    public const uint FileInfoEndOfFile = 20;

    // ---- FILE_CREATE_OPTIONS(CREATE 请求里的 CreateOptions)----
    public const uint CreateOptionDirectoryFile = 0x00000001;
    public const uint CreateOptionNonDirectoryFile = 0x00000040;
    public const uint CreateOptionDeleteOnClose = 0x00001000;

    // ---- CreateDisposition 取值 ----
    public const uint DispositionSupersede = 0;
    public const uint DispositionOpen = 1;
    public const uint DispositionCreate = 2;
    public const uint DispositionOpenIf = 3;
    public const uint DispositionOverwrite = 4;
    public const uint DispositionOverwriteIf = 5;

    // ---- DesiredAccess 里跟写有关的位 ----
    public const uint AccessFileWriteData = 0x00000002;
    public const uint AccessFileAppendData = 0x00000004;
    public const uint AccessGenericWrite = 0x40000000;
    public const uint AccessGenericAll = 0x10000000;
    public const uint AccessDelete = 0x00010000;

    // ---- FsInformationClass(IRP_MJ_QUERY_VOLUME_INFORMATION)----
    public const uint FsVolumeInformation = 1;
    public const uint FsSizeInformation = 3;
    public const uint FsDeviceInformation = 4;
    public const uint FsAttributeInformation = 5;
    public const uint FsFullSizeInformation = 7;

    // ---- 目录枚举类(IRP_MJ_DIRECTORY_CONTROL / QUERY_DIRECTORY,MS-FSCC)----
    public const uint DirInfoDirectory = 0x01;
    public const uint DirInfoFull = 0x02;
    public const uint DirInfoBoth = 0x03;
    public const uint DirInfoNames = 0x0C;

    // ---- Windows FILE_ATTRIBUTES 里本端要用的几位 ----
    public const uint FileAttrDirectory = 0x00000010;
    public const uint FileAttrReadonly = 0x00000001;
    public const uint FileAttrHidden = 0x00000002;
    public const uint FileAttrSystem = 0x00000004;
    public const uint FileAttrNormal = 0x00000080;

    /// <summary>通用能力集的头:类型(2) + 长度(2) + 版本(4)。</summary>
    public const int CapHeaderLength = 8;

    /// <summary>通用能力集版本 1 的正文长度(没有 SpecialTypeDeviceCap 那 4 字节)。</summary>
    public const int GeneralBodyV1 = 32;

    /// <summary>通用能力集版本 2 的正文长度。</summary>
    public const int GeneralBodyV2 = 36;

    /// <summary>protocolMajorVersion 规范要求恒为 1。</summary>
    public const ushort ProtocolMajor = 1;

    /// <summary>
    /// protocolMinorVersion 的取值:和客户端自己的 RDP 档次对应。
    /// 0x000C 是 RDP6.0 那一档,0x000D 是 RDP8/10 那一档(系统自带远程桌面报的就是这个)。
    /// </summary>
    public const ushort MinorRdp6X = 0x000C;
    public const ushort MinorRdp10X = 0x000D;

    /// <summary>一条解出来的 rdpdr 报文。<see cref="Data"/> 是头部之后的全部剩余字节。</summary>
    public readonly record struct Pdu(ushort Type, ushort Id, byte[] Data);

    /// <summary>
    /// 能力协商里的一条能力集。头部三要素原样留下,正文交给上层按类型解读 ——
    /// 本端目前只看得懂通用能力集,其余的攒着不管就行,不该因为读不懂就整条作废。
    /// </summary>
    public readonly record struct Capability(ushort Type, ushort Length, uint Version, byte[] Body);

    /// <summary>
    /// 通用能力集里本端真正要记住的几项。
    /// <see cref="ExtendedPdu"/> 决定服务端能不能发"用户已登录"这类后加报文,
    /// <see cref="IoCode1"/> 是服务端能对本端设备发哪些 I/O 请求的位图。
    /// </summary>
    public readonly record struct General(ushort Major, ushort Minor, uint IoCode1, uint IoCode2,
        uint ExtendedPdu, uint ExtraFlags1, uint Version);

    /// <summary>读一条 rdpdr 报文。不够 4 字节头就返回 false。</summary>
    public static bool TryRead(byte[] pdu, out Pdu result)
    {
        result = default;
        if (pdu.Length < HeaderLength)
            return false;

        var type = (ushort)(pdu[0] | (pdu[1] << 8));
        var id = (ushort)(pdu[2] | (pdu[3] << 8));
        result = new Pdu(type, id, pdu[HeaderLength..]);
        return true;
    }

    /// <summary>把报文号翻译成人话,日志里靠它对规范章节。未知就如实写"未知"。</summary>
    public static string Name(ushort type, ushort id)
    {
        if (type != TypeCore && type != TypePrint)
            return $"未知组件 0x{type:X4}";

        return id switch
        {
            PktServerAnnounce => "服务端宣告(版本 + 客户端 id)",
            PktClientIdConfirm => "客户端 id 确认",
            PktClientName => "客户端计算机名",
            PktServerCapability => "服务端能力请求",
            PktClientCapability => "客户端能力应答",
            PktDeviceListAnnounce => "设备清单宣告",
            PktDeviceReply => "设备应答",
            PktIoRequest => "I/O 请求",
            PktIoCompletion => "I/O 完成",
            PktDeviceListRemove => "设备清单移除",
            PktUserLoggedOn => "用户已登录",
            _ => $"未处理报文 0x{id:X4}",
        };
    }

    /// <summary>一条报文说成人话,带上头部与正文原文 —— 排查"发出去没人应"时只有字节不会说谎。</summary>
    public static string Describe(byte[] pdu)
    {
        if (!TryRead(pdu, out var msg))
            return $"{pdu.Length} 字节(头部读不出) {Convert.ToHexString(pdu)}";

        var body = Convert.ToHexString(msg.Data.AsSpan(0, Math.Min(32, msg.Data.Length)));
        return $"0x{msg.Type:X4}/0x{msg.Id:X4} {Name(msg.Type, msg.Id)}," +
            $"正文 {msg.Data.Length} 字节 {body}";
    }

    /// <summary>
    /// 读能力协商报文的正文(即头部之后那段):先是 NumberCapabilities(2) + 补齐(2),
    /// 后面才是逐条能力集。条数写歪、字节不够时只交回已经完整读到的那些,不整条丢弃。
    /// </summary>
    public static List<Capability> ReadCapabilities(byte[] body)
    {
        var list = new List<Capability>();
        if (body.Length < 4)
            return list;

        var count = (ushort)(body[0] | (body[1] << 8));
        var at = 4;   // 跳过 NumberCapabilities + pad
        for (var i = 0; i < count; i++)
        {
            if (body.Length - at < CapHeaderLength)
                break;

            var capType = (ushort)(body[at] | (body[at + 1] << 8));
            var length = (ushort)(body[at + 2] | (body[at + 3] << 8));
            var version = (uint)(body[at + 4] | (body[at + 5] << 8) | (body[at + 6] << 16) | (body[at + 7] << 24));

            // 长度写小了至少也要把 8 字节头吃掉,否则一条会吃掉下一条,整串都错位。
            var span = Math.Max(CapHeaderLength, (int)length);
            if (body.Length - at < span)
                break;

            list.Add(new Capability(capType, length, version, body[(at + CapHeaderLength)..(at + span)]));
            at += span;
        }

        return list;
    }

    /// <summary>读通用能力集。版本 1 那份没有最后一项,读出来按 0 处理。</summary>
    public static bool TryReadGeneral(Capability cap, out General general)
    {
        general = default;
        var b = cap.Body;
        if (cap.Type != CapGeneral || b.Length < GeneralBodyV1)
            return false;

        general = new General(
            Major: (ushort)(b[8] | (b[9] << 8)),
            // 第 0..7 字节是 osType / osVersion,规范明说接收侧忽略,这里也不留。
            Minor: (ushort)(b[10] | (b[11] << 8)),
            IoCode1: ReadUInt32(b, 12),
            IoCode2: ReadUInt32(b, 16),
            ExtendedPdu: ReadUInt32(b, 20),
            ExtraFlags1: ReadUInt32(b, 24),
            Version: cap.Version);
        return true;
    }

    /// <summary>
    /// 服务端宣告(0x496E)正文:major(2) + minor(2) + clientid(4)。
    /// 本端后面几报文都要围着它转(应答里要回填同一个 clientid,版本不能越过服务端那档)。
    /// </summary>
    public static bool TryReadAnnounce(byte[] body, out ushort major, out ushort minor, out uint clientId)
    {
        major = minor = 0;
        clientId = 0;
        if (body.Length < 8)
            return false;

        major = (ushort)(body[0] | (body[1] << 8));
        minor = (ushort)(body[2] | (body[3] << 8));
        clientId = ReadUInt32(body, 4);
        return true;
    }

    /// <summary>
    /// 客户端 id 确认(0x4343):本端对服务端宣告的应答。
    /// major 取不越过 1 的本地最大值,minor 封顶在 RDP6X(0x000C)那一档,clientid 原样回填。
    /// </summary>
    public static byte[] BuildAnnounceReply(ushort serverMajor, ushort serverMinor, uint clientId)
    {
        var major = serverMajor < ProtocolMajor ? serverMajor : ProtocolMajor;
        var minor = Math.Min(serverMinor, MinorRdp6X);
        return new RdpWriter()
            .UInt16(TypeCore)
            .UInt16(PktClientIdConfirm)
            .UInt16(major)
            .UInt16(minor)
            .UInt32(clientId)
            .ToArray();
    }

    /// <summary>
    /// 客户端计算机名请求(0x434E):unicodeFlag(4)=1、codePage(4)=0、名字长度(4,含结尾 NUL)、名字。
    /// 服务端拿这个名字去挂映射盘符;不发它也能过能力协商,但设备宣告前这是常规的一步。
    /// </summary>
    public static byte[] BuildNameRequest(string computerName)
    {
        // UTF-16LE,带结尾 NUL,长度按字节算(规范:cbComputerName 含 null)。
        var raw = System.Text.Encoding.Unicode.GetBytes(computerName + "\0");
        return new RdpWriter()
            .UInt16(TypeCore)
            .UInt16(PktClientName)
            .UInt32(1)                    // unicodeFlag:1 = UTF-16
            .UInt32(0)                    // codePage:必须 0
            .UInt32((uint)raw.Length)     // cbComputerName
            .Raw(raw)
            .ToArray();
    }

    /// <summary>
    /// 组本端的能力应答(2.2.2.3 Client Core Capability Response 的等价物):
    /// 只报一条通用能力集,版本、protocolMinorVersion、I/O 位图都镜像服务端那份。
    ///
    /// 为什么要镜像而不是自己拍一个:能力集里的版本号决定服务端后面按哪一种报文摆设备数据,
    /// 两边不一致时 Windows 服务端会直接按它自己的读,读歪了就不再有下文。
    /// extendedPDU 只报"永远置位"那一位 —— 它许的是"本端能收后加报文",
    /// 现在还没实现那些报文的处理,先不许,免得服务端发了我们只能丢。
    /// extraFlags1 的 ENABLE_ASYNCIO 位只在启用串口重定向时置 1:READ/WAIT_ON_MASK
    /// 要挂起等数据或事件,没有这一位服务端不会发异步完成。
    /// </summary>
    public static byte[] BuildCapabilityResponse(General server, bool asyncIo = false)
    {
        // 服务端没带通用能力集时 Version 会是 0,此时按现行版本 2 报,别报出一个对方没预告的版本。
        var version = server.Version == 1 ? 1u : 2u;
        var bodyLength = version == 1 ? GeneralBodyV1 : GeneralBodyV2;

        var caps = new RdpWriter()
            .UInt16(CapGeneral)
            .UInt16((ushort)(CapHeaderLength + bodyLength))
            .UInt32(version)
            .UInt32(0)                    // osType:接收侧忽略
            .UInt32(0)                    // osVersion:不用,必须 0
            .UInt16(ProtocolMajor)        // protocolMajorVersion:规范定为 1
            .UInt16(Math.Min(server.Minor, MinorRdp10X))  // protocolMinorVersion:不越服务端那档
            .UInt32(server.IoCode1)       // ioCode1:镜像,服务端据此决定能发哪种 I/O 请求
            .UInt32(0)                    // ioCode2:预留,必须 0
            .UInt32(0x00000002)           // extendedPDU:只报"总是置位"那一位
            .UInt32(asyncIo ? 0x00000001u : 0)  // extraFlags1:ENABLE_ASYNCIO(2.2.2.7.2),串口重定向才开
            .UInt32(0);                   // extraFlags2:预留,必须 0
        if (version != 1)
            caps.UInt32(0);               // specialTypeDeviceCap:不预重定向智能卡/串口

        return new RdpWriter()
            .UInt16(TypeCore)
            .UInt16(PktClientCapability)
            .UInt16(1)                    // numberCapabilities
            .UInt16(0)                    // 补齐
            .Raw(caps.ToArray())
            .ToArray();
    }

    /// <summary>
    /// 客户端设备清单宣告(0x4441):头之后是 deviceCount(4),再逐条 DEVICE_DECLARATION
    /// = deviceType(4) + deviceID(4) + PreferredName(8,ASCII,非打印换成 '_') + dataLen(4) + data。
    ///
    /// 这是驱动器映射真正的第一步,也是对"我们发的字节到没到服务端"的**铁证**:
    /// 规范上服务端只有收到这份清单才会逐台回 DEVICE_REPLY(0x6472),它是"收到才动"的反应,
    /// 不像能力请求那样可能自说自话。收到逐台应答,就排除了 cliprdr 那个"发了没人收"的通道层嫌疑。
    /// </summary>
    public static byte[] BuildDeviceListAnnounce(IReadOnlyList<Device> devices)
    {
        var body = new RdpWriter();
        foreach (var dev in devices)
        {
            body.UInt32(dev.Type)
                .UInt32(dev.Id)
                .Raw(DosName(dev.Name))
                .UInt32((uint)dev.Data.Length)
                .Raw(dev.Data);
        }

        return new RdpWriter()
            .UInt16(TypeCore)
            .UInt16(PktDeviceListAnnounce)
            .UInt32((uint)devices.Count)
            .Raw(body.ToArray())
            .ToArray();
    }

    /// <summary>
    /// 读服务端设备应答(0x6472):deviceID(4) + status(4)。status 是 NTSTATUS,0 表示这台收下了。
    /// </summary>
    public static bool TryReadDeviceReply(byte[] body, out DeviceReply reply)
    {
        reply = default;
        if (body.Length < 8)
            return false;

        reply = new DeviceReply(ReadUInt32(body, 0), ReadUInt32(body, 4));
        return true;
    }

    /// <summary>
    /// 解析服务端 I/O 请求(0x4952)的定长头:DeviceID/FileID/CompletionID/Major/Minor 各 4 字节,
    /// 剩下的原样留在 <see cref="IoRequest.Extra"/>(ExtraInfo 随 MajorFunction 变,A1 阶段不解读)。
    /// 正文不足 20 字节返回 false —— 这时连完成 id 都对不上,回了也是错的,宁可不回。
    /// </summary>
    public static bool TryReadIoRequest(byte[] body, out IoRequest irp)
    {
        irp = default;
        if (body.Length < 20)
            return false;

        var extra = body.Length > 20 ? body[20..] : System.Array.Empty<byte>();
        irp = new IoRequest(
            ReadUInt32(body, 0),      // DeviceID
            ReadUInt32(body, 4),      // FileID
            ReadUInt32(body, 8),      // CompletionID
            ReadUInt32(body, 12),     // MajorFunction
            ReadUInt32(body, 16),     // MinorFunction
            extra);
        return true;
    }

    /// <summary>
    /// 组客户端 I/O 完成(0x4943):头(Type 2 + Id 2)+ DeviceID(4)+ CompletionID(4)+
    /// IoStatus(4)+ Information(4),后面可选带输出缓冲。定长部分共 20 字节。
    ///
    /// 只回填 DeviceID 与 CompletionID:服务端靠这两个对上它发下的那条 IRP。
    /// Information 是"处理结果字节数/计数",错误完成填 0。
    /// </summary>
    public static byte[] BuildIoCompletion(uint deviceId, uint completionId, uint ioStatus,
        uint information = 0, byte[]? output = null)
    {
        var w = new RdpWriter()
            .UInt16(TypeCore)
            .UInt16(PktIoCompletion)
            .UInt32(deviceId)
            .UInt32(completionId)
            .UInt32(ioStatus)
            .UInt32(information);
        if (output is { Length: > 0 })
            w.Raw(output);
        return w.ToArray();
    }

    // ======================= I/O 请求 ExtraInfo 解析 =======================

    /// <summary>CREATE 请求里我们关心的项:相对路径(相对设备根)、打开方式与创建选项。</summary>
    public readonly record struct CreateRequest(uint DesiredAccess, uint Disposition, string Path)
    {
        /// <summary>CreateOptions 位掩码(FILE_DIRECTORY_FILE=1 等)。老调用方不填时为 0。</summary>
        public uint CreateOptions { get; init; }

        public uint FileAttributes { get; init; }

        public uint SharedAccess { get; init; }

        public long AllocationSize { get; init; }
    }

    /// <summary>
    /// 解析 CREATE(0x00)的 ExtraInfo:DesiredAccess(4)+AllocationSize(8)+FileAttributes(4)+
    /// SharedAccess(4)+CreateDisposition(4)+CreateOptions(4)+PathLength(4)+Path(UTF-16)。
    /// 定长部分 32 字节。PathLength=0 表示开根目录,此时 Path 为空串。
    /// </summary>
    public static bool TryReadCreate(byte[] extra, out CreateRequest req)
    {
        req = default;
        if (extra.Length < 32)
            return false;

        var desired = ReadUInt32(extra, 0);
        var alloc = (long)ReadUInt64(extra, 4);
        var attributes = ReadUInt32(extra, 12);
        var shared = ReadUInt32(extra, 16);
        var disposition = ReadUInt32(extra, 20);
        var options = ReadUInt32(extra, 24);
        var pathLength = (int)ReadUInt32(extra, 28);
        if (pathLength < 0 || 32 + pathLength > extra.Length)
            return false;

        // 路径是 UTF-16LE、无结尾 NUL(有也不影响:下面去掉)。
        var path = System.Text.Encoding.Unicode.GetString(extra, 32, pathLength).TrimEnd('\0');
        req = new CreateRequest(desired, disposition, path)
        {
            CreateOptions = options,
            FileAttributes = attributes,
            SharedAccess = shared,
            AllocationSize = alloc,
        };
        return true;
    }

    /// <summary>读 QUERY_VOLUME / QUERY_INFO 的 FsInformationClass(ExtraInfo 头 4 字节)。</summary>
    public static bool TryReadFsInfoClass(byte[] extra, out uint fsInformationClass)
    {
        fsInformationClass = 0;
        if (extra.Length < 4)
            return false;
        fsInformationClass = ReadUInt32(extra, 0);
        return true;
    }

    /// <summary>QUERY_DIRECTORY 的 ExtraInfo:类(4)+InitialQuery(1)+模式长度(4)+预留(23)+模式。</summary>
    public readonly record struct QueryDirRequest(uint FsInformationClass, byte InitialQuery, string Pattern);

    public static bool TryReadQueryDirectory(byte[] extra, out QueryDirRequest req)
    {
        req = default;
        if (extra.Length < 32)
            return false;

        var cls = ReadUInt32(extra, 0);
        var initial = extra[4];
        var pathLength = (int)ReadUInt32(extra, 5);
        if (pathLength < 0 || 32 + pathLength > extra.Length)
            return false;

        var pattern = System.Text.Encoding.Unicode.GetString(extra, 32, pathLength).TrimEnd('\0');
        req = new QueryDirRequest(cls, initial, pattern);
        return true;
    }

    /// <summary>READ 的 ExtraInfo:Length(4)+Offset(8)。</summary>
    public readonly record struct ReadRequest(uint Length, ulong Offset);

    public static bool TryReadRead(byte[] extra, out ReadRequest req)
    {
        req = default;
        if (extra.Length < 12)
            return false;
        req = new ReadRequest(ReadUInt32(extra, 0), ReadUInt64(extra, 4));
        return true;
    }

    /// <summary>WRITE 的 ExtraInfo:定长 32 字节(Length 4 + Offset 8 + Padding 20),随后是数据。</summary>
    public readonly record struct WriteRequest(uint Length, ulong Offset, byte[] Data);

    public static bool TryReadWrite(byte[] extra, out WriteRequest req)
    {
        req = default;
        if (extra.Length < 32)
            return false;
        var length = ReadUInt32(extra, 0);
        var offset = ReadUInt64(extra, 4);
        if (length > (uint)(extra.Length - 32))
            return false;

        var data = new byte[length];
        if (length > 0)
            Buffer.BlockCopy(extra, 32, data, 0, (int)length);
        req = new WriteRequest(length, offset, data);
        return true;
    }

    /// <summary>
    /// DEVICE_CONTROL 的 ExtraInfo:定长 32 字节(OutputBufferLength 4 + InputBufferLength 4 +
    /// IoControlCode 4 + Padding 20)之后再跟 InputBufferLength 字节的输入数据。
    /// </summary>
    public readonly record struct DeviceControlRequest(uint OutputBufferLength, uint InputBufferLength,
        uint IoControlCode, byte[] Input);

    public static bool TryReadDeviceControl(byte[] extra, out DeviceControlRequest req)
    {
        req = default;
        if (extra.Length < 32)
            return false;
        var outputLen = ReadUInt32(extra, 0);
        var inputLen = ReadUInt32(extra, 4);
        var ioctl = ReadUInt32(extra, 8);
        if (inputLen > (uint)(extra.Length - 32))
            return false;

        var input = new byte[inputLen];
        if (inputLen > 0)
            Buffer.BlockCopy(extra, 32, input, 0, (int)inputLen);
        req = new DeviceControlRequest(outputLen, inputLen, ioctl, input);
        return true;
    }

    /// <summary>SET_INFORMATION 的 ExtraInfo:定长 32 字节(FsInformationClass 4 + Length 4 + Padding 24)+数据。</summary>
    public readonly record struct SetInformationRequest(uint InformationClass, byte[] Data);

    public static bool TryReadSetInformation(byte[] extra, out SetInformationRequest req)
    {
        req = default;
        if (extra.Length < 32)
            return false;
        var cls = ReadUInt32(extra, 0);
        var length = ReadUInt32(extra, 4);
        if (length > (uint)(extra.Length - 32))
            return false;

        var data = new byte[length];
        if (length > 0)
            Buffer.BlockCopy(extra, 32, data, 0, (int)length);
        req = new SetInformationRequest(cls, data);
        return true;
    }

    /// <summary>WRITE 应答:Length(4,已写字节数)+ 1 字节补齐(照 FreeRDP rdpdr_process_irp_write 的 5 字节).</summary>
    public static byte[] BuildWriteResponse(uint written) =>
        new RdpWriter().UInt32(written).Byte(0).ToArray();

    /// <summary>SET_INFORMATION 应答:Length(4)=0。</summary>
    public static byte[] BuildSetInformationResponse() =>
        new RdpWriter().UInt32(0).ToArray();

    // ======================= 应答 OutputBuffer 构建(纯字节,可单测) =======================
    // 约定:每种应答的 OutputBuffer 由本端拼好后,整块塞进 BuildIoCompletion 的 output。
    // 完成头里的 Information(4) 恒 0(照 FreeRDP rdpdr_write_iocompletion_header);
    // 而各结构自带的 "Length" 是 RDPDR 加在数据前的 4 字节长度,含义是"后面跟了多少字节"。

    /// <summary>CREATE 应答:FileId(4)+Information(1)。Information 用 FILE_OPENED=1。</summary>
    public static byte[] BuildCreateResponse(uint fileId, byte information) =>
        new RdpWriter().UInt32(fileId).Byte(information).ToArray();

    /// <summary>CLOSE 应答:4 字节填充(FreeRDP Stream_Zero 4)。</summary>
    public static byte[] BuildCloseResponse() =>
        new RdpWriter().UInt32(0).ToArray();

    /// <summary>串口 CLOSE 应答:5 字节填充(照 FreeRDP serial 路径 Stream_Zero 5)。</summary>
    public static byte[] BuildSerialCloseResponse() => new byte[5];

    /// <summary>DEVICE_CONTROL 应答:OutputBufferLength(4)=0,一律按成功回(照 FreeRDP)。</summary>
    public static byte[] BuildDeviceControlResponse() =>
        new RdpWriter().UInt32(0).ToArray();

    /// <summary>
    /// DEVICE_CONTROL 应答带输出缓冲:OutputBufferLength(4)=payload 长度 + payload。
    /// 空输出也写 4 字节 0(和 <see cref="BuildDeviceControlResponse()"/> 一致)。
    /// </summary>
    public static byte[] BuildDeviceControlResponse(ReadOnlySpan<byte> output)
    {
        var w = new RdpWriter().UInt32((uint)output.Length);
        if (!output.IsEmpty)
            w.Raw(output);
        return w.ToArray();
    }

    /// <summary>READ 应答:Length(4)+ 数据本体。数据为空也要写 Length=0。</summary>
    public static byte[] BuildReadResponse(ReadOnlySpan<byte> data)
    {
        var w = new RdpWriter().UInt32((uint)data.Length);
        if (!data.IsEmpty)
            w.Raw(data);
        return w.ToArray();
    }

    /// <summary>
    /// 一条文件信息(FILE_BASIC/STANDARD/ATTRIBUTETAG)。时间用 FILETIME(自 1601-01-01 的 100ns 数)。
    /// ChangeTime 用 WriteTime 顶(照 FreeRDP)。
    /// </summary>
    public static byte[] BuildFileInformation(uint fsInformationClass, long creationTime,
        long lastAccessTime, long lastWriteTime, uint attributes, ulong endOfFile, uint links,
        bool isDirectory, bool deletePending)
    {
        var w = new RdpWriter();
        switch (fsInformationClass)
        {
            case FileInfoBasic:   // Length=36:4×FILETIME + 属性
                w.UInt32(36);
                w.UInt64((ulong)creationTime);
                w.UInt64((ulong)lastAccessTime);
                w.UInt64((ulong)lastWriteTime);
                w.UInt64((ulong)lastWriteTime);   // ChangeTime = LastWrite
                w.UInt32(attributes);
                break;

            case FileInfoStandard: // Length=22:Alloc(8)+EOF(8)+Links(4)+DelPending(1)+Dir(1)
                w.UInt32(22);
                w.UInt64(endOfFile);          // AllocationSize 用 EOF 顶(FreeRDP 同款近似)
                w.UInt64(endOfFile);          // EndOfFile
                w.UInt32(links);
                w.Byte(deletePending ? 1 : 0);
                w.Byte(isDirectory ? 1 : 0);
                break;

            case FileInfoAttributeTag: // Length=8:属性(4)+reparse(4)
                w.UInt32(8);
                w.UInt32(attributes);
                w.UInt32(0);
                break;

            default:
                return System.Array.Empty<byte>();   // 不认识的类:交上层回错误
        }
        return w.ToArray();
    }

    /// <summary>卷信息应答。数值由上层从真实磁盘取(FreeRDP 用 GetDiskFreeSpace/属性),这里只负责摆字节。</summary>
    public static byte[] BuildVolumeInformation(uint fsInformationClass, ulong totalUnits,
        ulong freeUnits, uint sectorsPerUnit, uint bytesPerSector, string fileSystemName)
    {
        var w = new RdpWriter();
        switch (fsInformationClass)
        {
            case FsSizeInformation: // Length=24:Total(8)+Free(8)+SectorsPerUnit(4)+BytesPerSector(4)
                w.UInt32(24).UInt64(totalUnits).UInt64(freeUnits).UInt32(sectorsPerUnit).UInt32(bytesPerSector);
                break;

            case FsFullSizeInformation: // Length=32:Total(8)+CallerAvail(8)+Avail(8)+SectorsPerUnit(4)+BytesPerSector(4)
                w.UInt32(32).UInt64(totalUnits).UInt64(freeUnits).UInt64(freeUnits)
                    .UInt32(sectorsPerUnit).UInt32(bytesPerSector);
                break;

            case FsDeviceInformation: // Length=8:DeviceType(4)+Characteristics(4)
                w.UInt32(8).UInt32(0x00000007 /*FILE_DEVICE_DISK*/).UInt32(0);
                break;

            case FsAttributeInformation:
            {
                // Length=12+nameLen:Attributes(4)+MaxComponent(4)+NameLen(4)+Name(UTF16 含 NUL)
                var name = System.Text.Encoding.Unicode.GetBytes(fileSystemName + "\0");
                var attrs = 0x00000001u | 0x00000002u | 0x00000004u; // 大小写敏感+保留+盘上 Unicode
                w.UInt32((uint)(12 + name.Length)).UInt32(attrs).UInt32(255)
                    .UInt32((uint)name.Length).Raw(name);
                break;
            }

            case FsVolumeInformation:
            {
                // Length=17+labelLen:CreationTime(8)+Serial(4)+LabelLen(4)+SupportsObjects(1)+Label(含 NUL)
                var label = System.Text.Encoding.Unicode.GetBytes(fileSystemName + "\0");
                w.UInt32((uint)(17 + label.Length)).UInt64(0).UInt32(0)
                    .UInt32((uint)label.Length).Byte(0).Raw(label);
                break;
            }

            default:
                return System.Array.Empty<byte>();
        }
        return w.ToArray();
    }

    /// <summary>目录枚举里的一条记录。时间用 FILETIME,名字是不含 NUL 的显示名。</summary>
    public readonly record struct DirEntry(long CreationTime, long LastAccessTime, long LastWriteTime,
        ulong EndOfFile, ulong AllocationSize, uint Attributes, string Name);

    /// <summary>
    /// 一条目录记录(FILE_DIRECTORY/FULL/BOTH/NAMES)。每条 IRP 只回一个,Windows 反复调直到
    /// 上层回 STATUS_NO_MORE_FILES。NextEntryOffset 恒 0(单条)。名字是 UTF-16 不含结尾 NUL。
    /// </summary>
    public static byte[] BuildDirectoryEntry(uint fsInformationClass, in DirEntry entry)
    {
        var name = System.Text.Encoding.Unicode.GetBytes(entry.Name);   // 无 NUL,长度=名字字节数
        var w = new RdpWriter();
        switch (fsInformationClass)
        {
            case DirInfoDirectory: // 64 + nameLen
                w.UInt32((uint)(64 + name.Length)).UInt32(0).UInt32(0);
                WriteFourTimes(w, entry);
                w.UInt32(entry.Attributes).UInt32((uint)name.Length).Raw(name);
                break;

            case DirInfoFull:  // 68:目录 + EaSize(4)
                w.UInt32((uint)(68 + name.Length)).UInt32(0).UInt32(0);
                WriteFourTimes(w, entry);
                w.UInt32(entry.Attributes).UInt32((uint)name.Length).UInt32(0).Raw(name);
                break;

            case DirInfoBoth:  // 93:full + ShortNameLength(1)+ShortName(24)
                w.UInt32((uint)(93 + name.Length)).UInt32(0).UInt32(0);
                WriteFourTimes(w, entry);
                w.UInt32(entry.Attributes).UInt32((uint)name.Length).UInt32(0);   // +EaSize=0
                w.Byte(0);                    // ShortNameLength=0(Reserved 不写)
                w.Raw(new byte[24]);          // ShortName 24 零字节
                w.Raw(name);
                break;

            case DirInfoNames: // 12:NextEntryOffset+FileIndex+FileNameLength+name
                w.UInt32((uint)(12 + name.Length)).UInt32(0).UInt32(0)
                    .UInt32((uint)name.Length).Raw(name);
                break;

            default:
                return System.Array.Empty<byte>();
        }
        return w.ToArray();
    }

    // 目录/基本信息共有的时间戳+尺寸前段:Creation/Access/Write/Change(各8)+EOF(8)+Allocation(8)。
    private static void WriteFourTimes(RdpWriter w, in DirEntry e)
    {
        w.UInt64((ulong)e.CreationTime);
        w.UInt64((ulong)e.LastAccessTime);
        w.UInt64((ulong)e.LastWriteTime);
        w.UInt64((ulong)e.LastWriteTime);   // ChangeTime = LastWrite
        w.UInt64(e.EndOfFile);
        w.UInt64(e.AllocationSize);
    }

    /// <summary>把可读名字摆成定长 8 字节 DOS 设备名:截断到 8,补 0,高位字节换成 '_'。</summary>
    private static byte[] DosName(string name)
    {
        var raw = new byte[8];
        for (var i = 0; i < name.Length && i < 8; i++)
        {
            var c = name[i];
            raw[i] = c > 0x7F ? (byte)'_' : (byte)c;
        }
        return raw;
    }

    private static uint ReadUInt32(byte[] b, int at) =>
        (uint)(b[at] | (b[at + 1] << 8) | (b[at + 2] << 16) | (b[at + 3] << 24));

    private static ulong ReadUInt64(byte[] b, int at) =>
        ReadUInt32(b, at) | ((ulong)ReadUInt32(b, at + 4) << 32);
}