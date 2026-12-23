namespace TalosDesk.Rdp;

/// <summary>
/// H.264 纯码流工具:Annex B 切分、访问单元分组、NV12→BGRA 色彩转换。
///
/// 这些逻辑与具体解码后端无关(Windows 是 Media Foundation,别的平台换 VideoToolbox / FFmpeg),
/// 所以留在跨平台 Core 里;壳工程的 MediaFoundationH264 仍保留同名转发,测试和探针不用改。
/// </summary>
internal static class H264Bitstream
{
    /// <summary>
    /// 按 Annex B 起始码把码流切成 NAL 单元。
    ///
    /// 起始码有两种:4 字节的 00 00 00 01 和 3 字节的 00 00 01。
    /// 切出来的每一段都**带着自己的起始码** —— 解码器要靠它识别 NAL 边界。
    ///
    /// 【★ 这里曾经有一个严重的 bug】
    /// 原来的实现只返回 byte[],NAL 头位置靠「硬编码 nal[3]」推断。
    /// 但 3 字节起始码的 NAL 头在 nal[3],4 字节起始码的 NAL 头在 nal[4] ——
    /// 硬编码 [3] 对 4 字节起始码就偏了一位,会把 SPS(类型 7)读成 1,
    /// 于是 SPS 解析失败、真实尺寸拿不到。
    /// 现在返回 <see cref="H264Nal"/>,头位置由切分时一并记下。
    /// </summary>
    public static List<H264Nal> SplitAnnexB(byte[] data)
    {
        var result = new List<H264Nal>();
        var starts = new List<(int Offset, int Length)>();

        for (var i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0)
                continue;

            if (data[i + 2] == 1)
            {
                starts.Add((i, 3));
                i += 2;
            }
            else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1)
            {
                starts.Add((i, 4));
                i += 3;
            }
        }

        for (var k = 0; k < starts.Count; k++)
        {
            var (offset, length) = starts[k];
            var end = k + 1 < starts.Count ? starts[k + 1].Offset : data.Length;
            if (end > offset)
                result.Add(new H264Nal(data[offset..end], length));
        }

        return result;
    }

    /// <summary>
    /// 按 **AUD(NAL type 9)** 把 Annex B 码流切成访问单元区间(偏移 + 长度),
    /// **不拷贝码流**。切分语义与按 AUD 分组的 byte[] 版本完全一致:
    /// 第一个起始码到第一个 AUD 起点为第一段的前导区,之后每个 AUD 起一个新 AU。
    ///
    /// 返回 false 表示码流里没有 AUD,调用方应回退到按 VCL 切分的旧路径。
    /// </summary>
    internal static bool TrySplitAccessUnitsByAudRanges(
        ReadOnlySpan<byte> data, List<(int Offset, int Length)> result)
    {
        result.Clear();

        var auStart = -1;
        var pendingOffset = -1;
        var pendingHeader = -1;
        var seenAud = false;
        var hasAud = false;

        var i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                var startLen = 0;
                if (data[i + 2] == 1)
                    startLen = 3;
                else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                    startLen = 4;

                if (startLen != 0)
                {
                    FlushAudPending(
                        data, i, ref auStart, ref pendingOffset, ref pendingHeader,
                        ref seenAud, ref hasAud, result);
                    pendingOffset = i;
                    pendingHeader = i + startLen;
                    i += startLen;
                    continue;
                }
            }

            i++;
        }

        FlushAudPending(
            data, data.Length, ref auStart, ref pendingOffset, ref pendingHeader,
            ref seenAud, ref hasAud, result);

        if (!hasAud)
        {
            result.Clear();
            return false;
        }

        if (auStart >= 0 && auStart < data.Length)
            result.Add((auStart, data.Length - auStart));

        return result.Count > 0;
    }

    private static void FlushAudPending(
        ReadOnlySpan<byte> data, int end,
        ref int auStart, ref int pendingOffset, ref int pendingHeader,
        ref bool seenAud, ref bool hasAud,
        List<(int Offset, int Length)> result)
    {
        if (pendingOffset < 0)
            return;

        if (auStart < 0)
            auStart = pendingOffset;

        if (pendingHeader < end && (data[pendingHeader] & 0x1F) == 9)
        {
            // 第一个 AUD 之前的前导 NAL 归入第一个 AU;
            // 从第二个 AUD 起,每个 AUD 都是上一个 AU 的终点。
            if (seenAud && pendingOffset > auStart)
            {
                result.Add((auStart, pendingOffset - auStart));
                auStart = pendingOffset;
            }

            seenAud = true;
            hasAud = true;
        }

        pendingOffset = -1;
    }

    /// <summary>
    /// 在 Annex B 码流里找第一个指定类型的 NAL(不拷贝数据)。
    /// </summary>
    internal static bool TryFindNal(
        ReadOnlySpan<byte> data, int type,
        out int start, out int end, out int headerOffset)
    {
        start = 0;
        end = 0;
        headerOffset = 0;

        var pendingOffset = -1;
        var pendingHeader = -1;

        var i = 0;
        while (i + 3 <= data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0)
            {
                var startLen = 0;
                if (data[i + 2] == 1)
                    startLen = 3;
                else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1)
                    startLen = 4;

                if (startLen != 0)
                {
                    if (pendingOffset >= 0 && pendingHeader < i &&
                        (data[pendingHeader] & 0x1F) == type)
                    {
                        start = pendingOffset;
                        end = i;
                        headerOffset = pendingHeader;
                        return true;
                    }

                    pendingOffset = i;
                    pendingHeader = i + startLen;
                    i += startLen;
                    continue;
                }
            }

            i++;
        }

        if (pendingOffset >= 0 && pendingHeader < data.Length &&
            (data[pendingHeader] & 0x1F) == type)
        {
            start = pendingOffset;
            end = data.Length;
            headerOffset = pendingHeader;
            return true;
        }

        return false;
    }

    /// <summary>
    /// 把码流分组为「访问单元」(AU)。
    ///
    /// 【AU 是什么】一个 AU = 参数集(SPS=7 / PPS=8)+ 可选 SEI(6)+ 一个 VCL NAL(1 或 5)。
    /// 解码器的状态机以 AU 为单位推进 —— 一个 sample 装一个 AU。
    ///
    /// 【怎么分】从头扫,把「下一个 VCL NAL 到来之前」的所有 NAL 归为一个 AU。
    /// 结尾如果还剩一堆(比如只有 SEI 没跟上 VCL),也算一个 AU。
    /// </summary>
    public static List<byte[]> SplitAccessUnits(byte[] data)
    {
        var result = new List<byte[]>();
        var current = new List<byte>();

        foreach (var nal in SplitAnnexB(data))
        {
            current.AddRange(nal.Data);

            // 1 = 非 IDR 切片,5 = IDR 切片:这两种是「画面」,一个 AU 到此结束。
            if (nal.Type is 1 or 5)
            {
                result.Add(current.ToArray());
                current.Clear();
            }
        }

        if (current.Count > 0)
            result.Add(current.ToArray());

        return result;
    }

    /// <summary>
    /// 把 NV12(YUV420p)转成 BGRA。
    ///
    /// 【为什么用 BT.709 全范围】MS-RDPEGFX 3.3.8.3.1 明确规定:
    /// AVC 的色彩转换基于 **full-range BT.709**。用 BT.601 或 limited range
    /// 都会让颜色整体偏色 —— 那种「解码了但看着不对」的 bug 最难查。
    ///
    /// 公式(full range,即 Y/U/V 都是 0~255 映射):
    ///   R = Y + 1.5748 * V
    ///   G = Y - 0.1873 * U - 0.4681 * V
    ///   B = Y + 1.8556 * U
    /// 其中 U、V 已经减掉了 128 的中心值。
    ///
    /// 【★★ NV12 的色度是**交错**的】
    /// 布局是 [ Y 平面 w×h ][ U0 V0 U1 V1 … ],
    /// 不是 I420 的 [Y][U 平面][V 平面]。
    /// 按 I420 读会拿到「U、V 交替」的字节,色度彻底串掉 ——
    /// 表现是满屏彩色噪点。判据见 tools/rdp-check/AvcLayout.cs。
    ///
    /// 【性能】四个色度乘积按 2×2 块共享(U/V 本来就是四个像素一份),
    /// 大帧按行并行。每个像素的运算顺序与标量版完全一致(double 结合顺序不动),
    /// 输出位精确 —— 由 YuvConversionTests 对着标量参考实现逐字节钉住。
    /// </summary>
    public static byte[] Yuv420ToBgra(byte[] nv12, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        if (nv12.Length < width * height * 3 / 2)
            return bgra;

        var uvOffset = width * height;
        var chromaWidth = width / 2;

        void ConvertRow(int y)
        {
            var row = y * width;
            // NV12 里一行色度是 chromaWidth 对(U,V 成对)。
            var chromaRow = uvOffset + (y / 2) * chromaWidth * 2;

            var x = 0;
            for (; x + 1 < width; x += 2)
            {
                // x 是偶数,(x/2)*2 == x:一对 U/V 供本行相邻两个像素。
                var chroma = chromaRow + x;
                double u = nv12[chroma] - 128;
                double v = nv12[chroma + 1] - 128;

                // 色度乘积提升到块级:四个像素只算一遍。
                var rAdd = 1.5748 * v;
                var gSubU = 0.1873 * u;
                var gSubV = 0.4681 * v;
                var bAdd = 1.8556 * u;

                var i = (row + x) * 4;
                for (var k = 0; k < 2; k++)
                {
                    var yy = nv12[row + x + k];
                    // G 保持 (yy - 0.1873u) - 0.4681v 的结合顺序,位精确的前提。
                    bgra[i] = (byte)Math.Clamp(yy + bAdd, 0, 255);
                    bgra[i + 1] = (byte)Math.Clamp((yy - gSubU) - gSubV, 0, 255);
                    bgra[i + 2] = (byte)Math.Clamp(yy + rAdd, 0, 255);
                    // XRGB_8888 的第 4 字节「不用」,但上屏时按 alpha 合成,
                    // 必须是 0xFF 才不透出底色。
                    bgra[i + 3] = 0xFF;
                    i += 4;
                }
            }

            // 奇数宽的最后一列:色度索引与标量版 (x/2)*2 一致。
            if (x < width)
            {
                var yy = nv12[row + x];
                var chroma = chromaRow + (x / 2) * 2;
                var u = nv12[chroma] - 128;
                var v = nv12[chroma + 1] - 128;
                var i = (row + x) * 4;
                bgra[i] = (byte)Math.Clamp(yy + 1.8556 * u, 0, 255);
                bgra[i + 1] = (byte)Math.Clamp(yy - 0.1873 * u - 0.4681 * v, 0, 255);
                bgra[i + 2] = (byte)Math.Clamp(yy + 1.5748 * v, 0, 255);
                bgra[i + 3] = 0xFF;
            }
        }

        // 小帧并行收益不抵调度开销;256×256 以上才按行拆。
        if (width * height >= 65536)
            Parallel.For(0, height, ConvertRow);
        else
            for (var y = 0; y < height; y++)
                ConvertRow(y);

        return bgra;
    }
}

/// <summary>
/// 一个 H.264 NAL 单元。
///
/// 【为什么要专门一个类型】因为 NAL 头的位置**不固定**:
/// 3 字节起始码(00 00 01)后面第 4 个字节才是 NAL 头;
/// 4 字节起始码(00 00 00 01)后面第 5 个字节才是。
/// 之前靠硬编码 nal[3] 去读类型,对 4 字节起始码就整体错位一位。
/// </summary>
/// <param name="Data">含起始码的完整 NAL 字节。</param>
/// <param name="HeaderOffset">NAL 头在 <paramref name="Data"/> 里的偏移。</param>
internal readonly record struct H264Nal(byte[] Data, int HeaderOffset)
{
    /// <summary>NAL 头的类型(低 5 位)。7=SPS,8=PPS,5=IDR,1=非 IDR 切片,6=SEI。</summary>
    public int Type => Data.Length > HeaderOffset ? Data[HeaderOffset] & 0x1F : 0;
}
