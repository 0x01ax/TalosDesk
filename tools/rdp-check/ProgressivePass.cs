using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 统计 CA_PROGRESSIVE 的**渐进遍结构**:一帧里到底有几遍 tile、每遍的 quality 是多少。
///
/// 目的:决定「渐进精化去重」该怎么判。
/// RemoteFX Progressive 是渐进式的 —— 同一块 tile 先来 FIRST(模糊),
/// 再来 UPGRADE 一遍遍补低位(越来越清晰)。每一遍都是一次重传 + 重解码 + 重上屏。
/// 如果服务端是「一帧发全、然后若干帧补精化」,那客户端就该在补精化时
/// **只更新像素、不标脏**,等最后一遍再上屏。
///
/// 输出要回答三个问题:
///   1. 一帧里 FIRST / UPGRADE 各多少个?
///   2. UPGRADE 是跟着 FIRST 在同一帧里,还是单独占帧?
///   3. quality 是随遍数递增的吗(递增才能用 quality 判「是不是最终遍」)?
/// </summary>
internal static class ProgressivePass
{
    internal static int Run(string dumpDir)
    {
        var files = Directory.GetFiles(dumpDir, "msg-*.bin");
        Array.Sort(files);

        // 帧序号 → 这一帧的 tile 构成
        var frameTiles = new List<(int First, int Upgrade, int Quality)>();
        var currentFirst = 0;
        var currentUpgrade = 0;
        var lastQuality = -1;
        var qualitySeen = new SortedSet<int>();

        // 同一个 tile 位置在一次会话里被精化了多少次
        var upgradePerTile = new Dictionary<long, int>();

        var frameIndex = 0;
        var pendingFrameId = -1;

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

                switch (cmd)
                {
                    case RdpGfxWire.CmdStartFrame:
                        // START_FRAME 的 body:frameId(4) + flags(4)
                        pendingFrameId = (int)BitConverter.ToUInt32(plain, offset + 8);
                        break;

                    case RdpGfxWire.CmdEndFrame:
                        frameTiles.Add((currentFirst, currentUpgrade, lastQuality));
                        frameIndex++;
                        currentFirst = 0;
                        currentUpgrade = 0;
                        lastQuality = -1;
                        break;

                    case RdpGfxWire.CmdWireToSurface1:
                    case RdpGfxWire.CmdWireToSurface2:
                    {
                        var body = offset + 8;
                        var header = cmd == RdpGfxWire.CmdWireToSurface2 ? 13 : 17;
                        var codec = BitConverter.ToUInt16(plain, body + 2);
                        if (codec != RdpGfxWire.CodecProgressive && codec != RdpGfxWire.CodecProgressiveV2)
                            break;

                        var dataStart = body + header;
                        WalkProgressive(plain, dataStart, plain.Length,
                            (type, xIdx, yIdx, quality) =>
                            {
                                if (type == RdpGfxProgressive.WbtTileUpgrade)
                                {
                                    currentUpgrade++;
                                    var k = ((long)yIdx << 32) | (uint)xIdx;
                                    upgradePerTile[k] = upgradePerTile.GetValueOrDefault(k) + 1;
                                }
                                else if (type == RdpGfxProgressive.WbtTileFirst ||
                                         type == RdpGfxProgressive.WbtTileSimple)
                                {
                                    currentFirst++;
                                }

                                if (quality >= 0)
                                {
                                    qualitySeen.Add(quality);
                                    lastQuality = quality;
                                }
                            });
                        break;
                    }
                }

                offset += length;
            }
        }

        var sb = new StringBuilder();
        sb.AppendLine("=== CA_PROGRESSIVE 渐进遍结构 ===");
        sb.AppendLine($"报文 {files.Length} 条,成帧 {frameTiles.Count} 帧");

        var totalFirst = frameTiles.Sum(f => f.First);
        var totalUpgrade = frameTiles.Sum(f => f.Upgrade);
        sb.AppendLine($"tile 总数: FIRST/SIMPLE {totalFirst}, UPGRADE {totalUpgrade}" +
            $" (UPGRADE 占比 {(totalFirst + totalUpgrade == 0 ? 0 : totalUpgrade * 100.0 / (totalFirst + totalUpgrade)):F1}%)");

        // UPGRADE 单独占帧的次数 —— 这是「服务端把精化摊到后续帧」的证据
        var upgradeOnlyFrames = frameTiles.Count(f => f.First == 0 && f.Upgrade > 0);
        sb.AppendLine($"纯精化帧(只有 UPGRADE、没有 FIRST): {upgradeOnlyFrames} 帧");

        var multiPass = frameTiles.Count(f => f.Upgrade > 0 && f.First > 0);
        sb.AppendLine($"同一帧里既有 FIRST 又有 UPGRADE: {multiPass} 帧");

        sb.AppendLine($"出现过的 quality 值: {string.Join(",", qualitySeen)}");

        if (upgradePerTile.Count > 0)
        {
            var counts = upgradePerTile.Values.OrderBy(v => v).ToList();
            var avg = counts.Average();
            sb.AppendLine($"被精化过的 tile 数: {counts.Count}");
            sb.AppendLine($"每个 tile 的精化遍数: 平均 {avg:F2}, 最多 {counts.Max()}, 最少 {counts.Min()}");
            sb.AppendLine($"精化遍数分布: " + string.Join(", ",
                counts.GroupBy(v => v).OrderBy(g => g.Key)
                    .Select(g => $"{g.Key}遍×{g.Count()}")));
        }

        // 前 30 帧的逐帧构成
        sb.AppendLine("--- 前 30 帧构成 (FIRST/UPGRADE/quality) ---");
        for (var i = 0; i < Math.Min(30, frameTiles.Count); i++)
        {
            var f = frameTiles[i];
            sb.AppendLine($"  帧{i + 1,3}: FIRST={f.First,4} UPGRADE={f.Upgrade,4} quality={f.Quality}");
        }

        Console.Write(sb.ToString());
        return 0;
    }

    /// <summary>
    /// 走一遍 CA_PROGRESSIVE 的块序列,把每个 tile 的类型/位置/quality 报出来。
    /// </summary>
    private static void WalkProgressive(
        byte[] plain, int start, int end, Action<ushort, int, int, int> onTile)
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
                // region 体:tileSize(1) numRects(2) numQuant(1) numProgQuant(1) flags(1)
                //            numTiles(2) tileDataSize(4) 然后 rects / quant / progQuant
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
                var quantEnd = rectsEnd + numQuant * 5;
                var progQuantEnd = quantEnd + numProgQuant * 16;

                // tiles 区从块尾倒推
                var tilesStart = offset + length - tileDataSize;
                if (tilesStart < progQuantEnd || tilesStart > plain.Length)
                {
                    offset += length;
                    continue;
                }

                // region 里第一张渐进量化表的首字节就是 quality
                var quality = numProgQuant > 0 ? plain[quantEnd] : -1;

                var p = tilesStart;
                var tilesEnd = tilesStart + tileDataSize;
                for (var i = 0; i < numTiles && p + 6 <= tilesEnd; i++)
                {
                    var tileType = BitConverter.ToUInt16(plain, p);
                    var tileLen = (int)BitConverter.ToUInt32(plain, p + 2);
                    if (tileLen < 6 || p + tileLen > tilesEnd)
                        break;

                    if (tileType == RdpGfxProgressive.WbtTileSimple ||
                        tileType == RdpGfxProgressive.WbtTileFirst ||
                        tileType == RdpGfxProgressive.WbtTileUpgrade)
                    {
                        var q = offset + 6;   // tile 头字段起点
                        var headerSize = tileType == RdpGfxProgressive.WbtTileUpgrade ? 26
                            : tileType == RdpGfxProgressive.WbtTileFirst ? 23 : 22;

                        if (p + headerSize <= plain.Length)
                        {
                            var xIdx = BitConverter.ToUInt16(plain, p + 9);
                            var yIdx = BitConverter.ToUInt16(plain, p + 11);
                            var tileQuality = tileType == RdpGfxProgressive.WbtTileFirst
                                ? plain[p + 14]
                                : tileType == RdpGfxProgressive.WbtTileUpgrade
                                    ? plain[p + 13]
                                    : -1;

                            onTile(tileType, xIdx, yIdx, tileQuality);
                        }
                    }

                    p += tileLen;
                }
            }

            offset += length;
        }
    }
}
