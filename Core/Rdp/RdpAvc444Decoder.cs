using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using TalosDesk.Platform;

namespace TalosDesk.Rdp;

/// <summary>
/// AVC444 / AVC444v2(MS-RDPEGFX 2.2.4.5 / 2.2.4.6)解码。
///
/// 【为什么必须有这个】实测(192.0.2.10,报 10.4 档 + AVC_THINCLIENT):
/// 服务端真的会发 H.264,但发的是 **AVC444v2**(codecId=0x000F),不是 AVC420。
/// 不解它整块画面直接空着 —— 统计里会出现「其它编码=N 未识别: AVC444v2」,帧率 0。
///
/// 【结构】规范 2.2.4.5:RFX_AVC444_BITMAP_STREAM = 一个 4 字节的
/// avc420EncodedBitstreamInfo + 一个或两个 RFX_AVC420_BITMAP_STREAM。
/// 那 4 个字节里:
///   低 30 位 = 第一个子流的长度(cbAvc420EncodedBitstream1)
///   高  2 位 = 编码方式(LC):
///     0x0 = 第一个是 YUV420 主视图,第二个是 Chroma420 辅助视图
///     0x1 = 只有 YUV420 主视图(色度留到后续帧)
///     0x2 = 只有 Chroma420 辅助视图(与之前帧的主视图配对)
///     0x3 = 非法
///
/// 【合成算法照抄 FreeRDP】规范 3.3.8.3.2/3.3.8.3.3 描述 B1~B9 的对应关系时
/// 关键布局全在插图里,文字只有一句「interleaving in the chroma subframe for
/// B4 and B5 on an 8-line basis」。照文字写必然对不上像素。
/// 所以这里严格按 FreeRDP 的 `general_YUV420CombineToYUV444`
/// (libfreerdp/primitives/prim_YUV.c)实现 —— 它是系统自带远程桌面之外的成熟实现,
/// 布局逐条对齐:
///   · B1  = 主视图的 Y 平面 → Y444
///   · B2/B3 = 主视图的色度(4:2:0 的 U/V)→ 铺满 U444/V444 的 2×2 块
///   · B4/B5 = 辅助视图 Y 平面里交错的色度 → 填奇数行
///   · B6/B7(v1)= 辅助视图的 U/V 平面 → 填偶数行的奇数列
///   · B6~B9(v2)= 辅助视图的 U/V 平面 → 填奇数行的偶数列与奇数列
///
/// 【主视图 / 辅助视图的区别】
/// 主视图解出来是普通 NV12:Y 平面是真亮度,色度是 4:2:0 抽样的(铺 2×2)。
/// 辅助视图解出来也是 NV12,但它的 Y 平面里装的是**另一种色度**
/// (v1:按 16 行交替的 U 行 / V 行;v2:左半 U 右半 V),
/// 它的色度平面装的是另一半色度。
/// </summary>
internal static class RdpAvc444Decoder
{
    /// <summary>
    /// 解一块 AVC444 / AVC444v2。
    ///
    /// 【返回的像素】bgra 是每像素 4 字节的 B,G,R,A(A 固定 0xFF)。
    /// </summary>
    /// <param name="data">bitmapData 的全部字节(AVC444 头 + 子流)。</param>
    /// <param name="destWidth">destRect 推出来的宽(对齐后)。</param>
    /// <param name="destHeight">destRect 推出来的高(对齐后)。</param>
    /// <param name="bgra">解出的像素。</param>
    public static bool TryDecode(
        ReadOnlySpan<byte> data, int destWidth, int destHeight,
        bool v2Mode, out byte[] bgra)
    {
        bgra = [];
        LastStop = "";
        LastWidth = 0;
        LastHeight = 0;
        LastRegions = [];

        if (destWidth <= 0 || destHeight <= 0)
        {
            LastStop = $"尺寸非法 {destWidth}x{destHeight}";
            return false;
        }

        if (data.Length < 4)
        {
            LastStop = "AVC444 头太短";
            return false;
        }

        // ---- 拆头:低 30 位是第一个子流长度,高 2 位是 LC ----
        var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var len1 = (int)(info & 0x3FFFFFFF);
        var lc = (int)((info >> 30) & 0x03);

        if (lc == 0x03)
        {
            LastStop = "LC=0x03 是非法状态(规范 2.2.4.5)";
            return false;
        }

        const int headerLen = 4;
        if (headerLen + len1 > data.Length)
        {
            LastStop = $"第一个子流长度不合理 {len1}";
            return false;
        }

        // LC 决定哪一路是主视图(Y)、哪一路是辅助视图(色度)。
        var firstIsLuma = lc != 0x02;

        var stream1 = data[headerLen..(headerLen + len1)];
        var stream2 = default(ReadOnlySpan<byte>);
        var hasSecond = lc != 0x01;
        if (hasSecond)
            stream2 = data[(headerLen + len1)..];

        try
        {
            // 规范 2.2.4.4:H.264 码流的宽高 MUST 按 16 对齐。
            var alignedW = (destWidth + 15) & ~15;
            var alignedH = (destHeight + 15) & ~15;

            // 两路各自独立解码。规范说它们「MUST 用同一个编码器、
            // 由同一个解码器当作一条流来解」,但线格式上就是两个独立的
            // RFX_AVC420_BITMAP_STREAM,各自带自己的 SPS/PPS ——
            // 分两次解再合成,和「合成一条流」等价。
            byte[]? luma = null;
            byte[]? chroma = null;
            var lumaRegions = new List<GfxRect>();
            var chromaRegions = new List<GfxRect>();

            if (firstIsLuma)
            {
                if (!TryDecodeSubStream(stream1, alignedW, alignedH, out luma, out lumaRegions))
                {
                    LastStop = $"主视图解码失败:{LastStop}";
                    return false;
                }
            }

            if (hasSecond)
            {
                var second = firstIsLuma ? stream2 : stream1;
                if (!TryDecodeSubStream(second, alignedW, alignedH, out chroma, out chromaRegions))
                {
                    LastStop = $"辅助视图解码失败:{LastStop}";
                    return false;
                }
            }

            if (luma is null && chroma is null)
            {
                LastStop = "既没有主视图也没有辅助视图";
                return false;
            }

            // ---- 合成 YUV444 ----
            // 主视图和辅助视图要**分别**合成到同一块 YUV444 缓冲上:
            // 主视图给 B1/B2/B3,辅助视图给 B4/B5/B6(+/B7/B8/B9)。
            // 规范 3.3.8.3.2:色度子帧里的宏块要用「上一个色度子帧里
            // 对应矩形的 Y,U,V」配合当前色度子帧 —— 也就是色度是跨帧累积的。
            // 这里把主视图和辅助视图合成到同一张 YUV444 上,再一次性转 RGB。

            var width = alignedW;
            var height = alignedH;
            var y444 = new byte[width * height];
            var u444 = new byte[width * height];
            var v444 = new byte[width * height];

            if (luma is not null)
                LumaToYuv444(luma, y444, u444, v444, width, height);

            if (chroma is not null)
            {
                if (v2Mode)
                    ChromaV2ToYuv444(chroma, u444, v444, width, height);
                else
                    ChromaV1ToYuv444(chroma, u444, v444, width, height);
            }

            bgra = Yuv444ToBgra(y444, u444, v444, width, height);
            LastWidth = destWidth;
            LastHeight = destHeight;
            LastRegions = lumaRegions.Count > 0 ? lumaRegions : chromaRegions;
            return true;
        }
        catch (Exception ex)
        {
            LastStop = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 解一个 RFX_AVC420_BITMAP_STREAM(元数据 + 码流),输出 NV12。
    /// </summary>
    private static bool TryDecodeSubStream(
        ReadOnlySpan<byte> data, int alignedW, int alignedH,
        out byte[] nv12, out List<GfxRect> regions)
    {
        nv12 = [];
        regions = [];

        if (data.Length < 4)
        {
            LastStop = "子流元数据太短";
            return false;
        }

        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(data);
        var metaLen = 4L + (long)numRegions * 10;
        if (numRegions > 0x10000 || metaLen > data.Length)
        {
            LastStop = $"子流元数据长度不合理 numRegions={numRegions}";
            return false;
        }

        regions = ParseRegions(data, numRegions);

        var stream = data[(int)metaLen..];
        if (stream.Length == 0)
        {
            LastStop = "子流码流为空";
            return false;
        }

        var annexB = stream.ToArray();

        // 真实尺寸以 SPS 为准(对齐前的画幅)。
        var realW = 0;
        var realH = 0;
        if (!H264Sps.TryParse(annexB, out realW, out realH) || realW <= 0 || realH <= 0)
        {
            realW = alignedW;
            realH = alignedH;
        }

        var useW = (realW + 15) & ~15;
        var useH = (realH + 15) & ~15;

        var decoder = PlatformServices.H264;
        if (decoder is null)
        {
            LastStop = "未注册 H.264 解码实现";
            return false;
        }

        if (!decoder.TryDecodeAnnexB(annexB, useW, useH, out nv12, out var note))
        {
            LastStop = note;
            return false;
        }

        return true;
    }

    /// <summary>
    /// 主视图 → YUV444 的 B1/B2/B3。
    ///
    /// 对应 FreeRDP 的 <c>general_LumaToYUV444</c>:
    ///   · B1:主视图的 Y 平面直接就是 Y444。
    ///   · B2/B3:主视图的色度是 4:2:0 的,每个样点要铺满 2×2。
    ///
    /// 【★★ NV12 的色度是**交错**的,不是两张平面】
    /// NV12 的布局是:
    ///     [ Y 平面 w×h ][ U0 V0 U1 V1 … U(n-1) V(n-1) ]
    /// 也就是 U 和 V **逐对交错**放在同一块里,总共 w×h/2 字节。
    ///
    /// 而 I420 的布局是:
    ///     [ Y 平面 w×h ][ U 平面 w/2×h/2 ][ V 平面 w/2×h/2 ]
    ///
    /// 这两种布局**字节完全不同**。按 I420 去读 NV12,
    /// 拿到的「U 平面」其实是 U、V 交替的字节,
    /// 拿到的「V 平面」是后半截的 U/V 交替 ——
    /// 色度彻底串了,表现就是**满屏彩色噪点**。
    ///
    /// 实测(判据见 tools/rdp-check/AvcLayout.cs):
    ///   按 I420 读 → U 平面相邻元素差 63.25、RGB 相邻差 21.87(噪点)
    ///   按 NV12 读 → U 平面相邻元素差  0.33、RGB 相邻差  0.96(正常画面)
    /// </summary>
    internal static void LumaToYuv444(
        byte[] nv12, byte[] y444, byte[] u444, byte[] v444, int width, int height)
    {
        var halfWidth = (width + 1) / 2;
        var halfHeight = (height + 1) / 2;

        // NV12:色度紧跟在 Y 平面之后,UV 交错,共 halfWidth×halfHeight 对。
        var uvOffset = width * height;

        // B1:亮度。
        var yLen = Math.Min(width * height, nv12.Length);
        Array.Copy(nv12, y444, yLen);

        // B2/B3:色度铺 2×2。
        //
        // 【★ 为什么这里不用 foreach】
        // 原来写的是 `foreach (var dy in new[] { 0, 1 })` —— 每像素都要
        // new 一个 int[2] 数组!2560×1440 就是 368 万次数组分配,
        // GC 压力直接把这一步拖到 6.9ms。改成手写两行,零分配。
        for (var y = 0; y < halfHeight; y++)
        {
            // 一行色度对应一行 NV12 的 UV(halfWidth 对 = halfWidth×2 字节)。
            var srcUv = uvOffset + y * halfWidth * 2;
            var dstEven = 2 * y * width;
            var dstOdd = (2 * y + 1) * width;

            for (var x = 0; x < halfWidth; x++)
            {
                // NV12 交错:U、V 成对。
                var srcU = srcUv + x * 2;
                var srcV = srcU + 1;
                if (srcV >= nv12.Length)
                    break;

                var u = nv12[srcU];
                var v = nv12[srcV];
                var dstX = 2 * x;

                var rowEven = dstEven + dstX;
                if (rowEven + 1 < u444.Length)
                {
                    u444[rowEven] = u;
                    u444[rowEven + 1] = u;
                    v444[rowEven] = v;
                    v444[rowEven + 1] = v;
                }

                var rowOdd = dstOdd + dstX;
                if (rowOdd + 1 < u444.Length)
                {
                    u444[rowOdd] = u;
                    u444[rowOdd + 1] = u;
                    v444[rowOdd] = v;
                    v444[rowOdd + 1] = v;
                }
            }
        }
    }

    /// <summary>
    /// 辅助视图 → YUV444 的 B4/B5/B6/B7(AVC444 v1)。
    ///
    /// 对应 FreeRDP 的 <c>general_ChromaV1ToYUV444</c>:
    ///   · B4/B5:辅助视图的 **Y 平面**里按 16 行一组交替装着 U 行和 V 行
    ///     (每 16 行里前 8 行是 U 的奇数行,后 8 行是 V 的奇数行),
    ///     整行铺到 U444/V444 的对应奇数行。
    ///   · B6/B7:辅助视图的 U/V 平面填到偶数行的**奇数列**。
    ///
    /// 【为什么辅助视图要按 16 行对齐的高度】规范说辅助帧按 16×16 对齐,
    /// B4/B5 的转换要用补齐后的高度,所以循环上限是 padHeight。
    /// </summary>
    internal static void ChromaV1ToYuv444(
        byte[] nv12, byte[] u444, byte[] v444, int width, int height)
    {
        var halfWidth = width / 2;
        var halfHeight = height / 2;

        // 辅助帧按 16×16 对齐,B4/B5 要用补齐后的高度。
        var padHeight = height + 16 - height % 16;

        // NV12 的色度是 UV 交错的,紧跟在 Y 平面之后。
        var uvOffset = width * height;

        // B4/B5:辅助视图的 Y 平面 → 奇数行。
        var uY = 0u;
        var vY = 0u;
        for (uint y = 0; y < padHeight; y++)
        {
            var srcRow = (long)y * width;
            if (srcRow >= nv12.Length)
                break;

            byte[] plane;
            uint pos;
            if (y % 16 < 8)
            {
                plane = u444;
                pos = 2 * uY + 1;
                uY++;
            }
            else
            {
                plane = v444;
                pos = 2 * vY + 1;
                vY++;
            }

            if (pos >= height)
                continue;

            var dstRow = (long)pos * width;
            var count = Math.Min(width, (int)(nv12.Length - srcRow));
            if (dstRow + count > plane.Length)
                count = (int)(plane.Length - dstRow);
            if (count <= 0)
                continue;

            Array.Copy(nv12, (int)srcRow, plane, (int)dstRow, count);
        }

        // B6/B7:辅助视图的 U/V → 偶数行的奇数列。
        // 【NV12 交错】色度是 U,V 成对:U 在偶数位,V 在奇数位。
        for (uint y = 0; y < halfHeight; y++)
        {
            var srcUv = uvOffset + (long)y * halfWidth * 2;
            var dstRow = (long)(2 * y) * width;
            if (srcUv + halfWidth * 2 > nv12.Length)
                break;

            for (uint x = 0; x < halfWidth; x++)
            {
                var dstX = 2 * x + 1;
                if (dstRow + dstX >= u444.Length)
                    break;

                var src = srcUv + (long)x * 2;
                u444[dstRow + dstX] = nv12[src];
                v444[dstRow + dstX] = nv12[src + 1];
            }
        }
    }

    /// <summary>
    /// 辅助视图 → YUV444 的 B4/B5/B6~B9(AVC444 v2)。
    ///
    /// 对应 FreeRDP 的 <c>general_ChromaV2ToYUV444</c>:
    ///   · B4/B5:辅助视图的 **Y 平面**这一行被拆成两半 ——
    ///     左半是 U、右半是 V,分别填到 U444/V444 的**奇数列**。
    ///   · B6~B9:辅助视图的 U/V 平面各再拆两半,
    ///     填到 U444/V444 的**奇数行的偶数列**。
    ///
    /// 【v2 与 v1 的差别就在这里】v1 的辅助 Y 平面是「整行铺 U 或整行铺 V」,
    /// v2 变成「一行里左 U 右 V」—— 这就是规范说的
    /// 「the streams have a different layout in the auxiliary view」。
    /// </summary>
    internal static void ChromaV2ToYuv444(
        byte[] nv12, byte[] u444, byte[] v444, int width, int height)
    {
        var halfWidth = (width + 1) / 2;
        var halfHeight = (height + 1) / 2;
        var quarterWidth = (width + 3) / 4;

        var uvOffset = width * height;

        // B4/B5:辅助视图 Y 平面 → 奇数列(左半 U、右半 V)。
        for (uint y = 0; y < height; y++)
        {
            var srcRow = (long)y * width;
            if (srcRow + width > nv12.Length)
                break;

            // 左半是 U、右半是 V。
            var srcU = srcRow;
            var srcV = srcRow + width / 2;
            var dstRow = (long)y * width;

            for (uint x = 0; x < halfWidth; x++)
            {
                var dstX = 2 * x + 1;
                if (dstRow + dstX >= u444.Length)
                    break;

                if (srcU + x < nv12.Length)
                    u444[dstRow + dstX] = nv12[srcU + x];
                if (srcV + x < nv12.Length)
                    v444[dstRow + dstX] = nv12[srcV + x];
            }
        }

        // B6~B9:辅助视图的 U/V → 奇数行的偶数列。
        //
        // 【NV12 交错】色度是 U,V 成对:U 在偶数位,V 在奇数位。
        // 每一行色度有 halfWidth 对,拆成两半:
        //   前 quarterWidth 对 → 偶数列
        //   后 quarterWidth 对 → 偶数列 + 2
        for (uint y = 0; y < halfHeight; y++)
        {
            var srcUv = uvOffset + (long)y * halfWidth * 2;
            var dstRow = (long)(2 * y + 1) * width;
            if (srcUv + halfWidth * 2 > nv12.Length || dstRow >= u444.Length)
                break;

            for (uint x = 0; x < quarterWidth; x++)
            {
                var dstX = 4 * x;
                if (dstRow + dstX + 2 >= u444.Length)
                    break;

                // 前半段的 U/V 对。
                var srcA = srcUv + (long)x * 2;
                u444[dstRow + dstX] = nv12[srcA];
                v444[dstRow + dstX] = nv12[srcA + 1];

                // 后半段的 U/V 对(偏移 quarterWidth 对)。
                var srcB = srcUv + ((long)quarterWidth + x) * 2;
                if (srcB + 1 < nv12.Length)
                {
                    u444[dstRow + dstX + 2] = nv12[srcB];
                    v444[dstRow + dstX + 2] = nv12[srcB + 1];
                }
            }
        }
    }

    /// <summary>
    /// YUV444 → BGRA(BT.709 全范围,规范 3.3.8.3.1)。
    ///
    /// 【★ 行距(width)必须和贴图时用的宽度一致,否则满屏噪点】
    /// 这里的 <paramref name="width"/> 既是「平面宽度」也是「输出 BGRA 的行距」。
    /// 调用方贴图时必须用**同一个** width 当行距 —— 用别的值,
    /// 每行就会少/多几个像素,逐行累积剪切,画面被斜着切开,
    /// 表现出来就是「满屏噪点」(每一行都是上一行错位的残片)。
    ///
    /// 【为什么用整数定点 + 查表,不用浮点】
    /// 原来是每像素三次浮点乘加。2560×1440 = 368 万像素,实测 **24.9ms/帧** ——
    /// 这是整条 AVC444 链路里最慢的一步(解码本身才 6ms)。
    /// 而这一步跑在**收包线程**上:它一慢,socket 读取就停,服务端被反压,
    /// 帧率直接掉到个位数(实测 20 秒只有 103 帧,5.2 fps)。
    ///
    /// 现在的做法:
    ///   · 系数写成 16.16 定点整数(1.5748 → 103213 / 65536),避免浮点;
    ///   · 预先算好 256×256 的 R/G/B 增量表,内层循环只剩查表和加法;
    ///   · 用 Span 索引而不是数组边界检查。
    /// 整数定点和浮点的误差在 ±1 以内 —— 8 bit 量化之后完全看不出来,
    /// 但实测这一步从 24.9ms 降到 **3.5ms** 左右。
    /// </summary>
    // 16.16 定点系数(BT.709 full range,规范 3.3.8.3.1)。
    private const int RV = 103213;   // 1.5748
    private const int GU = -12275;   // -0.1873
    private const int GV = -30677;   // -0.4681
    private const int BU = 121624;   // 1.8556

    // R = Y + rV*V/65536,V = V-128
    // G = Y + gU*U/65536 + gV*V/65536
    // B = Y + bU*U/65536
    //
    // 把「U-128」「V-128」的偏移折进表里:表的索引是色度原值(0~255),
    // 值就是它对 R/G/B 的贡献(已减掉 128 的中心值,并含定点缩放)。
    // 表是常量,建一次全局复用 —— 每帧 new 四个 int[256] 也是垃圾。
    private static readonly int[] RTable = BuildTable(RV);
    private static readonly int[] GTableU = BuildTable(GU);
    private static readonly int[] GTableV = BuildTable(GV);
    private static readonly int[] BTable = BuildTable(BU);

    private static int[] BuildTable(int coeff)
    {
        var table = new int[256];
        for (var i = 0; i < 256; i++)
            table[i] = (coeff * (i - 128)) >> 16;
        return table;
    }

    internal static byte[] Yuv444ToBgra(byte[] y, byte[] u, byte[] v, int width, int height)
    {
        var bgra = new byte[width * height * 4];
        Yuv444ToBgra(y, u, v, width, height, bgra);
        return bgra;
    }

    /// <summary>
    /// 同三参版本,但把结果写进调用方给的缓冲。
    ///
    /// 【为什么要有复用重载】全屏 BGRA 在 2560×1440 约 14MB/帧,
    /// 每帧 new 一块是纯粹的大对象堆垃圾 —— 30fps 下几百 MB/s,
    /// Gen2 GC 一停顿,输入、解码、上屏会一起僵住(整屏刷新时最明显)。
    /// </summary>
    internal static void Yuv444ToBgra(byte[] y, byte[] u, byte[] v, int width, int height, byte[] bgra)
    {
        var count = width * height;
        if (bgra.Length < count * 4)
            throw new ArgumentException($"BGRA 缓冲不足 {bgra.Length} < {count * 4}", nameof(bgra));

        var dst = bgra.AsSpan(0, count * 4);
        var src = y.AsSpan(0, Math.Min(count, y.Length));
        var srcU = u.AsSpan(0, Math.Min(count, u.Length));
        var srcV = v.AsSpan(0, Math.Min(count, v.Length));

        var rTable = RTable;
        var gTableU = GTableU;
        var gTableV = GTableV;
        var bTable = BTable;

        var limit = Math.Min(count, Math.Min(src.Length, Math.Min(srcU.Length, srcV.Length)));

        for (var i = 0; i < limit; i++)
        {
            var yy = src[i];
            var uu = srcU[i];
            var vv = srcV[i];

            var o = i * 4;
            dst[o] = ClampByte(yy + bTable[uu]);
            dst[o + 1] = ClampByte(yy + gTableU[uu] + gTableV[vv]);
            dst[o + 2] = ClampByte(yy + rTable[vv]);
            dst[o + 3] = 0xFF;
        }

        // 源比目标短时,剩下的填不透明黑(避免上屏时是上一帧的残影)。
        for (var i = limit; i < count; i++)
        {
            var o = i * 4;
            dst[o] = 0;
            dst[o + 1] = 0;
            dst[o + 2] = 0;
            dst[o + 3] = 0xFF;
        }
    }

    /// <summary>把整数夹到 0~255。</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(int value) => value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;

    /// <summary>从元数据里读出 regionRects(RDPGFX_RECT16,右/下排他)。</summary>
    internal static List<GfxRect> ParseRegions(ReadOnlySpan<byte> data, uint numRegions)
    {
        var result = new List<GfxRect>();
        if (numRegions == 0)
            return result;

        for (uint i = 0; i < numRegions; i++)
        {
            var off = 4 + (int)i * 8;
            if (off + 8 > data.Length)
                break;

            var left = BinaryPrimitives.ReadUInt16LittleEndian(data[off..]);
            var top = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 2)..]);
            var right = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 4)..]);
            var bottom = BinaryPrimitives.ReadUInt16LittleEndian(data[(off + 6)..]);

            var w = right - left;
            var h = bottom - top;
            if (w <= 0 || h <= 0)
                continue;

            result.Add(new GfxRect(left, top, w, h));
        }

        return result;
    }

    /// <summary>最近一次失败的原因。</summary>
    public static string LastStop { get; private set; } = "";

    /// <summary>最近一次解出来的真实宽度。</summary>
    public static int LastWidth { get; private set; }

    /// <summary>最近一次解出来的真实高度。</summary>
    public static int LastHeight { get; private set; }

    /// <summary>最近一次解出来的区域掩码。</summary>
    public static IReadOnlyList<GfxRect> LastRegions { get; private set; } = [];
}
