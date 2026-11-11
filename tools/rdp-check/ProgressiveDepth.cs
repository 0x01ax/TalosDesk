using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 测量 RemoteFX 渐进编码里**每块 tile 的位深演进**。
///
/// 【为什么必须测这个】B(渐进精化去重)要回答一个前提问题:
/// 服务端重发一整屏 FIRST 的时候,那一遍是「比之前更清晰」还是「把画面打回模糊」?
///
/// 位深口径(必须与 RdpGfxSurface.TryReadQuantTables 完全一致):
///   quantY = 分量量化表[tile.QuantY]
///   progY  = 渐进量化表[tile.ProgressiveQuality](0xFF 表示满精度,渐进部分当全零)
///   位深    = quant.Plus(prog)
///
/// 结论直接决定 B 的做法:
///   「打回模糊」型 → FIRST 遍必须拦住不上屏,等 UPGRADE 收敛;
///   「逐步改进」型 → 只需要合并同一轮的多次上屏。
/// </summary>
internal static class ProgressiveDepth
{
    internal static int Run(string dumpDir)
    {
        var files = Directory.GetFiles(dumpDir, "msg-*.bin");
        Array.Sort(files);

        // (tileX, tileY) → 已有的总位深
        var depth = new Dictionary<(int, int), int>();
        var perTileHistory = new Dictionary<(int, int), List<string>>();

        var totalFirst = 0;
        var totalUpgrade = 0;
        var firstRegression = 0;   // FIRST 把精度打回模糊
        var firstImprovement = 0;  // FIRST 比之前更清晰
        var firstNeutral = 0;

        foreach (var file in files)
        {
            var plain = File.ReadAllBytes(file);
            var offset = 0;
            while (offset + 8 <= plain.Length)
            {
                var cmd = BitConverter.ToUInt16(plain, offset);
                var length = (int)BitConverter.ToUInt32(plain, offset + 4);
                if (length < 8 || offset + length > plain.Length)
                    break;

                if (cmd is RdpGfxWire.CmdWireToSurface1 or RdpGfxWire.CmdWireToSurface2)
                {
                    var body = offset + 8;
                    var headerSize = cmd == RdpGfxWire.CmdWireToSurface2 ? 13 : 17;
                    var codec = BitConverter.ToUInt16(plain, body + 2);
                    if (codec is RdpGfxWire.CodecProgressive or RdpGfxWire.CodecProgressiveV2)
                    {
                        Walk(plain, body + headerSize, plain.Length, depth, perTileHistory,
                            ref totalFirst, ref totalUpgrade,
                            ref firstRegression, ref firstImprovement, ref firstNeutral);
                    }
                }

                offset += length;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("=== 每块 tile 的位深演进 ===");
        sb.AppendLine($"FIRST {totalFirst} 遍, UPGRADE {totalUpgrade} 遍");
        sb.AppendLine($"FIRST 相对已有精度: 更清晰 {firstImprovement}, 打回模糊 {firstRegression}, 持平 {firstNeutral}");
        sb.AppendLine($"→ 打回模糊占比 {(totalFirst == 0 ? 0 : firstRegression * 100.0 / totalFirst):F1}%");

        var shown = 0;
        foreach (var (key, history) in perTileHistory)
        {
            if (shown++ >= 3)
                break;
            sb.AppendLine($"tile({key.Item1},{key.Item2}): {string.Join(" → ", history)}");
        }

        Console.Write(sb.ToString());
        return 0;
    }

    private static void Walk(
        byte[] plain, int start, int end,
        Dictionary<(int, int), int> depth,
        Dictionary<(int, int), List<string>> history,
        ref int totalFirst, ref int totalUpgrade,
        ref int regression, ref int improvement, ref int neutral)
    {
        var offset = start;
        while (offset + 6 <= end)
        {
            var type = BitConverter.ToUInt16(plain, offset);
            var length = (int)BitConverter.ToUInt32(plain, offset + 2);
            if (length < 6 || offset + length > end)
                break;

            if (type == RdpGfxProgressive.WbtRegion)
            {
                var body = offset + 6;
                if (body + 12 > plain.Length)
                {
                    offset += length;
                    continue;
                }

                var numRects = BitConverter.ToUInt16(plain, body + 1);
                var numQuant = plain[body + 3];
                var numProgQuant = plain[body + 4];
                var numTiles = BitConverter.ToUInt16(plain, body + 6);
                var tileDataSize = (int)BitConverter.ToUInt32(plain, body + 8);

                var cursor = body + 12;
                var rectsEnd = cursor + numRects * 8;
                var quantStart = rectsEnd;
                var quantEnd = quantStart + numQuant * 5;
                var progQuantStart = quantEnd;
                var progQuantEnd = progQuantStart + numProgQuant * 16;

                var tilesStart = offset + length - tileDataSize;
                if (tilesStart < progQuantEnd || tilesStart > plain.Length)
                {
                    offset += length;
                    continue;
                }

                var p = tilesStart;
                var tilesEnd = tilesStart + tileDataSize;

                for (var i = 0; i < numTiles && p + 26 <= tilesEnd; i++)
                {
                    var tileType = BitConverter.ToUInt16(plain, p);
                    var tileLen = (int)BitConverter.ToUInt32(plain, p + 2);
                    if (tileLen < 6 || p + tileLen > tilesEnd)
                        break;

                    if (tileType is RdpGfxProgressive.WbtTileSimple
                        or RdpGfxProgressive.WbtTileFirst
                        or RdpGfxProgressive.WbtTileUpgrade)
                    {
                        var xIdx = BitConverter.ToUInt16(plain, p + 9);
                        var yIdx = BitConverter.ToUInt16(plain, p + 11);
                        var key = (xIdx, yIdx);

                        // tile 头:quantY@6 quantCb@7 quantCr@8,quality@13(UPGRADE)/@14(FIRST)
                        var quantY = plain[p + 6];
                        var quantCb = plain[p + 7];
                        var quantCr = plain[p + 8];

                        // 分量位深:三张分量表的 LL3(首字节低 4 位)之和。
                        var componentDepth = 0;
                        for (var c = 0; c < 3; c++)
                        {
                            var tableIndex = c == 0 ? quantY : c == 1 ? quantCb : quantCr;
                            if (tableIndex < 0 || (tableIndex + 1) * 5 > numQuant)
                                continue;
                            componentDepth += plain[quantStart + tableIndex * 5] & 0x0F;
                        }

                        // 渐进位深:tile 自己的渐进表索引。
                        var progIndex = tileType == RdpGfxProgressive.WbtTileFirst
                            ? plain[p + 14]
                            : tileType == RdpGfxProgressive.WbtTileUpgrade
                                ? plain[p + 13]
                                : 0xFF;

                        var progDepth = 0;
                        if (progIndex != 0xFF && progIndex < numProgQuant)
                        {
                            for (var c = 0; c < 3; c++)
                            {
                                var off = progQuantStart + progIndex * 16 + 1 + c * 5;
                                progDepth += plain[off] & 0x0F;
                            }
                        }

                        var target = componentDepth + progDepth;

                        if (tileType == RdpGfxProgressive.WbtTileUpgrade)
                        {
                            totalUpgrade++;
                            var prev = depth.GetValueOrDefault(key);

                            // UPGRADE 的目标位深比当前低 numBits;补完之后总位深 = 目标 + numBits。
                            // 这里用 target 作为「这一遍补完后的总位深」——
                            // 补完的位数就是 (当前 - 这一遍的目标),补完总位深 = 目标 + (当前 - 目标) = 当前。
                            // 也就是说 UPGRADE 本身不提升总位深,它只是把当前已有的位深补全。
                            var gained = Math.Max(0, prev - componentDepth);
                            var now = prev + gained;
                            depth[key] = now;
                            Track(history, key, $"UP({prev}→{now})");
                        }
                        else
                        {
                            totalFirst++;
                            var prev = depth.GetValueOrDefault(key);
                            if (target > prev)
                            {
                                improvement++;
                                depth[key] = target;
                                Track(history, key, $"FIRST({prev}→{target})↑");
                            }
                            else if (target < prev)
                            {
                                regression++;
                                depth[key] = target;
                                Track(history, key, $"FIRST({prev}→{target})↓打回模糊");
                            }
                            else
                            {
                                neutral++;
                                Track(history, key, $"FIRST(={target})");
                            }
                        }
                    }

                    p += tileLen;
                }
            }

            offset += length;
        }
    }

    private static void Track(Dictionary<(int, int), List<string>> history, (int, int) key, string entry)
    {
        if (!history.TryGetValue(key, out var list))
        {
            list = new List<string>();
            history[key] = list;
        }

        list.Add(entry);
    }
}
