using System.Buffers.Binary;
using TalosDesk.Platform;

namespace TalosDesk.Rdp;

/// <summary>
/// AVC420(MS-RDPEGFX 2.2.4.4)解码。
///
/// 【为什么要做这个】规范 2.2.3.6 规定:10.3 档的能力集如果**不**置
/// RDPGFX_CAPS_FLAG_AVC_DISABLED(0x20),客户端就 MUST capable of processing
/// H.264 in YUV444 mode。也就是说,不置这一位等于向服务端承诺「我会解 H.264」。
/// 我们原来报 flags=0 —— 承诺了,但 RdpGfxRenderer 里 AVC 只计数跳过,压根没有解码。
///
/// 【H.264 是流畅度的正解】CA_PROGRESSIVE(RemoteFX 渐进)实测只有 9~11 fps,
/// 因为服务端要为每一轮量化精化反复重传同一块。H.264 是帧间编码,
/// 一帧只传变化部分,同机实测能到 30fps 以上 —— 这才是同类远控那种手感的基础。
///
/// 【为什么用 Media Foundation】Windows 自带的 H.264 解码器,走的是硬件加速
/// (有独显/核显的机器上是 GPU 解码),不引入任何第三方依赖,也不必自己实现
/// 一整套 H.264 预测/变换/补偿 —— 那几百行代码写出来还必然是慢的。
///
/// 【线格式】RFX_AVC420_BITMAP_STREAM = avc420MetaData + avc420EncodedBitstream。
/// 元数据部分规范说「纯信息、客户端 SHOULD NOT 使用」,所以我们只按它
/// 划出的长度把码流切出来,内容不解析。
/// </summary>
internal static class RdpAvcDecoder
{
    /// <summary>
    /// 解一块 AVC420。
    ///
    /// 【尺寸关系,这是最容易搞错的地方】
    /// 规范 2.2.4.4 明确写着:H.264 码流的宽高 MUST 按 16 对齐,
    /// 并且 MUST 被 avc420MetaData.regionRects 指定的区域掩码裁剪。
    /// 也就是说:
    ///   · 码流里的画面是「对齐尺寸」(比如 640×368)
    ///   · regionRects 描述的是哪些宏块属于真实画面(比如只到 640×360)
    ///   · destRect 给出的是这块画面的位置
    /// 所以要按对齐尺寸解码,再按 regionRects 裁剪,最后贴到 destRect。
    ///
    /// 【返回的像素】bgra 是每像素 4 字节的 B,G,R,X,X 固定 0xFF。
    /// </summary>
    /// <param name="data">bitmapData 的全部字节(元数据 + 码流)。</param>
    /// <param name="destWidth">destRect 推出来的宽。</param>
    /// <param name="destHeight">destRect 推出来的高。</param>
    /// <param name="bgra">解出的像素(宽高 = 真实画幅)。</param>
    public static bool TryDecode(
        ReadOnlySpan<byte> data, int destWidth, int destHeight, out byte[] bgra)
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

        // ---- 切元数据和码流 ----
        //
        // 元数据部分:numRegionRects(4) + regionRects(8 字节一个) +
        // quantQualityVals(2 字节一个,数量与 regionRects 相同)。
        if (data.Length < 4)
        {
            LastStop = "元数据太短";
            return false;
        }

        var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(data);
        // 每个 regionRects 是 RECT16(8 字节),每个 quantQualityVals 是 2 字节。
        // 算术上要防溢出:numRegions 是服务端给的,不可信。
        var metaLen = 4L + (long)numRegions * 10;
        if (numRegions > 0x10000 || metaLen > data.Length)
        {
            LastStop = $"元数据长度不合理 numRegions={numRegions}";
            return false;
        }

        var stream = data[(int)metaLen..];
        if (stream.Length == 0)
        {
            LastStop = "码流为空";
            return false;
        }

        // ---- 读 regionRects(区域掩码)----
        //
        // 【为什么必须读】规范 2.2.4.4:码流「MUST 被 regionRects 指定的
        // 区域掩码裁剪」。regionRects 里的每个矩形是「这块画面的哪部分变了」,
        // 坐标空间和 destRect 一样。
        //
        // 【不按掩码裁会怎样】以前我们把整个对齐尺寸的画面当成一块贴到 destRect,
        // 于是:
        //   · 区域之间的「空隙」被旧内容盖住 —— 画面上出现不该有的方块;
        //   · 贴的位置错了 —— 区域矩形的左上角不在 (0,0),
        //     但我们从帧的原点 (0,0) 拷 —— 于是显示的是「左上角那一块的像素」,
        //     出现在右下角该更新的位置上。
        // 参考实现 IronRDP 也踩过这个坑(它的 issue #2042),修法就是按 regionRects
        // 逐个矩形贴,每个矩形「源=目标」(同一坐标)。
        var regions = ParseRegions(data, numRegions);

