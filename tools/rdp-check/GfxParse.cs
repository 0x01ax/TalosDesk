using System;
using System.Collections.Generic;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 离线解析 gfxdump 里落盘的 GFX 报文,专挑 CA_PROGRESSIVE 的 WIRE_TO_SURFACE,
/// 用 <see cref="RdpGfxProgressive"/> 把容器拆一遍,再用 <see cref="RdpRlgr1"/>
/// 把首遍(FIRST)的三个分量试解一遍。
///
/// 这一步不联网,纯粹回答两个问题:
/// 1) 服务端发来的 progressive 容器我们认得全不全;
/// 2) 熵编码那层能不能解出恰好 4096 个系数(算法错一位就对不上)。
/// </summary>
internal static class GfxParse
{
    private const ushort CmdWireToSurface1 = 0x0001;
    private const ushort CmdWireToSurface2 = 0x0002;

    private const ushort CodecProgressive = 0x0009;
    private const ushort CodecProgressiveV2 = 0x000D;

    public static int Run(string directory)
    {
        if (!Directory.Exists(directory))
        {
            Console.Error.WriteLine($"目录不存在: {directory}");
            return 2;
        }

        var files = new List<string>(Directory.GetFiles(directory, "msg-*.bin"));
        files.Sort(StringComparer.Ordinal);

        var surfaces = 0;
        var good = 0;

        foreach (var file in files)
        {
            var plain = File.ReadAllBytes(file);
            var offset = 0;

            while (offset + 8 <= plain.Length)
            {
                var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
                var length = (int)BitConverter.ToUInt32(plain, offset + 4);
                if (length < 8 || offset + length > plain.Length)
                    break;

                if (cmd == CmdWireToSurface1 || cmd == CmdWireToSurface2)
                {
                    // 两种 PDU 的 surfaceId(2) 与 codecId(2) 都在命令起点 +8 与 +10;
                    // 之后 PDU_1 是 pixelFormat(1)+destRect(8)+len(4),
                    // PDU_2 是 codecContextId(4)+pixelFormat(1)+len(4)。
                    var codecId = (ushort)(plain[offset + 10] | (plain[offset + 11] << 8));
                    var header = cmd == CmdWireToSurface1 ? 25 : 21;
                    var lengthAt = header - 4;

                    if ((codecId == CodecProgressive || codecId == CodecProgressiveV2) &&
                        offset + header <= offset + length)
                    {
                        var dataLength = (int)BitConverter.ToUInt32(plain, offset + lengthAt);
                        var start = offset + header;
                        if (dataLength > 0 && start + dataLength <= plain.Length)
                        {
                            var blob = plain.AsSpan(start, dataLength).ToArray();
                            surfaces++;
                            var ok = RdpGfxProgressive.TryDescribe(blob, out var text);
                            if (ok)
                                good++;
                            Console.WriteLine($"{Path.GetFileName(file)} {RdpGfxProgressive.BlockName(cmd)} " +
                                $"codec=0x{codecId:X4} {dataLength}字节 结构={(ok ? "完整" : "有疑点")}");
                            Console.WriteLine("    " + text);
                            ProbeTiles(blob);
                        }
                    }
                }

                offset += length;
            }
        }

        Console.WriteLine($"合计 {surfaces} 段 CA_PROGRESSIVE,结构完整 {good} 段。");
        return surfaces > 0 && good == surfaces ? 0 : 1;
    }

    /// <summary>把一段 bitmapData 里的 region 逐个量一遍,并试解首遍的三个分量。</summary>
    private static void ProbeTiles(byte[] blob)
    {
        var offset = 0;
        while (offset + 6 <= blob.Length)
        {
            var type = (ushort)(blob[offset] | (blob[offset + 1] << 8));
            var length = (int)BitConverter.ToUInt32(blob, offset + 2);
            if (length < 6 || offset + length > blob.Length)
                return;

            if (type == RdpGfxProgressive.WbtRegion && RdpGfxProgressive.TryReadRegion(blob, offset, out var region))
            {
                var report = ProbeRegion(blob, region);
                if (report.Length > 0)
                    Console.WriteLine("    " + report);
            }

            offset += length;
        }
    }

