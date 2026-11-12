using System.Buffers.Binary;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 决定性 A/B:同一帧 NV12,分别按 **I420**(平面)和 **NV12**(交错)读色度。
///
/// 【要验的假设】Media Foundation 的 H.264 解码器输出的是 **NV12** ——
/// 也就是 Y 平面之后,UV 是**交错**存放的(U0,V0,U1,V1,…)。
///
/// 但我们的代码(`MediaFoundationH264.Yuv420ToBgra` 和
/// `RdpAvc444Decoder.LumaToYuv444`)读色度时用的是 **I420** 的布局 ——
/// Y 之后是一整张 U 平面,再一整张 V 平面。
///
/// 两种布局的字节完全对不上:
///   NV12: [Y][U0 V0 U1 V1 …]
///   I420: [Y][U0 U1 U2 …][V0 V1 V2 …]
///
/// 后果:按 I420 去读 NV12,U 通道拿到的是「U 和 V 交替」、
/// V 通道拿到的是「后半截的 U/V 交替」—— 色度彻底乱掉。
/// **表现正是满屏彩色噪点。**
///
/// 这个工具把两种读法各存一张 PNG,对着看就知道哪个对。
///
/// 用法: rdpcheck --avclayout &lt;码流目录&gt; [输出目录] [块序号]
/// </summary>
internal static class AvcLayout
{
    internal static int Run(string dir, string outDir, int blockIndex)
    {
        Directory.CreateDirectory(outDir);

        var files = Directory.GetFiles(dir, "*.bin").OrderBy(f => f).ToArray();
        if (files.Length == 0)
        {
            Console.WriteLine("目录里没有码流");
            return 1;
        }

        // 画幅从第一块(IDR)取。
        var spsW = 0;
        var spsH = 0;
        {
            var first = File.ReadAllBytes(files[0]);
            var fInfo = BinaryPrimitives.ReadUInt32LittleEndian(first);
            var fLen1 = (int)(fInfo & 0x3FFFFFFF);
            var fStream = first.AsSpan(4, Math.Min(fLen1, first.Length - 4));
            var fRegions = BinaryPrimitives.ReadUInt32LittleEndian(fStream);
            var fMeta = 4 + (int)fRegions * 10;
            H264Sps.TryParse(fStream[fMeta..].ToArray(), out spsW, out spsH);
        }

        var aw = (spsW + 15) & ~15;
        var ah = (spsH + 15) & ~15;
        Console.WriteLine($"画幅 {spsW}x{spsH} → 对齐 {aw}x{ah}");

        // 用常驻会话把全部块喂进去,取最后一帧(有内容的那帧)。
        var session = MediaFoundationH264Session.TryOpen(out var openNote);
        if (session is null)
        {
            Console.WriteLine($"开会话失败:{openNote}");
            return 1;
        }

        byte[]? nv12 = null;
        try
        {
            session.SetSize(aw, ah);
            for (var i = 0; i < files.Length; i++)
            {
                var data = File.ReadAllBytes(files[i]);
                var info = BinaryPrimitives.ReadUInt32LittleEndian(data);
                var len1 = (int)(info & 0x3FFFFFFF);
                var stream1 = data.AsSpan(4, Math.Min(len1, data.Length - 4));
                var numRegions = BinaryPrimitives.ReadUInt32LittleEndian(stream1);
                var metaLen = 4 + (int)numRegions * 10;
                session.Push(stream1[metaLen..].ToArray());

                if (session.TryTakeFrame(out var f))
                    nv12 = f;
            }
        }
        finally
        {
            session.Dispose();
        }

        if (nv12 is null)
        {
            Console.WriteLine("没拿到画面");
            return 1;
        }

        Console.WriteLine($"NV12 {nv12.Length} 字节");

        var count = aw * ah;
        if (nv12.Length < count * 3 / 2)
        {
            Console.WriteLine("数据不足");
            return 1;
        }

        // A. 按 I420 读(我们现在的做法)
        var yPlane = nv12.AsSpan(0, count).ToArray();
        var u420 = nv12.AsSpan(count, count / 4).ToArray();
        var v420 = nv12.AsSpan(count + count / 4, count / 4).ToArray();
        SaveRgb(Path.Combine(outDir, "layout-a-i420.png"), yPlane, u420, v420, aw, ah);

        // B. 按 NV12 交错读
        var uv = nv12.AsSpan(count, count / 2).ToArray();
        var uNv12 = new byte[count / 4];
        var vNv12 = new byte[count / 4];
        for (var i = 0; i < count / 4; i++)
        {
            uNv12[i] = uv[i * 2];
            vNv12[i] = uv[i * 2 + 1];
        }

        SaveRgb(Path.Combine(outDir, "layout-b-nv12.png"), nv12.AsSpan(0, count).ToArray(), uNv12, vNv12, aw, ah);

        // 两种读法的色度差异有多大?
        var diff = 0;
        for (var i = 0; i < u420.Length; i++)
            diff += Math.Abs(u420[i] - uNv12[i]);
        Console.WriteLine($"U 平面两种读法的平均差: {(double)diff / u420.Length:F1}(0 = 完全一致)");

        // ---- 决定性判据:错的那个读法,U 平面会变成「U/V 交替」 ----
        //
        // NV12 的 UV 是交错的:U0 V0 U1 V1 …
        // 如果按 I420 去读(拿前 1/4 当 U),那读到的就是 U,V,U,V,… 交替。
        // 于是「U 平面」里**偶数位和奇数位会来自完全不同的两个通道**。
        //
        // 量化方式:算「隔一个取一个」的两组均值之差。
        //   读法错了 → 这个差很大(比如 30 以上,因为 U 和 V 通道差异大);
        //   读法对了 → 这个差很小(U 平面里本来就是平滑的 U 值)。
        var evenSum = 0L;
        var oddSum = 0L;
        var evenCount = 0;
        var oddCount = 0;
        for (var i = 0; i + 1 < u420.Length; i += 2)
        {
            evenSum += u420[i];
            oddSum += u420[i + 1];
            evenCount++;
            oddCount++;
        }

        var evenAvg = (double)evenSum / Math.Max(1, evenCount);
        var oddAvg = (double)oddSum / Math.Max(1, oddCount);
        var parityDiff = Math.Abs(evenAvg - oddAvg);
        Console.WriteLine($"按 I420 读出的 U 平面: 偶位均值 {evenAvg:F1} 奇位均值 {oddAvg:F1} 差 {parityDiff:F1}");
        Console.WriteLine(parityDiff > 8
            ? "  → 差很大:这个读法把 U/V 交替的字节当成了一个通道,说明 MF 输出的确实是 NV12(交错)。"
            : "  → 差很小:这个读法是平的,MF 输出的确实是 I420(平面)。");

        // 再看正确读法下的 U 平面平不平(相邻元素差)——
        // 平滑 = 对,跳变 = 错。
        Console.WriteLine($"按 NV12 读出的 U 平面相邻差: {NeighborDiff(uNv12):F2}");
        Console.WriteLine($"按 I420 读出的 U 平面相邻差: {NeighborDiff(u420):F2}");

        // 最终 RGB 的相邻像素差:错的那个必然更大(色度噪声)。
        Console.WriteLine($"RGB 相邻差(I420 读法): {RgbNeighborDiff(yPlane, u420, v420, aw, ah):F2}");
        Console.WriteLine($"RGB 相邻差(NV12 读法): {RgbNeighborDiff(yPlane, uNv12, vNv12, aw, ah):F2}");

        Console.WriteLine($"已写 layout-a-i420.png / layout-b-nv12.png 到 {outDir}");
        return 0;
    }