        // ---- 定尺寸 ----
        //
        // 优先用 SPS 里的真实尺寸:它才是「对齐前」的画幅。
        // 服务端给的 destRect 是包围盒,不一定等于真实画幅。
        var annexB = stream.ToArray();
        var realW = 0;
        var realH = 0;
        if (!H264Sps.TryParse(annexB, out realW, out realH) || realW <= 0 || realH <= 0)
        {
            // 解析不出 SPS 就退回 destRect 对齐后的尺寸 ——
            // 至少比什么都不做要好,而且尺寸对不对一眼能从画面上看出来。
            realW = destWidth;
            realH = destHeight;
        }

        var alignedW = (realW + 15) & ~15;
        var alignedH = (realH + 15) & ~15;

        try
        {
            var decoder = PlatformServices.H264;
            if (decoder is null)
            {
                LastStop = "未注册 H.264 解码实现";
                return false;
            }

            if (!decoder.TryDecodeAnnexB(
                    annexB, alignedW, alignedH, out var nv12, out var note))
            {
                LastStop = note;
                return false;
            }

            // NV12 -> BGRA(BT.709 全范围,规范 3.3.8.3.1)
            var bgraAligned = H264Bitstream.Yuv420ToBgra(nv12, alignedW, alignedH);

            // 裁到真实尺寸(去掉 16 对齐带来的边)。
            bgra = Crop(bgraAligned, alignedW, alignedH, realW, realH);
            LastWidth = realW;
            LastHeight = realH;
            LastRegions = regions;
            return true;
        }
        catch (Exception ex)
        {
            LastStop = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 从元数据里读出 regionRects(区域掩码)。
    ///
    /// 布局(规范 2.2.4.4.1):
    ///   numRegionRects(4) | regionRects(numRegionRects × RECT16) |
    ///   quantQualityVals(numRegionRects × 2)
    /// RECT16 是 left(2) top(2) right(2) bottom(2),**右/下边界是排他的**(不含)。
    ///
    /// 【和 destRect 的关系】regionRects 的坐标空间和 destRect 一样 ——
    /// 都是 surface 上的绝对坐标。destRect 是这些矩形的**包围盒**,
    /// 而每个 region 矩形的像素来自解码帧里**同一个坐标**的位置(源=目标)。
    /// </summary>
    private static List<GfxRect> ParseRegions(ReadOnlySpan<byte> data, uint numRegions)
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

            // 右/下是排他的,尺寸 = right-left。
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

    /// <summary>
    /// 最近一次解出来的区域掩码(regionRects)。
    ///
    /// 【为什么暴露出来】贴图的时候必须按区域逐个贴 ——
    /// 每个矩形的像素来自解码帧里**同一个坐标**的位置(源=目标),
    /// 而不是从帧的原点(0,0)拷。详见 <see cref="TryDecode"/> 的说明。
    /// </summary>
    public static IReadOnlyList<GfxRect> LastRegions { get; private set; } = [];

    /// <summary>
    /// 从对齐尺寸的像素里裁出实际宽高,并把 X 字节填成 0xFF。
    ///
    /// XRGB_8888 的第 4 字节「不用」(MUST be ignored)—— 照抄解码器给的值
    /// 会是全 0,上屏时透过 alpha 合成露出底色(黑),表现为「一块黑」。
    /// 这个坑和 SOLID_FILL 的 fillPixel 是同一个(见 RdpGfxSurface.Fill)。
    /// </summary>
    private static byte[] Crop(byte[] src, int srcW, int srcH, int width, int height)
    {
        var dst = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            var srcRow = y * srcW * 4;
            var dstRow = y * width * 4;
            for (var x = 0; x < width; x++)
            {
                var s = srcRow + x * 4;
                var d = dstRow + x * 4;
                dst[d] = src[s];
                dst[d + 1] = src[s + 1];
                dst[d + 2] = src[s + 2];
                dst[d + 3] = 0xFF;
            }
        }

        return dst;
    }
}
