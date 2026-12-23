namespace TalosDesk.Rdp;

/// <summary>
/// 解析 H.264 的 SPS(序列参数集),拿到真实画面宽高。
///
/// 【为什么需要它】MS-RDPEGFX 2.2.4.4 规定 AVC420 的码流宽高必须按 16 对齐。
/// 服务端给的 destRect 是「对齐后」的外接框,而 regionRects 掩码描述的是
/// 对齐前的真实区域 —— 想知道该往哪儿贴、贴多大,就得知道真实尺寸。
///
/// 【为什么不用 MF 帮我们算】Media Foundation 的解码器读完 SPS 之后
/// 确实知道真实尺寸,但它只在 STREAM_CHANGE 时用「当前输出类型的
/// sampleSize」来暗示,并没有一个能直接读的宽高。而且那时候
/// 输出类型已经被我们改过了,拿不到干净的宽高。
///
/// 【为什么不用第三方库】自己写 100 行 bit reader 就够了,
/// 为此引入一个依赖不值当。
/// </summary>
internal static class H264Sps
{
    /// <summary>
    /// SPS 里的关键参数(排查解码行为时要看)。
    /// </summary>
    public readonly record struct Details(
        int Width,
        int Height,
        int ProfileIdc,
        int LevelIdc,
        int ChromaFormatIdc,
        int MaxNumRefFrames,
        int PicOrderCntType,
        int Log2MaxFrameNum);

    /// <summary>
    /// 解析 SPS 的关键参数(除了宽高之外的)。
    ///
    /// 【为什么要看 max_num_ref_frames】
    /// AVC444 的 P 帧要引用参考帧,参考帧存在解码器的 DPB 里。
    /// 实测解码器要攒够约 22 帧才吐第一帧 —— 如果 max_num_ref_frames
    /// 正好接近这个数,就能解释:解码器要等 DPB 填满才开始输出。
    /// </summary>
    public static bool TryParseDetails(byte[] annexB, out Details details)
    {
        details = default;

        foreach (var nal in H264Bitstream.SplitAnnexB(annexB))
        {
            if (nal.Type != 7)
                continue;

            if (TryParseDetailsNal(nal, out details))
                return true;
        }

        return false;
    }

    private static bool TryParseDetailsNal(H264Nal nal, out Details details)
    {
        details = default;

        var rbsp = Unescape(nal.Data.AsSpan(nal.HeaderOffset));
        if (rbsp.Length < 4)
            return false;

        var br = new BitReader(rbsp);
        br.ReadBits(8);
        var profileIdc = br.ReadBits(8);
        br.ReadBits(8);
        var levelIdc = br.ReadBits(8);
        br.ReadUe();

        var chromaFormatIdc = 1;
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chromaFormatIdc = br.ReadUe();
            if (chromaFormatIdc == 3)
                br.ReadBits(1);

            br.ReadUe();
            br.ReadUe();
            br.ReadBits(1);

            if (br.ReadBits(1) == 1)
            {
                var count = chromaFormatIdc != 3 ? 8 : 12;
                for (var i = 0; i < count; i++)
                {
                    if (br.ReadBits(1) == 1)
                        SkipScalingList(br, i < 6 ? 16 : 64);
                }
            }
        }

        var log2MaxFrameNum = br.ReadUe() + 4;

        var picOrderCntType = br.ReadUe();
        if (picOrderCntType == 0)
        {
            br.ReadUe();
        }
        else if (picOrderCntType == 1)
        {
            br.ReadBits(1);
            br.ReadSe();
            br.ReadSe();
            var cycle = br.ReadUe();
            for (var i = 0; i < cycle; i++)
                br.ReadSe();
        }

        var maxNumRefFrames = br.ReadUe();
        br.ReadBits(1);

        var picWidthInMbsMinus1 = br.ReadUe();
        var picHeightInMapUnitsMinus1 = br.ReadUe();

        var frameMbsOnlyFlag = br.ReadBits(1);
        if (frameMbsOnlyFlag == 0)
            br.ReadBits(1);

        br.ReadBits(1);

        var cropLeft = 0;
        var cropRight = 0;
        var cropTop = 0;
        var cropBottom = 0;
        if (br.ReadBits(1) == 1)
        {
            cropLeft = br.ReadUe();
            cropRight = br.ReadUe();
            cropTop = br.ReadUe();
            cropBottom = br.ReadUe();
        }

