using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// cliprdr 文件剪贴板的报文编解码(MS-RDPECLIP 2.2.5),纯字节、不碰网络也不碰文件系统。
///
/// 文件复制在文本那几条报文之上多三样东西:
///   · FILEGROUPDESCRIPTORW:格式表里报 "FileGroupDescriptorW" 格式,内容是一份
///     [cItems(4) + FILEDESCRIPTORW × n] 清单,描述每个文件的名字、属性、大小、改稿时间;
///   · FILECONTENTS 请求/应答(0x0008 / 0x0009):请求带 [流号 + 文件下标 + 标志 + 偏移 + 要多少],
///     应答只回 [流号 + 数据] —— 长短不对称,两边都容易摆错;
///     长格式名模式下取远端文件就走这条路,一次一块,大文件不用整个进内存;
///   · 带流号的 FORMAT_DATA_REQUEST(2.2.5.3.1.3):正文从 4 字节(id)变 8 字节(id + 流号),
///     只在开了长格式名时出现。短名模式则反过来:每个文件在格式表里各占一条
///     "FileContents"(格式 id 互不相同),靠 id 对号,请求正文仍是 4 字节。
///
/// FILEDESCRIPTORW 定长 592 字节(2.2.5.1.1,字段与 shlobj_core.h 的 FILEDESCRIPTORW 同构):
///   dwFlags(4) + clsid(16) + sizel(8) + pointl(8) + dwFileAttributes(4)
///   + ftCreationTime(8) + ftLastAccessTime(8) + ftLastWriteTime(8)
///   + nFileSizeHigh(4) + nFileSizeLow(4) + cFileName(520)。
/// 文件名在 +72,大小是「高 32 位在前」的两段 —— 摆错一个字段,远端 rdpclip 读到的是乱名字,
/// 于是它一遍遍重发「要清单」却永远不来取内容(2026-11 真机就是这么栽的)。
/// </summary>
public static class RdpClipFiles
{
    /// <summary>标准格式 id:CF_HDROP(15)。本端解出来的文件写进本机剪贴板走的就是它。</summary>
    public const uint CfHdrop = 0x000F;

    /// <summary>文件清单与内容流的格式名(Windows 注册名,大小写不敏感地对)。</summary>
    public const string FormatFileGroupDescriptor = "FileGroupDescriptorW";
    public const string FormatFileContents = "FileContents";

    /// <summary>
    /// 本端报格式表时给这两条自定义格式挑的 id(≥0xC000 即"自定义")。
    /// 短名模式下每个文件一条 FileContents,id 从 <see cref="IdFileContentsBase"/> 起逐文件 +1。
    /// </summary>
    public const uint IdFileGroupDescriptor = 0xC001;
    public const uint IdFileContentsBase = 0xC002;

    /// <summary>
    /// 「首选放置效果」这个格式的注册名。Windows 资源管理器粘贴文件时会读它,
    /// 决定这一paste 是「复制」还是「移动」。真机对照:服务端 rdpclip 的格式表里
    /// 带着这一条(0xC159),我们此前没报 —— 对方的资源管理器拿不到这个偏好,
    /// 有时会把这次粘贴当成「移动」处理,文件在远端被挪走而不是复制一份。
    /// </summary>
    public const string FormatPreferredDropEffect = "Preferred DropEffect";

    /// <summary>
    /// 本端报这个自定义格式时用的 id。取 0xC000:文件那几段占着 0xC001 起(短名模式下
    /// 每文件一条 FileContents,id 从 0xC002 连号排下去),这一段必须躲开它们。
    /// </summary>
    public const uint IdPreferredDropEffect = 0xC000;

    /// <summary>DROPEFFECT_COPY:这一paste 是「复制一份」。</summary>
    public const uint DropEffectCopy = 1;

    /// <summary>DROPEFFECT_MOVE:这一paste 是「移动」。</summary>
    public const uint DropEffectMove = 2;

    // ---- FILEDESCRIPTORW.dwFlags(MS-RDPECLIP 2.2.5.1.1,沿用 shell 的 FD_* 位)----
    public const uint FdAttributes = 0x00000004;
    public const uint FdWriteTime = 0x00000020;
    public const uint FdFileSize = 0x00000040;

