using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// 剪贴板通道 cliprdr 的报文编解码(MS-RDPECLIP),纯字节、不碰网络也不碰本机剪贴板。
///
/// 每条报文前面是 8 字节 CLIPRDR_HEADER:<c>msgType(2) + msgFlags(2) + dataLen(4)</c>。
/// msgType 的取值表在 2.2.2.1,别照着感觉编号:能力集是 <b>CB_CLIP_CAPS 0x0007</b>,
/// 而 0x0001 是服务端发下来的 CB_MONITOR_READY —— 写反了服务端的 rdpclip 会当坏报文,
/// 整条通道后面就再也不给你发格式表了(真机上就是这么栽的)。
///
/// 这一层做文本(CF_UNICODETEXT)双向:
///   · 远端复制 → 服务端发 FORMAT_LIST → 本端回 FORMAT_LIST_RESPONSE(OK),再发 FORMAT_DATA_REQUEST 要内容
///     → 服务端回 FORMAT_DATA_RESPONSE(msgFlags 带 CB_RESPONSE_OK);
///   · 本机复制 → 本端报 FORMAT_LIST → 服务端来 FORMAT_DATA_REQUEST → 本端回 FORMAT_DATA_RESPONSE。
///
/// 文件剪贴板(FileGroupDescriptorW/FileContents、FILECONTENTS 分块报文)的正文结构在
/// <see cref="RdpClipFiles"/>,它套的就是这里的 8 字节头;图片和其它格式仍不接,如实记一句。
/// </summary>
public static class RdpCliprdr
{
    // ---- 消息类型(MS-RDPECLIP 2.2.2.1 的 msgType 表)----
    public const ushort MsgMonitorReady = 0x0001;
    public const ushort MsgFormatList = 0x0002;
    public const ushort MsgFormatListResponse = 0x0003;
    public const ushort MsgFormatDataRequest = 0x0004;
    public const ushort MsgFormatDataResponse = 0x0005;
    public const ushort MsgTempDirectory = 0x0006;
    public const ushort MsgCapabilities = 0x0007;
    public const ushort MsgFileContentsRequest = 0x0008;
    public const ushort MsgFileContentsResponse = 0x0009;

    /// <summary>
    /// 【非规范,默认不发】曾以为能力交换有个 0x0010 的「收尾应答」。查 MS-RDPECLIP 2.2.1 的
    /// msgType 表,合法类型只到 CB_UNLOCK_CLIPDATA(0x000B);3.1.4 的初始化序列也只有
    /// 服务端 CAPS → 服务端 Monitor Ready → 本端 CAPS → 临时目录 → 格式表 这五步。
    /// 把这条未知类型发给 rdpclip,整条通道会被判坏,之后本端任何报文都读不到。
    /// 常量与 BuildCapsResponse 仅留给真机 A/B 复现。
    /// </summary>
    public const ushort MsgCapsResponse = 0x0010;

    /// <summary>标准剪贴板格式 id:CF_UNICODETEXT(UTF-16LE,结尾带 NUL)。</summary>
    public const uint CfUnicodeText = 0x000D;

    /// <summary>msgFlags:应答类报文(格式表应答、内容应答)的成功/失败位。</summary>
    public const uint ResponseOk = 0x00000001;
    public const uint ResponseFail = 0x00000002;

    /// <summary>
    /// 通用能力集 flags:格式名用长名字(UTF-16)。不开这一位,两边都用 32 字节的短名槽位。
    /// 这一位只在**能力集**的 generalFlags 里有意义;同一数值(0x00000002)在 FORMAT_LIST 那条
    /// PDU 的 msgFlags 里是 CB_RESPONSE_FAIL —— 别把两处混用,格式表上的 msgFlags 只能是 0 或
    /// CB_ASCII_NAMES(0x0004)。以前照着这里的注释把 0x2 打到格式表上,rdpclip 当失败应答丢掉。
    /// </summary>
    public const uint CapUseLongFormatNames = 0x00000002;

