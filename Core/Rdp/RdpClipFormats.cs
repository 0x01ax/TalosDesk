using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// 剪贴板里文本/文件之外的两种常用格式:位图(CF_DIB)与 HTML(HTML Format)。
/// 纯字节转换,不碰本机剪贴板。
///
///   · CF_DIB(0x0008):正文就是一串 <c>BITMAPINFOHEADER + 调色板(可选) + 像素</c>,
///     没有 BITMAPFILEHEADER("BM" 那 14 字节),RDP 两端都按这一口径转;
///   · "HTML Format":Windows 注册格式,内容不是裸 HTML,而是一段带
///     <c>Version / StartHTML / EndHTML / StartFragment / EndFragment</c> 偏移头的
///     UTF-8 文本。偏移按**字节**从整段开头算。这里负责打包成规范头、以及从
///     远端来的头里切出片段(偏移坏了就退回到按注释标记切)。
/// </summary>
public static class RdpClipFormats
{
    /// <summary>标准剪贴板格式 id:CF_DIB(与设备无关位图)。</summary>
    public const uint CfDib = 0x0008;

    /// <summary>标准剪贴板格式 id:CF_DIBV5(带 alpha 的位图,本端只转发不解释)。</summary>
    public const uint CfDibV5 = 0x0011;

    /// <summary>Windows 注册的 HTML 格式名。</summary>
    public const string FormatHtml = "HTML Format";

    /// <summary>
    /// 本端报格式表时给 "HTML Format" 挑的自定义 id。文件内容流在短名模式下占用
    /// 0xC002 起最多 1024 格(到 0xC401),这里取 0xC500 避开它们,和
    /// PreferredDropEffect(0xC000)也不冲突。
    /// </summary>
    public const uint IdHtmlFormat = 0xC500;

    private const string StartFragMarker = "<!--StartFragment-->";
    private const string EndFragMarker = "<!--EndFragment-->";

    /// <summary>粗检是不是一份 DIB:至少 40 字节且 biSize 是常见头长。</summary>
    public static bool LooksLikeDib(byte[]? data)
    {
        if (data is null || data.Length < 40)
            return false;
        var size = BinaryPrimitives.ReadUInt32LittleEndian(data);
        return size is 40 or 52 or 56 or 108 or 124 && size <= (uint)data.Length;
    }

    /// <summary>
    /// 把一段 HTML 包成 Windows "HTML Format":带偏移头的 UTF-8 文本。
    /// <paramref name="html"/> 可以是完整文档也可以只是片段 —— 没有 &lt;html&gt; 壳时
    /// 自动补上,保证 StartHTML/EndHTML 指向的是一份完整文档;片段两端补上
    /// StartFragment/EndFragment 注释标记,与系统自带剪贴板一致。
    /// </summary>
    public static byte[] EncodeHtml(string html)
    {
        html ??= "";

        var fragment = html;
        var lower = html.ToLowerInvariant();
        string contextBefore = "<html><body>\r\n";
        string contextAfter = "\r\n</body></html>";
        if (!lower.Contains("<html", StringComparison.Ordinal))
        {
            // 片段:文档外壳由这里补。
        }
        else
        {
            // 已是完整文档:整份都算片段,外壳留空,方便远端直接粘贴。
            contextBefore = "";
            contextAfter = "";
        }

        var prefix = "Version:0.9\r\n" +
                     "StartHTML:{0:D10}\r\n" +
                     "EndHTML:{1:D10}\r\n" +
                     "StartFragment:{2:D10}\r\n" +
                     "EndFragment:{3:D10}\r\n";

        var headerLen = string.Format(CultureInfo.InvariantCulture, prefix, 0, 0, 0, 0).Length;
        var beforeBytes = Encoding.UTF8.GetByteCount(contextBefore);
        var markerBytes = Encoding.UTF8.GetByteCount(StartFragMarker);
        var fragmentBytes = Encoding.UTF8.GetByteCount(fragment);
        var docBytes = beforeBytes + markerBytes + fragmentBytes +
                       Encoding.UTF8.GetByteCount(EndFragMarker) + Encoding.UTF8.GetByteCount(contextAfter);

        var startHtml = headerLen;
        var startFragment = startHtml + beforeBytes + markerBytes;
        var endFragment = startFragment + fragmentBytes;
        var endHtml = startHtml + docBytes;

        var header = string.Format(CultureInfo.InvariantCulture, prefix,
            startHtml, endHtml, startFragment, endFragment);

        var text = header + contextBefore + StartFragMarker + fragment + EndFragMarker + contextAfter;
        return Encoding.UTF8.GetBytes(text);
    }

    /// <summary>
    /// 从 "HTML Format" 内容里取出 HTML 片段。优先按 StartFragment/EndFragment
    /// 的字节偏移切;偏移缺失或越界时退回按注释标记切;再不行就整段(去掉偏移头)
    /// 当 HTML 用,不丢内容。
    /// </summary>
    public static string DecodeHtml(byte[] data)
    {
        if (data.Length == 0)
            return "";

        var bytes = data;
        if (!TryReadOffset(bytes, "StartFragment:", out var start) ||
            !TryReadOffset(bytes, "EndFragment:", out var end) ||
            start < 0 || end <= start || end > bytes.Length)
        {
            var utf8 = Encoding.UTF8.GetString(bytes);
            var markerStart = utf8.IndexOf(StartFragMarker, StringComparison.OrdinalIgnoreCase);
            var markerEnd = utf8.IndexOf(EndFragMarker, StringComparison.OrdinalIgnoreCase);
            if (markerStart >= 0 && markerEnd > markerStart)
            {
                markerStart += StartFragMarker.Length;
                return utf8[markerStart..markerEnd];
            }

            // 没有可用的偏移头也没有标记:把 "Key:value\r\n" 头剥掉后整段返回。
            var bodyAt = utf8.IndexOf("<", StringComparison.Ordinal);
            return bodyAt >= 0 ? utf8[bodyAt..] : utf8;
        }

        return Encoding.UTF8.GetString(bytes, start, end - start);
    }