    /// <summary>
    /// FD_SHOWPROGRESSUI(0x00004000):让远端粘贴时显示「复制中」进度框。
    /// 规范里这是可选位,但 Windows 自带的 rdpclip.exe 一定会置:真机字节级对照,
    /// 服务端自己的描述符是 <c>flags=0x00004064</c>(属性|大小|改稿时间|进度框),
    /// 我们此前只报 0x00000064 —— 差的就是这一个字节。
    /// </summary>
    public const uint FdProgressUi = 0x00004000;

    /// <summary>shell 属性位:目录。目录条目内容流是空的,取回时只建目录不搬字节。</summary>
    public const uint FileAttributeDirectory = 0x00000010;

    /// <summary>FILEDESCRIPTORW 定长:4 + 16 + 8 + 8 + 4 + 8 + 8 + 8 + 4 + 4 + 520 = 592。</summary>
    public const int DescriptorLength = 592;

    // 各字段在一条描述里的偏移。clsid/sizel/pointl/创建时间/访问时间一律留 0,
    // dwFlags 里也没报它们,远端不会去读。
    private const int OffsetAttributes = 36;
    private const int OffsetWriteTime = 56;
    private const int OffsetSizeHigh = 64;
    private const int OffsetSizeLow = 68;
    private const int OffsetFileName = 72;
    private const int FileNameRoom = 520;      // WCHAR[260]

    /// <summary>
    /// FILECONTENTS_REQUEST 固定正文长:流号(4) + 文件下标(4) + 标志(4)
    /// + 偏移低(4) + 偏移高(4) + 要多少(4)。对号用的是**文件下标**,不是流号。
    /// </summary>
    public const int FileContentsRequestLength = 24;

    /// <summary>dwFlags:问大小。应答数据是 64 位大小,cbRequested 必须正好填 8。</summary>
    public const uint FileContentsSize = 0x00000001;

    /// <summary>dwFlags:要一段内容。从 nPosition 处取 cbRequested 字节。</summary>
    public const uint FileContentsRange = 0x00000002;

    /// <summary>
    /// 一条文件描述。<see cref="Attributes"/> 用 shell 的 FILE_ATTRIBUTES 数值;
    /// <see cref="LastWriteFileTime"/> 是 FILETIME(自 1601-01-01 的 100ns 计数),
    /// 和 .NET 的 DateTime.Ticks 口径不同,差 116444736000000000。
    /// </summary>
    public readonly record struct Descriptor(
        string FileName, uint Attributes, ulong Size, long LastWriteFileTime)
    {
    }

    // ---- FILEGROUPDESCRIPTORW ----

    /// <summary>把一份文件清单编成 FILEGROUPDESCRIPTORW 内容段:cItems(4) + n × 592。</summary>
    public static byte[] BuildFileGroupDescriptor(IReadOnlyList<Descriptor> items)
    {
        var bytes = new byte[4 + items.Count * DescriptorLength];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, (uint)items.Count);

        for (var i = 0; i < items.Count; i++)
            WriteDescriptor(bytes, 4 + i * DescriptorLength, items[i]);