    /// <summary>
    /// 文件剪贴板必需的两项能力。不开它们,服务端的 rdpclip 根本不会把
    /// FileGroupDescriptorW / FileContents 放进远端格式表 —— 远端复制文件时本机
    /// 什么都看不着(只剩纯文本能用)。系统自带远程桌面和 FreeRDP 都开这两位。
    /// 0x04 = 允许把文件内容流式传过来;0x08 = 只传内容、不传本机看不懂的路径。
    /// 0x10(可锁定)和 0x20(大文件)不开:前者要我们实现锁定语义,后者会把
    /// FILECONTENTS_REQUEST 里的长度/偏移换成 64 位,报文摆法整个变一套。
    /// </summary>
    public const uint CapStreamFileClip = 0x00000004;
    public const uint CapFileClipNoFilePaths = 0x00000008;

    /// <summary>0x10 = 本端支持锁定剪贴板数据;0x20 = 文件内容用 64 位长度/偏移。</summary>
    public const uint CapCanLockClipdata = 0x00000010;
    public const uint CapFileContentsLongSize = 0x00000020;

    /// <summary>能力集协商的协议版本。1 是最老也最通用的版本,Windows 服务端都认。</summary>
    public const ushort ProtocolVersion = 1;

    /// <summary>
    /// 通用能力集里的 version 字段(不是本端自己的版本号)。规范:开了长格式名就必须是 2,
    /// 否则是 1。真机服务端发来的 <c>... 02 00 00 00 3E 00 00 00</c> 就是这个 2 + generalFlags 0x3E。
    /// </summary>
    public const uint CapsVersion1 = 0x00000001;
    public const uint CapsVersionLongNames = 0x00000002;

    /// <summary>能力集类型:通用能力集(generalFlags + lockPeriod)。</summary>
    private const ushort CapTypeGeneral = 0x0001;

    private const int HeaderLength = 8;

    /// <summary>短格式名里名字那一段的固定长度:32 字节,不够补 0。</summary>
    private const int ShortNameBytes = 32;

    /// <summary>
    /// 通用能力集的字节长度,含它自己的 4 字节头:type(2) + lengthCapability(2) + version(4)
    /// + generalFlags(4) = 12。真机服务端发来的是 <c>01 00 0C 00 02 00 00 00 3E 00 00 00</c>,
    /// 长度写的就是 12 —— 后面没有别的字段。
    /// </summary>
    private const int GeneralCapabilityLength = 12;

    /// <summary>
    /// 临时目录报文的字段:260 个 UTF-16 字符(520 字节),结尾一个 NUL。
    /// 规范与 FreeRDP(MS-RDPECLIP 2.2.2.2.3.1:"Path must be 260 UTF16 characters with
    /// '\0' termination")都按 UTF-16 算 —— 以前这里发的是 260 字节单字节字符集,少了一半、
    /// 编码也不对,rdpclip 会把整段初始化判坏,后面连本机格式表都不回。
    /// </summary>
    private const int TempDirectoryChars = 260;

    /// <summary>一条解出来的 cliprdr 报文。<see cref="Data"/> 已经按 dataLen 裁好。</summary>
    public readonly record struct Pdu(ushort MsgType, uint MsgFlags, byte[] Data);

    /// <summary>FORMAT_LIST 里报的一条格式:标准格式 id + 可选的自定义名字。</summary>
    public readonly record struct Format(uint Id, string? Name);

    /// <summary>
    /// 能力集读出来的东西:通用能力集的 version 与 generalFlags。
    /// 外层头固定是 cCapabilitiesSets(2) + pad1(2),后面紧跟能力集数组 —— 没有 lockPeriod 这种字段。
    /// </summary>
    public readonly record struct Caps(uint Version, uint GeneralFlags);