    private static double NeighborDiff(byte[] data)
    {
        long sum = 0;
        for (var i = 1; i < data.Length; i++)
            sum += Math.Abs(data[i] - data[i - 1]);
        return data.Length <= 1 ? 0 : (double)sum / (data.Length - 1);
    }

    private static double RgbNeighborDiff(byte[] y, byte[] u, byte[] v, int w, int h)
    {
        long sum = 0;
        long count = 0;
        for (var row = 0; row < h; row++)
        {
            for (var x = 1; x < w; x++)
            {
                var i = row * w + x;
                var p = i - 1;
                var y0 = y[p];
                var y1 = y[i];
                var u0 = u[p / 4] - 128;
                var u1 = u[i / 4] - 128;
                var v0 = v[p / 4] - 128;
                var v1 = v[i / 4] - 128;

                var r0 = y0 + 1.5748 * v0;
                var r1 = y1 + 1.5748 * v1;
                var b0 = y0 + 1.8556 * u0;
                var b1 = y1 + 1.8556 * u1;
                var g0 = y0 - 0.1873 * u0 - 0.4681 * v0;
                var g1 = y1 - 0.1873 * u1 - 0.4681 * v1;

                sum += (long)(Math.Abs(r0 - r1) + Math.Abs(g0 - g1) + Math.Abs(b0 - b1));
                count += 3;
            }
        }

        return count == 0 ? 0 : (double)sum / count;
    }

    private static void SaveRgb(string path, byte[] y, byte[] u, byte[] v, int w, int h)
    {
        var bgra = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++)
        {
            var yy = y[i];
            var uu = u[i / 4] - 128;
            var vv = v[i / 4] - 128;
            bgra[i * 4] = Clamp(yy + 1.8556 * uu);
            bgra[i * 4 + 1] = Clamp(yy - 0.1873 * uu - 0.4681 * vv);
            bgra[i * 4 + 2] = Clamp(yy + 1.5748 * vv);
            bgra[i * 4 + 3] = 0xFF;
        }

        RdpProbe.PngWriter.SaveBgra(path, w, h, bgra);
    }

    private static byte Clamp(double value) =>
        value < 0 ? (byte)0 : value > 255 ? (byte)255 : (byte)value;
}