    /// <summary>
    /// 把 CF_DIB 原始字节包上 14 字节 BITMAPFILEHEADER("BM"),得到标准 .bmp 文件内容。
    /// 解码器(含 Avalonia 的 Skia 后端)只认完整文件头,不认裸 DIB。
    /// </summary>
    public static byte[] WrapDibAsBmp(byte[] dib)
    {
        if (dib.Length < 40)
            throw new ArgumentException("DIB 太短,连 BITMAPINFOHEADER 都不够", nameof(dib));

        var headerSize = (int)BinaryPrimitives.ReadUInt32LittleEndian(dib);
        var bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        var compression = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(16));
        var clrUsed = BinaryPrimitives.ReadUInt32LittleEndian(dib.AsSpan(32));

        var paletteEntries = 0;
        if (compression == 0 && bitCount <= 8)
            paletteEntries = (int)(clrUsed != 0 ? clrUsed : (uint)(1 << bitCount));
        else if (compression == 0 && headerSize == 40 && clrUsed != 0)
            paletteEntries = (int)clrUsed;

        var offBits = 14 + headerSize + (paletteEntries * 4);
        if (offBits > 14 + dib.Length)
            offBits = 14;

        var bmp = new byte[14 + dib.Length];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(2), (uint)bmp.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(bmp.AsSpan(10), (uint)offBits);
        Buffer.BlockCopy(dib, 0, bmp, 14, dib.Length);
        return bmp;
    }

    /// <summary>
    /// 把 BGRA32 像素(行主序、自上而下、步长 width*4)打成 32 位 BI_RGB 的 CF_DIB:
    /// 40 字节 BITMAPINFOHEADER + 自下而上排的像素行。alpha 不写进 BI_RGB(规范不认),
    /// 远端按不透明处理即可。
    /// </summary>
    public static byte[] BuildDibFromBgra(ReadOnlySpan<byte> bgra, int width, int height, int stride = 0)
    {
        if (width <= 0 || height <= 0)
            throw new ArgumentOutOfRangeException(nameof(width), "位图尺寸必须为正");
        if (stride <= 0)
            stride = width * 4;
        if (stride < width * 4 || bgra.Length < stride * height)
            throw new ArgumentException("像素缓冲不够", nameof(bgra));

        var rowBytes = width * 4;
        var dib = new byte[40 + rowBytes * height];
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(0), 40);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(4), width);
        BinaryPrimitives.WriteInt32LittleEndian(dib.AsSpan(8), height);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(dib.AsSpan(14), 32);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(16), 0);
        BinaryPrimitives.WriteUInt32LittleEndian(dib.AsSpan(20), (uint)(rowBytes * height));

        for (var y = 0; y < height; y++)
        {
            var src = bgra.Slice((height - 1 - y) * stride, rowBytes);
            var dst = dib.AsSpan(40 + y * rowBytes, rowBytes);
            src.CopyTo(dst);
        }

        // 统一把 alpha 置 0:32 位 BI_RGB 下存在把 alpha 当透明度的老程序,
        // 置 0 反而各家都按不透明画。
        for (var i = 40 + 3; i < dib.Length; i += 4)
            dib[i] = 0;

        return dib;
    }

    /// <summary>从 DIB 头里读出宽、高(高可能为负,表示自上而下)与位深。</summary>
    public static bool TryReadDibInfo(byte[]? dib, out int width, out int height, out int bitCount)
    {
        width = 0;
        height = 0;
        bitCount = 0;
        if (!LooksLikeDib(dib))
            return false;
        width = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(4));
        height = BinaryPrimitives.ReadInt32LittleEndian(dib.AsSpan(8));
        bitCount = BinaryPrimitives.ReadUInt16LittleEndian(dib.AsSpan(14));
        return width > 0 && height != 0 && bitCount > 0;
    }

    private static bool TryReadOffset(byte[] data, string key, out int offset)
    {
        offset = -1;
        // 偏移头就在最前面一小段 ASCII 里,只在那里找,免得把正文里同名串当偏移。
        var headLen = Math.Min(data.Length, 512);
        var head = Encoding.ASCII.GetString(data, 0, headLen);
        var at = head.IndexOf(key, StringComparison.OrdinalIgnoreCase);
        if (at < 0)
            return false;
        at += key.Length;
        while (at < head.Length && (head[at] == ' ' || head[at] == '\t'))
            at++;
        var end = at;
        while (end < head.Length && char.IsAsciiDigit(head[end]))
            end++;
        if (end == at)
            return false;
        return int.TryParse(head.AsSpan(at, end - at), NumberStyles.None, CultureInfo.InvariantCulture, out offset);
    }
}