    /// <summary>
    /// 把一条准备发出去的报文说成人话,连头部原文一起打出来。
    /// 排查「服务端收了但不吭声」时,唯一能对照的就是我们实际摆出去的字节。
    /// </summary>
    public static string Describe(byte[] pdu)
    {
        if (!TryRead(pdu, out var msg))
            return $"{pdu.Length} 字节(头部读不出) {Convert.ToHexString(pdu.AsSpan(0, Math.Min(16, pdu.Length)))}";

        var body = Convert.ToHexString(msg.Data.AsSpan(0, Math.Min(32, msg.Data.Length)));
        return $"类型 0x{msg.MsgType:X4} flags 0x{msg.MsgFlags:X} dataLen {msg.Data.Length} 头部 {Convert.ToHexString(pdu.AsSpan(0, HeaderLength))} 正文 {body}";
    }

    /// <summary>读一条 cliprdr 报文。字节不够或 dataLen 超出实到长度就返回 false。</summary>
    public static bool TryRead(byte[] pdu, out Pdu result)
    {
        result = default;
        if (pdu.Length < HeaderLength)
            return false;

        var msgType = (ushort)(pdu[0] | (pdu[1] << 8));
        var msgFlags = (uint)(pdu[2] | (pdu[3] << 8));
        var dataLen = (uint)(pdu[4] | (pdu[5] << 8) | (pdu[6] << 16) | (pdu[7] << 24));
        if (HeaderLength + dataLen > pdu.Length)
            return false;

        result = new Pdu(msgType, msgFlags, pdu[HeaderLength..(HeaderLength + (int)dataLen)]);
        return true;
    }

    /// <summary>
    /// 本端能力通告(2.2.2.1.1):外层 cCapabilitiesSets(2) + pad1(2),紧跟一个通用能力集
    /// [type(2) + lengthCapability(2) + version(4) + generalFlags(4)]。
    ///
    /// 以前这里是把对端那份字节「镜像」回来:generalFlags 填进 version 槽、lockPeriod 填进
    /// generalFlags 槽,靠撞巧和服务端那份长得一模一样。那种写法一旦要改成长/短名就对不上,
    /// 会出现「通告长名却发短名格式表」的自相矛盾,所以按规范逐字段摆。
    /// </summary>
    public static byte[] BuildCapabilities(bool longNames = false,
        uint? overrideVersion = null, uint? overrideFlags = null)
    {
        var version = overrideVersion ?? (longNames ? CapsVersionLongNames : CapsVersion1);
        var flags = overrideFlags ?? (longNames
            ? CapUseLongFormatNames | CapStreamFileClip | CapFileClipNoFilePaths
            : 0u);

        var body = new RdpWriter()
            .UInt16(1)                                                // cCapabilitiesSets
            .UInt16(0)                                                // pad1
            .UInt16(CapTypeGeneral)
            .UInt16(GeneralCapabilityLength)
            .UInt32(version)                                          // version
            .UInt32(flags)                                            // generalFlags
            .ToArray();

        return Build(MsgCapabilities, 0, body);
    }

    /// <summary>
    /// 【非规范,默认不发】按当初误读的「收尾应答」摆法造一条 0x0010:正文是服务端能力集的
    /// 原样拷贝。规范里没有这条报文,见 <see cref="MsgCapsResponse"/>。
    /// 只由 RdpDiagnostics.CliprdrSendWildCapsResponse 这个 A/B 开关调用。
    /// </summary>
    public static byte[] BuildCapsResponse(byte[] serverCapabilityBody) =>
        Build(MsgCapsResponse, 0, serverCapabilityBody);

    /// <summary>
    /// 报本机的临时目录(2.2.2.2.3.1)。规范原文:
    ///   wszTempDir (520 bytes): A 520-byte block that contains a null-terminated string ...
    ///   Any space not used in this field SHOULD be filled with null characters.
    /// 也就是说这是**定长 520 字节的块**(260 个 WCHAR),DataLength 就填 520 —— 系统自带远程桌面和
    /// FreeRDP 都这么发。上一轮我把它改成「路径+NUL」的精确长度(42 字目录发 86 字节),
    /// 那是照着一份旧版文档读的,反而偏离了现行规范和真客户端的摆法,现在改回来。
    /// padded=false 只留给 A/B 打靶,默认不能再走。
    /// 太长截到 259 个字符,留最后一个给 NUL。
    /// </summary>
    public static byte[] BuildTempDirectory(string path, bool padded = true)
    {
        var text = path ?? string.Empty;
        if (text.Length > TempDirectoryChars - 1)
            text = text[..(TempDirectoryChars - 1)];
        var bytes = Encoding.Unicode.GetBytes(text);      // UTF-16LE,不含 BOM

        if (padded)
        {
            var slot = new byte[TempDirectoryChars * 2];  // 260 个 WCHAR,零初始化即结尾 NUL
            Array.Copy(bytes, slot, Math.Min(bytes.Length, slot.Length - 2));
            return Build(MsgTempDirectory, 0, slot);
        }

        var withNul = new byte[bytes.Length + 2];         // 最后那个 WCHAR 就是 NUL
        Array.Copy(bytes, withNul, bytes.Length);
        return Build(MsgTempDirectory, 0, withNul);
    }