        var frameHeightInMbs = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1);
        var picWidth = (picWidthInMbsMinus1 + 1) * 16;
        var picHeight = frameHeightInMbs * 16;

        var subWidthC = chromaFormatIdc == 3 ? 1 : 2;
        var subHeightC = chromaFormatIdc == 1 ? 2 : 1;
        var cropUnitX = chromaFormatIdc == 0 ? 1 : subWidthC;
        var cropUnitY = (chromaFormatIdc == 0 ? 1 : subHeightC) * (frameMbsOnlyFlag == 0 ? 2 : 1);

        picWidth -= cropUnitX * (cropLeft + cropRight);
        picHeight -= cropUnitY * (cropTop + cropBottom);

        if (picWidth <= 0 || picHeight <= 0)
            return false;

        details = new Details(
            Math.Min(picWidth, 16384),
            Math.Min(picHeight, 16384),
            profileIdc,
            levelIdc,
            chromaFormatIdc,
            maxNumRefFrames,
            picOrderCntType,
            log2MaxFrameNum);
        return true;
    }

    /// <summary>
    /// 从一段 Annex B 码流里找 SPS 并解析出宽高。
    /// </summary>
    /// <param name="annexB">Annex B 码流。</param>
    /// <param name="width">真实宽度(未按 16 对齐)。</param>
    /// <param name="height">真实高度(未按 16 对齐)。</param>
    /// <returns>找到并解析成功返回 true。</returns>
    public static bool TryParse(byte[] annexB, out int width, out int height) =>
        TryParse(annexB.AsSpan(), out width, out height);

    /// <summary>
    /// 从一段 Annex B 码流里找 SPS 并解析出宽高（不拷贝码流）。
    /// </summary>
    public static bool TryParse(ReadOnlySpan<byte> annexB, out int width, out int height)
    {
        width = 0;
        height = 0;

        var search = annexB;
        while (H264Bitstream.TryFindNal(search, 7, out _, out var end, out var header))
        {
            if (TryParseNal(search[..end], header, out width, out height))
                return true;

            if (end >= search.Length)
                break;

            search = search[end..];
        }

        return false;
    }

    /// <summary>
    /// 解析一个 SPS NAL(格式是 起始码 + NAL 头 + payload)。
    /// </summary>
    private static bool TryParseNal(
        ReadOnlySpan<byte> nal, int headerOffset, out int width, out int height)
    {
        width = 0;
        height = 0;

        var rbsp = Unescape(nal[headerOffset..]);
        if (rbsp.Length < 4)
            return false;

        var br = new BitReader(rbsp);

        br.ReadBits(8); // NAL 头
        var profileIdc = br.ReadBits(8);
        br.ReadBits(8); // constraint flags + reserved
        br.ReadBits(8); // level_idc
        br.ReadUe();    // seq_parameter_set_id

        var chromaFormatIdc = 1;
        var separateColourPlane = false;

        // High profile 及其扩展才有下面这一大段。
        if (profileIdc is 100 or 110 or 122 or 244 or 44 or 83 or 86 or 118 or 128 or 138 or 139 or 134 or 135)
        {
            chromaFormatIdc = br.ReadUe();
            if (chromaFormatIdc == 3)
                separateColourPlane = br.ReadBits(1) == 1;

            br.ReadUe(); // bit_depth_luma_minus8
            br.ReadUe(); // bit_depth_chroma_minus8
            br.ReadBits(1); // qpprime_y_zero_transform_bypass_flag

            if (br.ReadBits(1) == 1)
            {
                // seq_scaling_matrix_present_flag
                var count = chromaFormatIdc != 3 ? 8 : 12;
                for (var i = 0; i < count; i++)
                    if (br.ReadBits(1) == 1)
                        SkipScalingList(br, i < 6 ? 16 : 64);
            }
        }

        br.ReadUe(); // log2_max_frame_num_minus4

        var picOrderCntType = br.ReadUe();
        if (picOrderCntType == 0)
        {
            br.ReadUe(); // log2_max_pic_order_cnt_lsb_minus4
        }
        else if (picOrderCntType == 1)
        {
            br.ReadBits(1); // delta_pic_order_always_zero_flag
            br.ReadSe();    // offset_for_non_ref_pic
            br.ReadSe();    // offset_for_top_to_bottom_field
            var cycle = br.ReadUe();
            for (var i = 0; i < cycle; i++)
                br.ReadSe();
        }

        br.ReadUe();     // max_num_ref_frames
        br.ReadBits(1);  // gaps_in_frame_num_value_allowed_flag

        var picWidthInMbsMinus1 = br.ReadUe();
        var picHeightInMapUnitsMinus1 = br.ReadUe();

        var frameMbsOnlyFlag = br.ReadBits(1);
        if (frameMbsOnlyFlag == 0)
            br.ReadBits(1); // mb_adaptive_frame_field_flag

        br.ReadBits(1); // direct_8x8_inference_flag

        var cropLeft = 0;
        var cropRight = 0;
        var cropTop = 0;
        var cropBottom = 0;
        if (br.ReadBits(1) == 1)
        {
            cropLeft = br.ReadUe();
            cropRight = br.ReadUe();
            cropTop = br.ReadUe();
            cropBottom = br.ReadUe();
        }

        // 帧高度按「帧」还是「场」算,取决于是不是逐行。
        var frameHeightInMbs = (2 - frameMbsOnlyFlag) * (picHeightInMapUnitsMinus1 + 1);

        var picWidth = (picWidthInMbsMinus1 + 1) * 16;
        var picHeight = frameHeightInMbs * 16;

        // 裁剪单位随色度格式和隔行方式变化。
        var subWidthC = chromaFormatIdc == 3 ? 1 : 2;
        var subHeightC = chromaFormatIdc == 1 ? 2 : 1;
        var cropUnitX = chromaFormatIdc == 0 ? 1 : subWidthC;
        var cropUnitY = (chromaFormatIdc == 0 ? 1 : subHeightC) * (frameMbsOnlyFlag == 0 ? 2 : 1);

        if (separateColourPlane)
            cropUnitX = 1;

        picWidth -= cropUnitX * (cropLeft + cropRight);
        picHeight -= cropUnitY * (cropTop + cropBottom);

        if (picWidth <= 0 || picHeight <= 0)
            return false;

        width = Math.Min(picWidth, 16384);
        height = Math.Min(picHeight, 16384);
        return true;
    }

    /// <summary>
    /// 去掉防竞争字节(0x03)。
    ///
    /// H.264 里 00 00 03 xx 里的 03 是「填充字节」,去掉之后才是真正的
    /// RBSP(字节流负载),位级的语法解析得在 RBSP 上做。
    ///
    /// 【细节:不能见到 0x03 就删】
    /// 规范规定:连续的 00 00 后面如果跟 00/01/02/03,那个 03 才需要去掉。
    /// 也就是说 00 00 03 04 里的 03 **不是** 防竞争字节(因为 04 > 03),
    /// 删了就改坏了数据。原来���个实现「只要前面有两个 0 就删 03」,
    /// 会把极少数码流解错 —— 现在按规范判断。
    /// </summary>
    private static byte[] Unescape(ReadOnlySpan<byte> data)
    {
        var result = new List<byte>(data.Length);
        var zeros = 0;
        for (var i = 0; i < data.Length; i++)
        {
            if (zeros >= 2 && data[i] == 0x03)
            {
                // 往前看一个字节:只有 <= 0x03 时这个 03 才是填充字节。
                var next = i + 1 < data.Length ? data[i + 1] : (byte)0;
                if (next <= 0x03)
                {
                    // 注意:zeros 要保持 2 —— 00 00 03 00 00 03 01 这种连续情况,
                    // 第一个 03 删完后后面还有两个 0,仍然可能再删一个 03。
                    continue;
                }
            }

            result.Add(data[i]);
            zeros = data[i] == 0 ? zeros + 1 : 0;
        }

        return result.ToArray();
    }

    private static void SkipScalingList(BitReader br, int size)
    {
        var lastScale = 8;
        var nextScale = 8;
        for (var i = 0; i < size; i++)
        {
            if (nextScale != 0)
            {
                var delta = br.ReadSe();
                nextScale = (lastScale + delta + 256) % 256;
            }

            lastScale = nextScale == 0 ? lastScale : nextScale;
        }
    }

    /// <summary>
    /// 读 bit 的小工具。
    /// </summary>
    private sealed class BitReader(byte[] data)
    {
        private int _bitPos;

        public int ReadBits(int count)
        {
            var value = 0;
            for (var i = 0; i < count; i++)
            {
                var byteIndex = _bitPos >> 3;
                if (byteIndex >= data.Length)
                    return value << (count - i);

                var bit = (data[byteIndex] >> (7 - (_bitPos & 7))) & 1;
                value = (value << 1) | bit;
                _bitPos++;
            }

            return value;
        }

        /// <summary>无符号指数哥伦布编码。</summary>
        public int ReadUe()
        {
            var zeros = 0;
            while (ReadBits(1) == 0)
            {
                zeros++;
                if (zeros > 32)
                    return 0;
            }

            var value = (1 << zeros) - 1;
            if (zeros > 0)
                value += ReadBits(zeros);
            return value;
        }

        /// <summary>有符号指数哥伦布编码。</summary>
        public int ReadSe()
        {
            var k = ReadUe();
            return (k & 1) != 0 ? (k + 1) / 2 : -(k / 2);
        }
    }
}
