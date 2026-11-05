using System.Text;
using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 最小 RDP 端到端探针:连上 → 收帧 → 拼成完整画面 → 落 PNG。
///
/// 旧的 tools\probe-rdp 里那套两千多行的探针已经用不上了,这里只保留一条能
/// 回答「这台机器到底连不连得上、画面出不出来」的路径。
///
/// 用法:
///   rdpcheck &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password&gt; [宽] [高] [输出PNG] [等待秒]
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length >= 1 && args[0] == "--verifypng")
        {
            // 用法: rdpcheck --verifypng <抓包文件> <w> <h> <PNG>
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --verifypng <文件> <w> <h> <png>");
                return 2;
            }

            return VerifyPng.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4]);
        }

        if (args.Length >= 1 && args[0] == "--crop")
        {
            // 用法: rdpcheck --crop <抓包文件> <w> <h> <x> <y> <cw> <ch> <输出PNG>
            if (args.Length < 9)
            {
                Console.Error.WriteLine("用法: rdpcheck --crop <文件> <w> <h> <x> <y> <cw> <ch> <out>");
                return 2;
            }

            return Crop.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), int.Parse(args[4]),
                int.Parse(args[5]), int.Parse(args[6]), int.Parse(args[7]), args[8]);
        }

        if (args.Length >= 1 && args[0] == "--ascii")
        {
            // 用法: rdpcheck --ascii <抓包文件> <w> <h>
            if (args.Length < 4)
            {
                Console.Error.WriteLine("用法: rdpcheck --ascii <文件> <w> <h>");
                return 2;
            }

            return AsciiView.Run(args[1], int.Parse(args[2]), int.Parse(args[3]));
        }

        if (args.Length >= 1 && args[0] == "--framestats")
        {
            // 用法: rdpcheck --framestats <抓包文件> <w> <h>
            if (args.Length < 4)
            {
                Console.Error.WriteLine("用法: rdpcheck --framestats <文件> <w> <h>");
                return 2;
            }

            return FrameStats.Run(args[1], int.Parse(args[2]), int.Parse(args[3]));
        }

        if (args.Length >= 1 && args[0] == "--segwalk")
        {
            // 用法: rdpcheck --segwalk <抓包文件> <贴片序号> <最多打印段数>
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --segwalk <文件> <序号> [段数]");
                return 2;
            }

            return SegmentWalk.Run(args[1], int.Parse(args[2]), args.Length > 3 ? int.Parse(args[3]) : 12);
        }

        if (args.Length >= 1 && args[0] == "--variants2")
        {
            // 用法: rdpcheck --variants2 <抓包文件> <w> <h> <dir>
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --variants2 <文件> <w> <h> <dir>");
                return 2;
            }

            return OrderVariants.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4]);
        }

        if (args.Length >= 1 && args[0] == "--tilepng")
        {
            // 用法: rdpcheck --tilepng <贴片.bin> <w> <h> <输出.png>
            // 离线用当前解码器解一块 32bpp 平面贴片,验证解码改动对同一段码流的效果。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --tilepng <贴片.bin> <w> <h> <out.png>");
                return 2;
            }

            var tileBytes = File.ReadAllBytes(args[1]);
            var tw = int.Parse(args[2]);
            var th = int.Parse(args[3]);
            if (!RdpPlanarDecoder.TryDecompress(tileBytes, tw, th, out var tilePixels))
            {
                Console.Error.WriteLine($"解码失败: {RdpPlanarDecoder.LastStop}");
                return 1;
            }

            Console.WriteLine($"消费 {RdpPlanarDecoder.LastBytesConsumed}/{tileBytes.Length} 字节");
            RdpProbe.PngWriter.SaveBgra(args[4], tw, th, tilePixels);
            return 0;
        }

        if (args.Length >= 1 && args[0] == "--tilescan")
        {
            // 用法: rdpcheck --tilescan <dump目录> [每像素字节数,默认2]
            // 批量离线扫一个目录里所有贴片,统计解码不完整块与停止码分布。
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --tilescan <目录> [pixelSize]");
                return 2;
            }

            return TileScan.Run(args[1], args.Length > 2 ? int.Parse(args[2]) : 2);
        }

        if (args.Length >= 1 && args[0] == "--tiletrace")
        {
            // 用法: rdpcheck --tiletrace <贴片.bin> <w> <h> [每像素字节数,默认2]
            // 离线逐 order 追踪一块交错 RLE 贴片,定位中途错位发生在哪条 order。
            if (args.Length < 4)
            {
                Console.Error.WriteLine("用法: rdpcheck --tiletrace <贴片.bin> <w> <h> [pixelSize]");
                return 2;
            }

            return TileTrace.Run(args[1], int.Parse(args[2]), int.Parse(args[3]),
                args.Length > 4 ? int.Parse(args[4]) : 2);
        }

        if (args.Length >= 1 && args[0] == "--plandump")
        {
            // 用法: rdpcheck --plandump <抓包文件> <贴片序号>
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --plandump <文件> <序号>");
                return 2;
            }

            return PlanarDump.Run(args[1], int.Parse(args[2]));
        }

        if (args.Length >= 1 && args[0] == "--stats")
        {
            // 用法: rdpcheck --stats <抓包文件> <w> <h>
            if (args.Length < 4)
            {
                Console.Error.WriteLine("用法: rdpcheck --stats <文件> <w> <h>");
                return 2;
            }

            return PixelStats.Run(args[1], int.Parse(args[2]), int.Parse(args[3]));
        }

        if (args.Length >= 1 && args[0] == "--biganalysis")
        {
            // 用法: rdpcheck --biganalysis <抓包文件> <输出目录>
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --biganalysis <文件> <dir>");
                return 2;
            }

            return BigTileAnalysis.Run(args[1], args[2]);
        }

        if (args.Length >= 1 && args[0] == "--verify")
        {
            // 用法: rdpcheck --verify <抓包文件> <w> <h> <输出目录>
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --verify <文件> <w> <h> <dir>");
                return 2;
            }

            return VerifyHypothesis.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4]);
        }

        if (args.Length >= 1 && args[0] == "--brute")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --brute <码流文件>");
                return 2;
            }

            return BruteForce.Run(args[1]);
        }

        if (args.Length >= 1 && args[0] == "--offcap")
        {
            // 用法: rdpcheck --offcap <抓包文件> <w> <h> <输出目录>
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --offcap <文件> <w> <h> <dir>");
                return 2;
            }

            return OfflineCapture.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4]);
        }

        if (args.Length >= 1 && args[0] == "--capture")
        {
            // 用法: rdpcheck --capture <host> <port> <user> <password> <w> <h> <文件> [秒]
            if (args.Length < 8)
            {
                Console.Error.WriteLine("用法: rdpcheck --capture <host> <port> <user> <password> <w> <h> <文件> [秒]");
                return 2;
            }

            var seconds = args.Length > 8 ? int.Parse(args[8]) : 15;
            return Capture.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7], seconds);
        }

        if (args.Length >= 1 && args[0] == "--variants")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --variants <码流文件>");
                return 2;
            }

            return VariantSearch.Run(args[1]);
        }

        if (args.Length >= 1 && args[0] == "--offline")
        {
            // 用法: rdpcheck --offline <TS_BITMAP_DATA 文件> <w> <h> <输出目录>
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --offline <文件> <w> <h> <dir>");
                return 2;
            }

            return OfflineCompose.Run(args[1], int.Parse(args[2]), int.Parse(args[3]), args[4]);
        }

        if (args.Length >= 1 && args[0] == "--bigonly")
        {
            // 用法: rdpcheck --bigonly <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --bigonly <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return BigTilesOnly.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--unknownscan")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --unknownscan <码流文件>");
                return 2;
            }

            return UnknownCodeScan.Run(args[1]);
        }

        if (args.Length >= 1 && args[0] =="--partial")
        {
            // 用法: rdpcheck --partial <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --partial <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return PartialTileDump.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--pxsize")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --pxsize <码流文件>");
                return 2;
            }

            return PixelSizeSearch.Run(args[1]);
        }

        if (args.Length >= 1 && args[0] == "--fragment")
        {
            // 用法: rdpcheck --fragment <host> <port> <user> <password> <w> <h>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --fragment <host> <port> <user> <password> <w> <h>");
                return 2;
            }

            return FragmentScan.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]));
        }

        if (args.Length >= 1 && args[0] == "--codec")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --codec <码流文件>");
                return 2;
            }

            return CodecSearch.Run(args[1]);
        }

        if (args.Length >= 1 && args[0] == "--crossdecode")
        {
            // 用法: rdpcheck --crossdecode <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --crossdecode <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return CrossDecode.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--entries")
        {
            // 用法: rdpcheck --entries <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --entries <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return EntryDump.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--biggest")
        {
            // 用法: rdpcheck --biggest <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --biggest <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return BiggestTile.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--ordertrace")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --ordertrace <码流文件> [w] [h]");
                return 2;
            }

            var w = args.Length > 2 ? int.Parse(args[2]) : 64;
            var h = args.Length > 3 ? int.Parse(args[3]) : 64;
            return OrderTrace.Run(args[1], w, h);
        }

        if (args.Length >= 1 && args[0] == "--stripcompare")
        {
            // 用法: rdpcheck --stripcompare <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --stripcompare <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return StripCompare.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--offsets")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --offsets <TS_BITMAP_DATA 文件> [width] [height]");
                return 2;
            }

            var w = args.Length > 2 ? int.Parse(args[2]) : 64;
            var h = args.Length > 3 ? int.Parse(args[3]) : 64;
            return OffsetScan.Run(args[1], w, h);
        }

        if (args.Length >= 1 && args[0] == "--survey")
        {
            // 用法: rdpcheck --survey <host> <port> <user> <password> <w> <h> <dir>
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --survey <host> <port> <user> <password> <w> <h> <dir>");
                return 2;
            }

            return TileSurvey.Run(args[1], int.Parse(args[2]), args[3], args[4],
                int.Parse(args[5]), int.Parse(args[6]), args[7]);
        }

        if (args.Length >= 1 && args[0] == "--align")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --align <码流文件>");
                return 2;
            }

            return AlignmentScan.Run(args[1], 64, 64);
        }

        if (args.Length >= 1 && args[0] == "--tiles")
        {
            // 用法: rdpcheck --tiles <host> <port> <user> <password|-> <w> <h> <dir> [秒] [区域x y w h] [最多块数]
            if (args.Length < 7)
            {
                Console.Error.WriteLine("用法: rdpcheck --tiles <host> <port> <user> <password|-> <w> <h> <dir> [秒] [区域x y w h] [最多块数]");
                return 2;
            }

            var tileUser = args[3];
            var tilePassword = args[4];
            if (tilePassword == "-")
            {
                if (!StoredCredential.TryGet(args[1], out var storedTileUser, out var storedTilePassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号口令。");
                    return 2;
                }

                if (string.IsNullOrEmpty(tileUser))
                    tileUser = storedTileUser;
                tilePassword = storedTilePassword;
            }

            var tileSeconds = args.Length > 8 ? int.Parse(args[8]) : 20;
            (int, int, int, int)? tileRegion = args.Length > 12
                ? (int.Parse(args[9]), int.Parse(args[10]), int.Parse(args[11]), int.Parse(args[12]))
                : null;
            var tileLimit = args.Length > 13 ? int.Parse(args[13]) : 8;

            return TileDump.Run(args[1], int.Parse(args[2]), tileUser, tilePassword,
                int.Parse(args[5]), int.Parse(args[6]), args[7],
                tileSeconds, tileRegion, tileLimit);
        }

        if (args.Length >= 1 && args[0] == "--twice")
        {
            // 用法: rdpcheck --twice <host> <port> <user> <password|-> [w] [h] [保持秒]
            // 同进程「连上→关掉→再连」,专门复现 TLS 会话恢复引起的二次连接解密失败。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --twice <host> <port> <user> <password|-> [w] [h] [保持秒]");
                return 2;
            }

            var twiceUser = args[3];
            var twicePassword = args[4];
            if (twicePassword == "-")
            {
                if (!StoredCredential.TryGet(args[1], out var twUser, out var twPass))
                {
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号口令。");
                    return 2;
                }

                if (string.IsNullOrEmpty(twiceUser))
                    twiceUser = twUser;
                twicePassword = twPass;
            }

            return Twice.Run(args[1], int.Parse(args[2]), twiceUser, twicePassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 3);
        }

        if (args.Length >= 1 && args[0] == "--ptrdump")
        {
            // 用法: rdpcheck --ptrdump <host> <port> <user> <password|-> [w] [h] <输出目录> [秒]
            // 抓 FastPath 指针更新(0x5~0xC)的原始字节,给光标解码器钉死载荷格式。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --ptrdump <host> <port> <user> <password|-> [w] [h] <dir> [秒]");
                return 2;
            }

            var ptrUser = args[3];
            var ptrPassword = args[4];
            if (ptrPassword == "-")
            {
                if (!StoredCredential.TryGet(args[1], out var puUser, out var puPass))
                {
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号口令。");
                    return 2;
                }

                if (string.IsNullOrEmpty(ptrUser))
                    ptrUser = puUser;
                ptrPassword = puPass;
            }

            return PointerDump.Run(args[1], int.Parse(args[2]), ptrUser, ptrPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? args[7] : "artifacts/ptr",
                args.Length > 8 ? int.Parse(args[8]) : 6);
        }

        if (args.Length >= 1 && args[0] == "--ptrdecode")
        {
            // 用法: rdpcheck --ptrdecode <ptr_X_N.bin> <输出.png>
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --ptrdecode <bin> <png>");
                return 2;
            }

            return PointerDump.Decode(args[1], args[2]);
        }

        if (args.Length >= 1 && args[0] == "--resize")
        {
            // 用法: rdpcheck --resize <host> <port> <user> <password> [w1] [h1] [w2] [h2] [输出目录]
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --resize <host> <port> <user> <password> [w1] [h1] [w2] [h2] [dir]");
                return 2;
            }

            var w1 = args.Length > 5 ? int.Parse(args[5]) : 1280;
            var h1 = args.Length > 6 ? int.Parse(args[6]) : 800;
            var w2 = args.Length > 7 ? int.Parse(args[7]) : 1024;
            var h2 = args.Length > 8 ? int.Parse(args[8]) : 768;
            var dir = args.Length > 9 ? args[9] : "artifacts/resize";
            Directory.CreateDirectory(dir);
            return ResizeRepro.Run(args[1], int.Parse(args[2]), args[3], args[4], w1, h1, w2, h2, dir);
        }

        if (args.Length >= 1 && args[0] == "--input")
        {
            // 用法: rdpcheck --input <host> <port> <user> <password> [宽] [高] [输出PNG]
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --input <host> <port> <user> <password> [宽] [高] [输出PNG]");
                return 2;
            }

            var inputWidth = args.Length > 5 ? int.Parse(args[5]) : 1024;
            var inputHeight = args.Length > 6 ? int.Parse(args[6]) : 768;
            var inputPng = args.Length > 7 ? args[7] : "input-loop.png";
            return InputLoop.Run(args[1], int.Parse(args[2]), args[3], args[4], inputWidth, inputHeight, inputPng);
        }

        if (args.Length >= 1 && args[0] == "--lock")
        {
            // 用法: rdpcheck --lock <host> <port> <user> <password>  —— 连上后发 Win+L 把远端锁屏。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --lock <host> <port> <user> <password>");
                return 2;
            }

            return LockWorkstation.Run(args[1], int.Parse(args[2]), args[3], args[4]);
        }

        if (args.Length >= 1 && args[0] == "--selfcheck")
        {
            return SelfCheck.Run();
        }

        if (args.Length >= 1 && args[0] == "--sspi")
        {
            // 用法: rdpcheck --sspi <user> <password> [domain]
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --sspi <user> <password> [domain]");
                return 2;
            }

            return RdpProbe.SspiOracle.Run(args[1], args[2], args.Length > 3 ? args[3] : "");
        }

        if (args.Length >= 1 && args[0] == "--ntlm-check")
        {
            // 用法: rdpcheck --ntlm-check <user> <password> [domain] [spn]
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --ntlm-check <user> <password> [domain] [spn]");
                return 2;
            }

            var domain = args.Length > 3 ? args[3] : "";
            var spn = args.Length > 4 ? args[4] : "TERMSRV/198.51.100.59";
            return NtlmOracle.Check(args[1], domain, args[2], spn);
        }

        if (args.Length >= 1 && args[0] == "--showpass")
        {
            if (args.Length < 2)
            {
                Console.Error.WriteLine("用法: rdpcheck --showpass <host>");
                return 2;
            }

            if (!StoredCredential.TryGet(args[1], out var u, out var p))
            {
                Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号口令。");
                return 1;
            }

            Console.WriteLine($"host={args[1]}");
            Console.WriteLine($"user={u}");
            Console.WriteLine($"password={p}");
            Console.WriteLine($"passwordLength={p.Length}");
            return 0;
        }

        if (args.Length < 4)
        {
            Console.Error.WriteLine("用法: rdpcheck <host> <port> <user> <password> [宽] [高] [输出PNG] [等待秒]");
            Console.Error.WriteLine("例:   rdpcheck 198.51.100.59 3389 administrator 密码 1024 768 out.png 20");
            Console.Error.WriteLine("口令填 - 则从设备清单取本机已存的那份。");
            return 2;
        }

        var host = args[0];
        var port = int.Parse(args[1]);
        var user = args[2];
        var password = args[3];

        // 口令传 "-" 时,去设备清单里取本机已存的那份(DPAPI 解密,仅当前用户可用)。
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号口令,请直接给出口令。");
                return 2;
            }

            if (string.IsNullOrEmpty(user))
                user = storedUser;

            password = storedPassword;
            Console.WriteLine($"已从设备清单取到 {host} 的账号 {user}");
        }

        var width = args.Length > 4 ? int.Parse(args[4]) : 1024;
        var height = args.Length > 5 ? int.Parse(args[5]) : 768;
        var pngPath = args.Length > 6 ? args[6] : "rdpcheck.png";
        var waitSeconds = args.Length > 7 ? int.Parse(args[7]) : 20;

        // 可选第 9 个参数:钉死请求的安全层,用来验证服务端到底强制哪一种。
        // "tls" = 只请求纯 TLS;"hybrid" = 只请求 CredSSP(Hybrid 0x02);
        // "hybridex" = 只请求 HybridEx(0x08)。
        var requested = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx;
        if (args.Length > 8)
        {
            requested = args[8] switch
            {
                "tls" => RdpProtocol.Tls,
                "hybrid" => RdpProtocol.Hybrid,
                "hybridex" => RdpProtocol.HybridEx,
                _ => requested,
            };

            Console.WriteLine($"只请求: {requested}");
        }

        // 帧缓冲:服务端只发改动区域,这里自己按脏矩形更新,最后才能拼出整幅画面。
        var canvas = new Canvas();
        var frameCount = 0;
        var firstFrameAt = DateTime.MinValue;
        var lastFrameAt = DateTime.MinValue;

        using var client = RdpClient.Connect(
            host, port, user, password,
            line => Console.WriteLine($"  {line}"),
            width: width,
            height: height,
            requestedProtocols: requested);

        client.TraceBitmaps = true;

        client.Frame += frame =>
        {
            frameCount++;
            var now = DateTime.UtcNow;
            if (firstFrameAt == DateTime.MinValue)
            {
                firstFrameAt = now;
                Console.WriteLine($"★ 首帧已到({frame.ScreenWidth}x{frame.ScreenHeight})");
            }

            lastFrameAt = now;
            canvas.Apply(frame);
        };

        client.Status += text => Console.WriteLine($"  [状态] {text}");
        client.Closed += code => Console.WriteLine($"  [已关闭] {code}");

        // 等画面稳定:收到帧后多等一会,让后续的增量更新也进来。
        var deadline = DateTime.UtcNow.AddSeconds(waitSeconds);
        while (DateTime.UtcNow < deadline)
        {
            Thread.Sleep(200);
            // 连续 3 秒没有新帧就认为画面已经稳定,不用死等满。
            if (lastFrameAt != DateTime.MinValue && (DateTime.UtcNow - lastFrameAt).TotalSeconds >= 3)
                break;
        }

        Console.WriteLine();
        Console.WriteLine($"共收到 {frameCount} 帧,画布 {canvas.Width}x{canvas.Height}");

        if (canvas.Width == 0)
        {
            Console.WriteLine("没有收到任何画面数据 —— 会话建起来了但没有图像。");
            return 1;
        }

        RdpProbe.PngWriter.SaveBgra(pngPath, canvas.Width, canvas.Height, canvas.Pixels);
        var nonBlack = canvas.CountNonBlack();
        var ratio = canvas.Width * canvas.Height == 0 ? 0 : nonBlack / (double)(canvas.Width * canvas.Height);
        Console.WriteLine($"非黑像素 {ratio:P1}");
        Console.WriteLine($"画面已写出: {Path.GetFullPath(pngPath)}");
        return 0;
    }

    /// <summary>按脏矩形更新的画面缓冲。</summary>
    private sealed class Canvas
    {
        public int Width { get; private set; }
        public int Height { get; private set; }
        public byte[] Pixels { get; private set; } = [];

        public void Apply(RemoteFrame frame)
        {
            if (frame.Resized || frame.ScreenWidth != Width || frame.ScreenHeight != Height)
            {
                Width = frame.ScreenWidth;
                Height = frame.ScreenHeight;
                Pixels = new byte[Width * Height * 4];
            }

            if (frame.Block.Length == 0 || frame.Width == 0 || frame.Height == 0)
                return;

            // 服务端给的 Block 步长就是 Width*4,直接按行贴进整幅画布。
            var stride = frame.Width * 4;
            if (frame.Block.Length < stride * frame.Height)
                return;

            for (var row = 0; row < frame.Height; row++)
            {
                var dstY = frame.Y + row;
                if (dstY < 0 || dstY >= Height)
                    continue;

                var dst = dstY * Width * 4 + frame.X * 4;
                var src = row * stride;
                var copy = Math.Min(stride, Width * 4 - frame.X * 4);
                if (copy <= 0)
                    continue;

                Buffer.BlockCopy(frame.Block, src, Pixels, dst, copy);
            }
        }

        public int CountNonBlack()
        {
            var count = 0;
            for (var i = 0; i < Pixels.Length; i += 4)
            {
                // BGRA:任一通道非零就算「有内容」。全黑画面说明没真正拿到桌面。
                if (Pixels[i] != 0 || Pixels[i + 1] != 0 || Pixels[i + 2] != 0)
                    count++;
            }

            return count;
        }
    }
}