    /// <summary>
    /// 读对端的能力集。外层固定是 cCapabilitiesSets(2) + pad1(2),个数走不完就返回 false;
    /// 读不出通用能力集时按 version 1、flags 全 0 算(等于「对端没开任何增强」)。
    /// </summary>
    public static Caps ReadCapabilities(byte[] data)
    {
        if (data.Length >= 4 && TryReadCapsSets(data, out var version, out var flags))
            return new Caps(version, flags);

        return new Caps(CapsVersion1, 0);
    }

    /// <summary>从第 4 字节起走能力集数组。个数、每个的长度都对得上才算读通,顺手取回通用能力集的 version 和 flags。</summary>
    private static bool TryReadCapsSets(byte[] data, out uint version, out uint generalFlags)
    {
        version = CapsVersion1;
        generalFlags = 0;

        var count = data[0] | (data[1] << 8);
        var sets = 4;
        if (count is < 0 or > 16 || sets + count * 4 > data.Length)
            return false;

        for (var i = 0; i < count; i++)
        {
            if (sets + 3 >= data.Length)
                return false;
            var type = (ushort)(data[sets] | (data[sets + 1] << 8));
            var length = data[sets + 2] | (data[sets + 3] << 8);
            if (length < 4 || sets + length > data.Length)
                return false;
            if (type == CapTypeGeneral && length >= 12)
            {
                version = ReadUInt32(data, sets + 4);
                generalFlags = ReadUInt32(data, sets + 8);
            }
            sets += length;
        }
        return true;
    }

    /// <summary>应答「收到你的格式表」。规范说这一条要用 CB_RESPONSE_OK/FAIL 表态,别发 0。</summary>
    public static byte[] BuildFormatListResponse(uint msgFlags = ResponseOk) =>
        Build(MsgFormatListResponse, msgFlags, []);