    private static string ProbeRegion(byte[] blob, RdpGfxProgressive.Region region)
    {
        var p = region.TilesOffset;
        var end = region.TilesOffset + region.TilesLength;

        var exact = 0;
        var mismatched = 0;
        var first = 0;
        var upgrade = 0;
        var simple = 0;

        // 首遍三个分量各自要凑够 4096 个系数,这里按分量统计「凑够了多少个 tile」。
        var yFull = 0;
        var cbFull = 0;
        var crFull = 0;
        var yProducedMin = int.MaxValue;
        var yProducedMax = 0;
        var clean = 0;
        var rebuildSame = 0;
        var rebuildPrefix = 0;
        var rebuildOther = 0;
        var failures = new List<string>();

        var coeffs = new short[RdpGfxProgressive.TileCoefficientCount];

        while (p + 6 <= end)
        {
            if (!RdpGfxProgressive.TryReadTileHeader(blob, p, out var tile))
                break;

            if (tile.HeaderSize + tile.ComponentTotal == tile.Length)
                exact++;
            else
                mismatched++;

            if (tile.Type == RdpGfxProgressive.WbtTileSimple)
                simple++;
            else if (tile.Type == RdpGfxProgressive.WbtTileUpgrade)
                upgrade++;
            else if (tile.Type == RdpGfxProgressive.WbtTileFirst)
            {
                first++;
                if (first == 1)
                {
                    Console.WriteLine($"    首块 FIRST: x={tile.XIdx} y={tile.YIdx} quality索引={tile.ProgressiveQuality} " +
                        $"quantIdx={tile.QuantY}/{tile.QuantCb}/{tile.QuantCr} " +
                        $"Y={tile.ComponentLengths[0]} Cb={tile.ComponentLengths[1]} Cr={tile.ComponentLengths[2]} " +
                        $"tail={tile.ComponentLengths[3]} 块长={tile.Length}");
                }

                var coeffTarget = RdpGfxProgressive.TileCoefficientCount;
                var yData = blob.AsSpan(tile.DataOffset, tile.ComponentLengths[0]);
                var producedY = RdpRlgr1.Decode(yData, coeffs, out var bitsY, out var stopY);
                var rebuildY = GfxRebuild.Compare(yData, coeffs, out var rebuiltY);
                if (first == 1)
                    ReportCoefficients("Y", coeffs);

                var cbData = blob.AsSpan(tile.DataOffset + tile.ComponentLengths[0], tile.ComponentLengths[1]);
                var producedCb = RdpRlgr1.Decode(cbData, coeffs, out var bitsCb, out var stopCb);
                var rebuildCb = GfxRebuild.Compare(cbData, coeffs, out var rebuiltCb);
                if (first == 1)
                    ReportCoefficients("Cb", coeffs);

                var crStart = tile.DataOffset + tile.ComponentLengths[0] + tile.ComponentLengths[1];
                var crData = blob.AsSpan(crStart, tile.ComponentLengths[2]);
                var producedCr = RdpRlgr1.Decode(crData, coeffs, out var bitsCr, out var stopCr);
                var rebuildCr = GfxRebuild.Compare(crData, coeffs, out var rebuiltCr);
                if (first == 1)
                    ReportCoefficients("Cr", coeffs);

                // 回放校验:三种结论分开计数,「一致」才是解码器零偏差。
                var rebuilds = new[]
                {
                    (Name: "Y", Result: rebuildY, Server: yData.ToArray(), Rebuilt: rebuiltY),
                    (Name: "Cb", Result: rebuildCb, Server: cbData.ToArray(), Rebuilt: rebuiltCb),
                    (Name: "Cr", Result: rebuildCr, Server: crData.ToArray(), Rebuilt: rebuiltCr),
                };
                foreach (var rebuild in rebuilds)
                {
                    if (rebuild.Result.Verdict is Verdict.Identical or Verdict.IdenticalNoTrailingRun
                        or Verdict.IdenticalPadded)
                        rebuildSame++;
                    else if (rebuild.Result.Verdict == Verdict.Prefix)
                        rebuildPrefix++;
                    else
                    {
                        rebuildOther++;
                        if (failures.Count < 4)
                        {
                            failures.Add($"tile({tile.XIdx},{tile.YIdx}) {rebuild.Name} 回放不符:{rebuild.Result.Text}" +
                                Environment.NewLine + "        服务端 " + Convert.ToHexString(rebuild.Server) +
                                Environment.NewLine + "        重建   " + Convert.ToHexString(rebuild.Rebuilt));
                        }
                    }
                }

                if (producedY == coeffTarget)
                    yFull++;
                if (producedCb == coeffTarget)
                    cbFull++;
                if (producedCr == coeffTarget)
                    crFull++;

                yProducedMin = Math.Min(yProducedMin, producedY);
                yProducedMax = Math.Max(yProducedMax, producedY);

                // 一个分量只有这两种收尾算干净:
                //   OutputFull  —— 4096 个系数齐了;
                //   RunTerminator —— 游程扫到一半位流用尽,剩下的就是那段零(参考实现也这么补)。
                // 其他停止原因才是「码字中途断」,那才代表真歪了。
                if (IsClean(stopY) && IsClean(stopCb) && IsClean(stopCr))
                    clean++;
                else if (failures.Count < 8)
                {
                    failures.Add($"tile({tile.XIdx},{tile.YIdx}) 产出 Y{producedY}({stopY})/" +
                        $"Cb{producedCb}({stopCb})/Cr{producedCr}({stopCr}) " +
                        $"字节 Y{yData.Length}/Cb{cbData.Length}/Cr{crData.Length} " +
                        $"剩余位 Y{yData.Length * 8 - bitsY}/Cb{cbData.Length * 8 - bitsCb}/Cr{crData.Length * 8 - bitsCr}");
                }
            }

            p += tile.Length;
        }

        var text = $"tile 头自洽 {exact}/{exact + mismatched}(SIMPLE {simple} FIRST {first} UPGRADE {upgrade})";
        if (first > 0)
        {
            text += $" | RLGR1 解满 4096: Y {yFull}/{first} Cb {cbFull}/{first} Cr {crFull}/{first}" +
                $"(Y 产出 {yProducedMin}–{yProducedMax}) | 无截断收尾 {clean}/{first}" +
                $" | 回放: 一致 {rebuildSame} / 前缀 {rebuildPrefix} / 不符 {rebuildOther}";
        }

        foreach (var failure in failures)
            text += Environment.NewLine + "      " + failure;

        return text;
    }

    /// <summary>
    /// 这两种收尾都算干净:凑满 4096,或者游程扫到一半位流用尽(剩下的就是那段零)。
    /// </summary>
    private static bool IsClean(RlgrStop stop) =>
        stop is RlgrStop.OutputFull or RlgrStop.RunTerminator;

    /// <summary>把首批系数的形状报一下:DC 量级、非零个数、最大幅值 —— 能看出解出来的是不是真图像。</summary>
    private static void ReportCoefficients(string name, ReadOnlySpan<short> coeffs)
    {
        var nonzero = 0;
        var max = 0;
        foreach (var c in coeffs)
        {
            if (c == 0)
                continue;
            nonzero++;
            max = Math.Max(max, Math.Abs((int)c));
        }

        var head = string.Join(',', coeffs[..6].ToArray());
        Console.WriteLine($"      {name} 系数: 非零 {nonzero}/{coeffs.Length} 最大 {max} 首六 [{head}]");
    }
}