        return bytes;
    }

    /// <summary>
    /// 解出 FILEGROUPDESCRIPTORW 内容段。字节数和 cItems 对不上(不是 4 + n×592)
    /// 就当解不出 —— 宁可这份表作废,也不按猜的步长读出一堆乱名字。
    /// </summary>
    public static Descriptor[] ParseFileGroupDescriptor(byte[] data)
    {
        if (data.Length < 4)
            return [];

        var count = BinaryPrimitives.ReadUInt32LittleEndian(data);
        if (count == 0)
            return [];
        if (count > 4096 || data.Length != 4 + (long)count * DescriptorLength)
            return [];

        var items = new Descriptor[count];
        for (var i = 0L; i < count; i++)
            items[i] = ReadDescriptor(data, 4 + (int)i * DescriptorLength);
        return items;
    }

    private static void WriteDescriptor(byte[] bytes, int at, in Descriptor d)
    {
        // 四个位都报上:属性、大小、改稿时间、进度框。进度框那一位跟着 Windows 的
        // rdpclip.exe 摆(服务端自己的描述符就是 0x4064),少一个字节和真客户端对不上。
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at, 4),
            FdAttributes | FdFileSize | FdWriteTime | FdProgressUi);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + OffsetSizeHigh, 4), (uint)(d.Size >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + OffsetSizeLow, 4), (uint)(d.Size & 0xFFFFFFFFu));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + OffsetAttributes, 4), d.Attributes);
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(at + OffsetWriteTime, 8), d.LastWriteFileTime);
        WriteFixedUtf16(bytes, at + OffsetFileName, Truncate(d.FileName, 259), FileNameRoom);
    }

    private static Descriptor ReadDescriptor(byte[] bytes, int at)
    {
        var sizeHigh = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + OffsetSizeHigh, 4));
        var sizeLow = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + OffsetSizeLow, 4));
        var attrs = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(at + OffsetAttributes, 4));
        var writeTime = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(at + OffsetWriteTime, 8));
        var name = ReadFixedUtf16(bytes, at + OffsetFileName, FileNameRoom);
        return new Descriptor(name, attrs, ((ulong)sizeHigh << 32) | sizeLow, writeTime);
    }

    // ---- FILECONTENTS_REQUEST / RESPONSE(0x0008 / 0x0009)----

    /// <summary>
    /// 问远端某个文件有多大。<paramref name="index"/> 是它在文件清单里的下标(从 0 数);
    /// <paramref name="streamId"/> 是本端自己挑的对号,应答里原样带回来。
    /// </summary>
    public static byte[] BuildFileContentsSizeRequest(uint streamId, int index) =>
        RdpCliprdr.Build(RdpCliprdr.MsgFileContentsRequest, 0,
            BuildFileContentsRequestBody(streamId, index, FileContentsSize, 0, 8));

    /// <summary>要远端某个文件的一段内容。</summary>
    public static byte[] BuildFileContentsRangeRequest(uint streamId, int index, ulong position, uint count) =>
        RdpCliprdr.Build(RdpCliprdr.MsgFileContentsRequest, 0,
            BuildFileContentsRequestBody(streamId, index, FileContentsRange, position, count));

    private static byte[] BuildFileContentsRequestBody(
        uint streamId, int index, uint flags, ulong position, uint count)
    {
        var bytes = new byte[FileContentsRequestLength];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, streamId);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(4, 4), index);   // lindex 是有符号的
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(8, 4), flags);
        // 64 位偏移按规范拆成低/高两段,不是一整块 8 字节。
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(12, 4), (uint)(position & 0xFFFF_FFFFu));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(16, 4), (uint)(position >> 32));
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(20, 4), count);
        return bytes;
    }

    /// <summary>从 FILECONTENTS_REQUEST 里读回全部字段。正文不够返回 false。</summary>
    public static bool TryReadFileContentsRequest(
        byte[] data, out uint streamId, out int index, out uint flags, out ulong position, out uint count)
    {
        streamId = 0;
        index = 0;
        flags = 0;
        position = 0;
        count = 0;
        if (data.Length < FileContentsRequestLength)
            return false;

        streamId = BinaryPrimitives.ReadUInt32LittleEndian(data);
        index = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
        flags = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(8, 4));
        var low = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(12, 4));
        var high = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(16, 4));
        position = ((ulong)high << 32) | low;
        count = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(20, 4));
        return true;
    }

    /// <summary>
    /// 回一段文件内容:只有流号(4) + 数据。规范里这条应答**不带偏移也不带长度** ——
    /// 给的是哪一段,对端拿请求里那个偏移自己算。多写 12 字节的"偏移+长度",
    /// 对端会把它们当成文件开头的内容(2026-11 真机就是这么栽的)。
    /// </summary>
    public static byte[] BuildFileContentsResponse(uint streamId, byte[] data) =>
        RdpCliprdr.Build(RdpCliprdr.MsgFileContentsResponse, RdpCliprdr.ResponseOk,
            BuildFileContentsResponseBody(streamId, data));

    /// <summary>问大小的应答:数据段是 64 位大小,正好 8 字节。</summary>
    public static byte[] BuildFileContentsSizeResponse(uint streamId, ulong size)
    {
        var body = new byte[12];
        BinaryPrimitives.WriteUInt32LittleEndian(body, streamId);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(4, 8), size);
        return RdpCliprdr.Build(RdpCliprdr.MsgFileContentsResponse, RdpCliprdr.ResponseOk, body);
    }

    /// <summary>取不到这一段(目录、没权限、下标不对):如实回 CB_RESPONSE_FAIL,别让对方干等。</summary>
    public static byte[] BuildFileContentsFailure(uint streamId) =>
        RdpCliprdr.Build(RdpCliprdr.MsgFileContentsResponse, RdpCliprdr.ResponseFail,
            BuildFileContentsResponseBody(streamId, []));

    private static byte[] BuildFileContentsResponseBody(uint streamId, byte[] data)
    {
        var bytes = new byte[4 + data.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(bytes, streamId);
        data.CopyTo(bytes.AsSpan(4));
        return bytes;
    }

    /// <summary>从 FILECONTENTS_RESPONSE 里读回流号和后面那段数据。正文不够返回 false。</summary>
    public static bool TryReadFileContentsResponse(byte[] data, out uint streamId, out byte[] payload)
    {
        streamId = 0;
        payload = [];
        if (data.Length < 4)
            return false;

        streamId = BinaryPrimitives.ReadUInt32LittleEndian(data);
        payload = data[4..];
        return true;
    }

    /// <summary>把一份文件清单报成 FORMAT_DATA_RESPONSE 整条报文(服务端来要描述符时回它)。</summary>
    public static byte[] BuildFileGroupDescriptorResponse(IReadOnlyList<Descriptor> items) =>
        RdpCliprdr.Build(RdpCliprdr.MsgFormatDataResponse, RdpCliprdr.ResponseOk,
            BuildFileGroupDescriptor(items));

    // ---- 落盘辅助 ----

    /// <summary>
    /// 把远端报的文件名装成本机可用的安全文件名:去掉路径分隔和非法字符,
    /// 空名字兜底成 "file"。远端给的名字里可能带子目录(整目录复制时),
    /// 分隔符换成下划线,不做嵌套 —— 目录内容本来就是打平成一条 streams 报的。
    /// </summary>
    public static string SafeFileName(string? name)
    {
        var raw = (name ?? "").Trim();
        if (raw.Length == 0)
            return "file";

        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0')
                sb.Append('_');
            else if (c < 0x20)
                sb.Append('_');
            else
                sb.Append(c);
        }

        var s = sb.ToString();
        // 尾点/尾空格会被 Windows 悄悄吃掉,文件名留太长也顶不住,截一下。
        s = s.TrimEnd('.', ' ');
        return s.Length == 0 ? "file" : (s.Length > 180 ? s[..180] : s);
    }

    /// <summary>
    /// 把远端文件清单里的相对名字(整目录复制时会带子目录,如 <c>dir\sub\a.txt</c>)
    /// 装成安全的相对路径:逐段消毒、丢掉空段与 <c>.</c>/<c>..</c>,最多保留 16 层。
    /// 落盘时用 <see cref="Path.Combine(string,string)"/> 拼到临时目录下,天然挡掉越界。
    /// </summary>
    public static string SafeRelativePath(string? name)
    {
        var raw = (name ?? "").Trim();
        if (raw.Length == 0)
            return "file";

        var parts = new List<string>();
        foreach (var piece in raw.Split('\\', '/'))
        {
            var seg = piece.Trim();
            if (seg.Length == 0 || seg == ".")
                continue;
            if (seg == "..")
                continue;
            var safe = SafeSegment(seg);
            if (safe.Length == 0)
                continue;
            parts.Add(safe);
            if (parts.Count >= 16)
                break;
        }

        return parts.Count == 0 ? "file" : string.Join('\\', parts);
    }

    private static string SafeSegment(string raw)
    {
        var sb = new StringBuilder(raw.Length);
        foreach (var c in raw)
        {
            if (c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0')
                sb.Append('_');
            else if (c < 0x20)
                sb.Append('_');
            else
                sb.Append(c);
        }

        var s = sb.ToString().TrimEnd('.', ' ');
        return s.Length > 120 ? s[..120] : s;
    }

    /// <summary>当前时间 → FILETIME(100ns 自 1601-01-01)。</summary>
    public static long NowFileTime() => DateTime.Now.ToFileTime();

    private static string Truncate(string s, int max) => s.Length > max ? s[..max] : s;

    private static void WriteFixedUtf16(byte[] bytes, int at, string text, int room)
    {
        var enc = Encoding.Unicode.GetBytes(text);
        // room 末尾两字节留给结尾 NUL(数组本来就是 0,写满 enc 即可,不越 room)。
        Array.Copy(enc, 0, bytes, at, Math.Min(enc.Length, room));
    }

    private static string ReadFixedUtf16(byte[] bytes, int at, int room)
    {
        var sb = new StringBuilder();
        for (var i = 0; i + 1 < room; i += 2)
        {
            var c = (char)(bytes[at + i] | (bytes[at + i + 1] << 8));
            if (c == '\0')
                break;
            sb.Append(c);
        }
        return sb.ToString();
    }
}