    /// <summary>
    /// 报本机能提供的格式表(MS-RDPECLIP 2.2.5.1.1.1)。正文**没有条数字段**,就是一组条目
    /// 紧挨着排到 dataLen 用完为止,两种摆法:
    ///   · 短格式名:每条 [id(4) + 名字(定长 32 字节,不足补 0)] = 36 字节;
    ///   · 长格式名:每条 [id(4) + UTF-16 名 + 结尾 NUL],标准格式的名字就是单个 UTF-16 NUL(2 字节)。
    /// 用哪种由对端能力集里那一位置决定,不能自己挑。
    ///
    /// 计数字段是误读:早先这里在开头缀了一个 ClipboardFormatCount(4 字节),理由是「rdpclip
    /// 拿前 4 字节当条数」。2026-11 拿真实的系统自带远程桌面经代理的报文一对就露馅了 —— 它报四条标准文本
    /// 格式时数据段正好 4x6 = 24 字节(dataLen 0x18),一个字节都不多:
    ///   0D000000 0000 | 10000000 0000 | 01000000 0000 | 07000000 0000
    /// 也就是 UNICODETEXT/LOCALE/TEXT/OEMTEXT 四条。多出来的那 4 字节会把它第一条的 id 读成
    /// 「共 13 条」全表错位,rdpclip 随后既不应答本端格式表、也不再推远端格式表。
    /// 空表就是 dataLen 0、正文空。
    /// </summary>
    public static byte[] BuildFormatList(bool longNames = false, params Format[] formats)
    {
        var writer = new RdpWriter();

        foreach (var (id, name) in formats)
        {
            writer.UInt32(id);
            if (longNames)
            {
                writer.Raw(Encoding.Unicode.GetBytes((name ?? string.Empty) + "\0"));
                continue;
            }

            // 定长槽位:标准格式(CF_* 的 id 都小于 0xC000)没有名字,整槽补 0;自定义名是 ASCII,超长截断。
            var slot = new byte[ShortNameBytes];
            if (id >= 0xC000 && !string.IsNullOrEmpty(name))
            {
                var ascii = Encoding.ASCII.GetBytes(name);
                Array.Copy(ascii, slot, Math.Min(ascii.Length, ShortNameBytes - 1));
            }
            writer.Raw(slot);
        }

        // FORMAT_LIST 的 msgFlags 只承载 CB_ASCII_NAMES(0x04);长名/短名是 caps 协商时定好的
        // (generalFlags 里的 CB_USE_LONG_FORMAT_NAMES),不在每条 PDU 的 msgFlags 上重复。
        // 关键:0x02 在 msgFlags 里是 CB_RESPONSE_FAIL(和 caps 里的 CB_USE_LONG_FORMAT_NAMES
        // 同值不同义),打在格式表上 rdpclip 会当成"失败的应答"整条丢弃 —— 之前本机→远端、
        // 远端→本机两个方向全哑就栽在这。所以 flag 一律 0(和 FreeRDP 一致)。
        return Build(MsgFormatList, 0, writer.ToArray());
    }

    /// <summary>
    /// 从 FORMAT_LIST 里读格式表。正文无条数字段(见 <see cref="BuildFormatList"/>),从第 0 字节起
    /// 就是条目。长短名以能力集协商出来的为准;只有调用方没给(inline 为 null)时才靠
    /// 「正文长度整除 36」猜短名。
    /// <paramref name="longNames"/> 传的是 CB_USE_LONG_FORMAT_NAMES(不是每条 PDU 的 msgFlags ——
    /// 那里只有 CB_ASCII_NAMES 有含义)。dataLen 为 0 就是空表(延迟渲染或剪贴板被清空)。
    /// </summary>
    public static Format[] ReadFormats(byte[] data, bool? longNames = null)
    {
        if (data.Length < 4 + 2)
            return [];

        var useShort = longNames == false
            || (longNames is null && data.Length % ShortEntry == 0);
        return useShort ? ReadShortFormats(data, 1024) : ReadLongFormats(data, 1024);
    }

    /// <summary>短名模式一条格式占的字节数:id(4) + 32 字节定长名字。</summary>
    private const int ShortEntry = 4 + ShortNameBytes;

    private static Format[] ReadShortFormats(byte[] data, int maxCount)
    {
        var formats = new List<Format>(Math.Min(maxCount, data.Length / ShortEntry));
        for (var at = 0; at + ShortEntry <= data.Length && formats.Count < maxCount; at += ShortEntry)
        {
            var id = ReadUInt32(data, at);
            // 名字是定长 32 字节里的一段 ASCII,没有名字时整槽是 0。
            var name = ReadAsciiName(data, at + 4, ShortNameBytes);
            formats.Add(new Format(id, id >= 0xC000 ? name : null));
        }
        return formats.ToArray();
    }

    /// <summary>
    /// 长名表:「id(4) + UTF-16 名 + NUL」一组连排,至多拆 <paramref name="maxCount"/> 组。
    /// 标准格式没有名字,名字段就是单个 UTF-16 NUL。
    /// </summary>
    private static Format[] ReadLongFormats(byte[] data, int maxCount)
    {
        var formats = new List<Format>();
        var at = 0;
        while (at + 4 <= data.Length && formats.Count < maxCount && formats.Count < 1024)
        {
            var id = ReadUInt32(data, at);
            at += 4;

            var sb = new StringBuilder();
            while (at + 1 < data.Length)
            {
                var ch = (char)(data[at] | (data[at + 1] << 8));
                at += 2;
                if (ch == '\0')
                    break;
                sb.Append(ch);
            }
            formats.Add(new Format(id, sb.Length > 0 ? sb.ToString() : null));
        }
        return formats.ToArray();
    }

    private static string? ReadAsciiName(byte[] data, int at, int room)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < room && at + i < data.Length; i++)
        {
            var c = data[at + i];
            if (c == 0)
                break;
            sb.Append((char)c);
        }
        return sb.Length > 0 ? sb.ToString() : null;
    }

    /// <summary>FORMAT_LIST 里是否有我们愿意接的格式(文本,或延迟渲染的空表)。</summary>
    public static bool WantsText(Format[] formats) =>
        formats.Length == 0 || Array.Exists(formats, f => f.Id == CfUnicodeText);

    /// <summary>
    /// 向远端要某个格式的内容。开了长格式名时,取 "FileContents" 这类按流区分的格式
    /// 要把 4 字节的正文扩成 8 字节(id + 流号,2.2.5.3.1.3),<paramref name="streamId"/>
    /// 给 null 就还是老的四字节摆法。
    /// </summary>
    public static byte[] BuildFormatDataRequest(uint formatId, uint? streamId = null)
    {
        var writer = new RdpWriter().UInt32(formatId);
        if (streamId is { } id)
            writer.UInt32(id);
        return Build(MsgFormatDataRequest, 0, writer.ToArray());
    }

    /// <summary>从 FORMAT_DATA_REQUEST 里取回要的格式 id。</summary>
    public static bool TryReadRequestedFormat(byte[] data, out uint formatId)
    {
        return TryReadRequestedFormat(data, out formatId, out _);
    }

    /// <summary>
    /// 同上,但正文是 8 字节时把流号也带回来(长格式名 + FileContents 的摆法)。
    /// 四字节的老正文流号给 0,调用方按"正文是不是 8 字节"区分有没有流号就行。
    /// </summary>
    public static bool TryReadRequestedFormat(byte[] data, out uint formatId, out uint streamId)
    {
        formatId = 0;
        streamId = 0;
        if (data.Length < 4)
            return false;
        formatId = ReadUInt32(data, 0);
        if (data.Length >= 8)
            streamId = ReadUInt32(data, 4);
        return true;
    }

    /// <summary>
    /// 回给远端的文本内容。FORMAT_DATA_RESPONSE 的内容段(2.2.2.5)前面不接 id、也不接长度,
    /// 整段就是剪贴板数据本身;多包 8 字节会让远端粘出来一坨乱码。
    /// </summary>
    public static byte[] BuildFormatDataResponse(byte[] content) =>
        Build(MsgFormatDataResponse, ResponseOk, content);

    /// <summary>远端来要内容但本机没有:如实回 CB_RESPONSE_FAIL,别让它干等。</summary>
    public static byte[] BuildFormatDataFailure() =>
        Build(MsgFormatDataResponse, ResponseFail, []);

    /// <summary>把一段文本装成 CF_UNICODETEXT 的内容:UTF-16LE,结尾一个 NUL。</summary>
    public static byte[] EncodeUnicodeText(string text) => Encoding.Unicode.GetBytes(text + "\0");

    /// <summary>解 CF_UNICODETEXT 的内容。结尾的 NUL 不算进文本(远端可能带一两个,全部去掉)。</summary>
    public static string DecodeUnicodeText(byte[] payload)
    {
        if (payload.Length < 2)
            return "";

        var text = Encoding.Unicode.GetString(payload);
        return text.TrimEnd('\0');
    }

    private static uint ReadUInt32(byte[] data, int at) =>
        (uint)(data[at] | (data[at + 1] << 8) | (data[at + 2] << 16) | (data[at + 3] << 24));

    internal static byte[] Build(ushort msgType, uint msgFlags, byte[] body) =>
        new RdpWriter()
            .UInt16(msgType)
            .UInt16((int)(msgFlags & 0xFFFF))
            .UInt32((uint)body.Length)
            .Raw(body)
            .ToArray();
}
