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
        // 协议层已移入 Core:H.264 解码等能力经平台服务注册后才有实现。
        TalosDesk.PlatformSupport.PlatformBootstrap.Register();

        // --gfxparse <目录>:离线把一个 gfxdump 目录里落盘的 CA_PROGRESSIVE 报文拆开,
        // 不联网。用来验证 RdpGfxProgressive 的容器解析认不认得全服务端的字节。
        if (args.Length >= 2 && args[0] == "--gfxparse")
            return GfxParse.Run(args[1]);

        // --gfxrender <目录> [输出目录]:把首遍 tile 真的解成像素拼成 PNG。
        // 容器 → RLGR1 → 逆量化 → 逆 DWT → YCbCr→RGB 整条链路的终检。
        if (args.Length >= 2 && args[0] == "--gfxrender")
        {
            return GfxRender.Run(args[1], args.Length >= 3 ? args[2] : null);
        }

        // --progpass <抓包目录>:统计 CA_PROGRESSIVE 的渐进遍结构。
        // 回答「一帧里有几遍 tile、精化是同帧还是另起一帧」—— 决定客户端该怎么去重。
        if (args.Length >= 2 && args[0] == "--progpass")
            return ProgressivePass.Run(args[1]);

        // --progdepth <抓包目录>:测每块 tile 的位深演进 ——
        // 回答「服务端重发整屏时,是更清晰了还是打回模糊了」。
        if (args.Length >= 2 && args[0] == "--progdepth")
            return ProgressiveDepth.Run(args[1]);

        // --avcdump <host> <port> <user> <pass> [输出目录]:抓 H.264 码流落盘。
        // AVC444 的两视图合成必须对着真字节验 —— 规范那张插图说不清细节。
        if (args.Length >= 5 && args[0] == "--avcdump")
        {
            var outDir = args.Length >= 6 ? args[5] : Path.Combine(Path.GetTempPath(), "avcdump");
            return AvcDump.Run(args[1], int.Parse(args[2]), args[3], args[4], outDir);
        }

        // --avcanalyze <目录>:离线分析抓下来的 AVC444 码流结构。
        if (args.Length >= 2 && args[0] == "--avcanalyze")
            return AvcAnalyze.Run(args[1]);

        // --avcdecode <目录> [文件名片段]:离线解 AVC444 码流,定位是哪一步解不了。
        if (args.Length >= 2 && args[0] == "--avcdecode")
            return AvcDecode.Run(args[1], args.Length >= 3 ? args[2] : "000");

        // --avcsession <目录>:看 AVC444 各块的 NAL 类型分布,验证「P 帧要跨块会话」假设。
        if (args.Length >= 2 && args[0] == "--avcsession")
            return AvcSession.Run(args[1]);

        // --avcbench <目录>:测 AVC444v2 每一块的**本端处理耗时** ——
        // 回答「帧率低是服务端慢还是我们慢」。
        if (args.Length >= 2 && args[0] == "--avcbench")
            return AvcBench.Run(args[1]);

        // --avcdiag <目录>:逐块诊断 AVC444v2 解码流水线 ——
        // 硬解 vs 软解、第一帧出现在第几块、HRESULT 分布。
        if (args.Length >= 2 && args[0] == "--avcdiag")
            return AvcDiag.Run(args[1]);

        // --avcnals <目录>:扫全部块的 NAL 类型分布,找 IDR/SPS 在哪一块。
        if (args.Length >= 2 && args[0] == "--avcnals")
            return AvcNals.Run(args[1]);

        // --avclat <目录>:量「喂一帧后多久吐出这一帧」——
        // 分清是时间延迟(解码慢)还是块数延迟(攒批)。
        if (args.Length >= 2 && args[0] == "--avclat")
            return AvcLat.Run(args[1]);

        // --avcsps <目录>:打印 SPS 细节(chromaFormatIdc / profile / maxNumRefFrames)。
        if (args.Length >= 2 && args[0] == "--avcsps")
            return AvcSps.Run(args[1]);

        // --avcdrain <目录>:决定性实验 —— 输出延迟是时间型还是块数型。
        if (args.Length >= 2 && args[0] == "--avcdrain")
            return AvcDrain.Run(args[1]);

        // --avcpump <目录>:判定「前 22 块不出画面」是队列深度还是后台没被驱动。
        if (args.Length >= 2 && args[0] == "--avcpump")
            return AvcPump.Run(args[1]);

        // --avcdiag2 <码流目录> [输出目录] [块序号]:把一帧拆成 Y/U/V/RGB 四张图落盘,
        // 定位「噪点是哪一层带进来的」。
        if (args.Length >= 2 && args[0] == "--avcdiag2")
        {
            var outDir = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "avcdiag2");
            var block = args.Length >= 4 ? int.Parse(args[3]) : 0;
            return AvcDiag2.Run(args[1], outDir, block);
        }

        // --avcmf <码流目录> [输出目录]:隔离验证 MF 的 H.264 解码本身。
        if (args.Length >= 2 && args[0] == "--avcmf")
        {
            var outDir = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "avcmf");
            return AvcMf.Run(args[1], outDir);
        }

        // --avccontent <码流目录> [输出目录]:逐块看画面内容(Y 均值/最大/非零占比)。
        if (args.Length >= 2 && args[0] == "--avccontent")
        {
            var outDir = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "avccontent");
            return AvcContent.Run(args[1], outDir);
        }

        // --avcmis <码流目录> [输出目录] [块序号]:验证「码流画幅 vs destRect 尺寸」错配。
        if (args.Length >= 2 && args[0] == "--avcmis")
        {
            var outDir = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "avcmis");
            var block = args.Length >= 4 ? int.Parse(args[3]) : 42;
            return AvcMis.Run(args[1], outDir, block);
        }

        // --avclayout <码流目录> [输出目录] [块序号]:A/B 对照色度布局
        // (I420 平面 vs NV12 交错)。满屏彩色噪点的头号嫌疑。
        if (args.Length >= 2 && args[0] == "--avclayout")
        {
            var outDir = args.Length >= 3 ? args[2] : Path.Combine(Path.GetTempPath(), "avclayout");
            var block = args.Length >= 4 ? int.Parse(args[3]) : 0;
            return AvcLayout.Run(args[1], outDir, block);
        }

        // --avcshot <host> <port> <user> <pass> [秒] [输出目录] [宽] [高]:
        // 实机连一次,把最终画面落成 PNG —— 验收「画面对不对」的硬证据。
        if (args.Length >= 5 && args[0] == "--avcshot")
        {
            var outDir = args.Length >= 7 ? args[6] : Path.Combine(Path.GetTempPath(), "avcshot");
            var shotW = args.Length >= 8 ? int.Parse(args[7]) : 1460;
            var shotH = args.Length >= 9 ? int.Parse(args[8]) : 850;
            return AvcShot.Run(args[1], int.Parse(args[2]), args[3], args[4],
                args.Length >= 6 ? int.Parse(args[5]) : 12, outDir, shotW, shotH);
        }

        // --convbench2 [宽] [高]:对比 YUV444→BGRA 的几种实现(现状/无分支/定点乘法/AVX2)。
        //if (args.Length >= 1 && args[0] == "--convbench2")
        //    return AvcConvBench2.Run(
        //        args.Length >= 2 ? int.Parse(args[1]) : 1472,
        //        args.Length >= 3 ? int.Parse(args[2]) : 864);

        // --convbench [宽] [高]:把 YUV444→BGRA 拆成「分配」与「算术」分别计时。
        // 用来判断那 22ms 到底是 LOH 分配 / GC,还是像素算术本身。
        if (args.Length >= 1 && args[0] == "--convbench")
            return AvcConvBench.Run(
                args.Length >= 2 ? int.Parse(args[1]) : 1472,
                args.Length >= 3 ? int.Parse(args[2]) : 864);

        // --pngstats <png...>:给任意 PNG 算「噪点指纹」,用于 A/B 对比。
        if (args.Length >= 2 && args[0] == "--pngstats")
            return PngStats.Run(args[1..]);

        // --avcmatch <图A> <图B> [宽度]:逐像素相关性对比 ——
        // 回答「我们的解码结果和系统自带远程桌面渲染的是不是同一幅画面」。
        if (args.Length >= 3 && args[0] == "--avcmatch")
            return AvcMatch.Run(args[1], args[2], args.Length >= 4 ? int.Parse(args[3]) : 1460);

        // --framerate <host> <port> <user> <pass> [秒] [avc]:固定窗口逐秒统计帧率。
        // 用来做「GFX 渐进路径 vs 旧位图路径」的严格对照 ——
        // 退出条件只看时间,不看「有没有新帧」(否则两条路径的退出时机不同,没法比)。
        if (args.Length >= 5 && args[0] == "--framerate")
        {
            var seconds = args.Length >= 6 ? int.Parse(args[5]) : 20;
            var mode = args.Length >= 7 ? args[6] : "default";
            return FrameRate.Run(args[1], int.Parse(args[2]), args[3], args[4], seconds, mode);
        }

        // --gfxmotion <host> <port> <user> <pass> [秒] [宽] [高]:
        // 让远端屏幕真的持续变化(Win+R 起一个不停打行的控制台),再量帧率。
        // 远端静止时量到的只是「屏幕有多静」,量不出管线上限。
        if (args.Length >= 5 && args[0] == "--gfxmotion")
        {
            var seconds = args.Length >= 6 ? int.Parse(args[5]) : 20;
            var motionWidth = args.Length >= 7 ? int.Parse(args[6]) : 1280;
            var motionHeight = args.Length >= 8 ? int.Parse(args[7]) : 720;
            return GfxMotion.Run(args[1], int.Parse(args[2]), args[3], args[4], seconds, motionWidth, motionHeight);
        }

        // gfx:声明 DYNVC_GFX,接受 Graphics 通道,回一遭能力集,再把服务端发来的
        // RDP8 压缩报文解开、逐条报出 GFX 命令和 codecID —— 回答「到底发不发 H.264」。
        //
        // 必须排在任何 RdpDiagnostics 访问之前:earlyCapabilityFlags 的覆盖值是
        // 静态初始化时从环境变量读的,而下面的 nopers 那批就会触发初始化。
        if (Array.IndexOf(args, "gfx") > 0 || Array.IndexOf(args, "gfxavc") > 0 ||
            Array.IndexOf(args, "gfxavc0") > 0 || Array.IndexOf(args, "gfxdump") > 0)
        {
            Environment.SetEnvironmentVariable("TALOS_CS_EARLY_FLAGS", "0143");
            RdpDiagnostics.GfxProbe = true;

            // gfxavc / gfxavc0:单变量对照 —— 只报 8.1 + 10.2 两档,
            // 前者声明 AVC420_ENABLED,后者 flags=0(看「服务端装死」到底因为哪一个)。
            RdpGfxProbe.AdvertiseAvc = Array.IndexOf(args, "gfxavc") > 0 ||
                Array.IndexOf(args, "gfxavc0") > 0;
            if (Array.IndexOf(args, "gfxavc0") > 0)
                RdpGfxProbe.AvcFlags = 0;

            // gfxdump:能力集走默认那两档(8.0 + 10.4,10.4 档置 AVC_THINCLIENT=0x40),
            // 但把服务端发来的每条 GFX 报文
            // 拆完信封、解完 RDP8 之后原样写成 gfxdump\msg-NNNN.bin,
            // 给 CA_PROGRESSIVE 解码器的离线实验当 golden 数据。
            if (Array.IndexOf(args, "gfxdump") > 0)
            {
                RdpGfxProbe.DumpDirectory = Path.Combine(Directory.GetCurrentDirectory(), "gfxdump");
                Console.WriteLine($"gfxdump:明文报文落盘到 {RdpGfxProbe.DumpDirectory}");
            }

            Console.WriteLine("gfx:earlyCapabilityFlags=0x0143(加 DYNVC_GFX)," +
                "接受 Graphics 通道,报" +
                (RdpGfxProbe.AdvertiseAvc
                    ? $"8.1 + 10.2 两档能力,flags=0x{RdpGfxProbe.AvcFlags:X}。"
                    : "8.0 + 10.4 两档能力,10.4 档 flags=0x40(AVC_THINCLIENT)。"));
        }

        // 全局诊断标记:nopers = 抹掉 PERSISTENT,noenc = 抹掉 ENCRYPT_RDP。
        // 放最前面是因为 --desk 和 --clipidle 两条路都要能用同一个标记做 A/B。
        if (Array.IndexOf(args, "nopers") > 0)
        {
            RdpDiagnostics.CliprdrDropPersistent = true;
            Console.WriteLine("nopers:cliprdr 通道选项抹掉 PERSISTENT,按 0xC0800000 声明。");
        }

        if (Array.IndexOf(args, "noenc") > 0)
        {
            RdpDiagnostics.CliprdrDropEncrypt = true;
            Console.WriteLine("noenc:cliprdr 通道选项抹掉 ENCRYPT_RDP,按 0x80A00000 声明(跟 rdpdr 同类)。");
        }

        // rawopts:cliprdr 整条照抄 rdpdr 的 0x80800000。前面只抹过单独一位,剩下的
        // 差别位没排干净,这一发一次排完。
        if (Array.IndexOf(args, "rawopts") > 0)
        {
            RdpDiagnostics.CliprdrRdpdrOptions = true;
            Console.WriteLine("rawopts:cliprdr 通道选项照抄 rdpdr,按 0x80800000 声明。");
        }

        // mirror:能力集不报自己的 0x0E,原样镜像服务端的 0x3E。
        if (Array.IndexOf(args, "mirror") > 0)
        {
            RdpDiagnostics.CliprdrMirrorServerCaps = true;
            Console.WriteLine("mirror:本端能力集 generalFlags 镜像服务端。 ");
        }

        // wildcapsresp:把「能力集收尾应答」那条非规范报文(0x0010)塞回通道,复现历史症状。
        // 规范 msgType 表止于 0x000B,本端默认已不再发它。
        if (Array.IndexOf(args, "wildcapsresp") > 0)
        {
            RdpDiagnostics.CliprdrSendWildCapsResponse = true;
            Console.WriteLine("wildcapsresp:收到服务端能力集后回一条非规范的 0x0010。");
        }

        // latecaps:本端能力集回到「等 Monitor Ready 才报」的老摆法,与默认的抢先报做 A/B。
        if (Array.IndexOf(args, "latecaps") > 0)
        {
            RdpDiagnostics.CliprdrLateCaps = true;
            Console.WriteLine("latecaps:会话就绪时不报本端能力集,等 Monitor Ready。");
        }

        // nodrop:本端格式表里不报「首选放置效果」。A/B 用:看远端到底是因为少了
        // 这一条才把文件清单要了 70 遍,还是因为别的。
        if (Array.IndexOf(args, "nodrop") > 0)
        {
            RdpDiagnostics.ClipOfferDropEffect = false;
            Console.WriteLine("nodrop:本端格式表不报 Preferred DropEffect。");
        }

        if (args.Length >= 1 && args[0] == "--secprobe")
        {
            // 用法: rdpcheck --secprobe <host> <port>
            // 中间人代理能不能在客户端侧收到明文,全看服务端允不允许只走 TLS(不强制 NLA)。
            // 手写 X.224 + GCC 会被服务端直接 RST(实测),所以用我们自己那套已能正常协商的
            // 报文,按单一协议逐个试,看服务端分别选什么。
            if (args.Length < 3)
            {
                Console.Error.WriteLine("用法: rdpcheck --secprobe <host> [port]");
                return 2;
            }

            var probeHost = args[1];
            var probePort = args.Length > 2 ? int.Parse(args[2]) : 3389;
            var matrix = new (string Label, RdpProtocol Want)[]
            {
                ("仅 TLS(无 NLA)", RdpProtocol.Tls),
                ("仅 HYBRID(NLA)", RdpProtocol.Hybrid),
                ("TLS+HYBRID", RdpProtocol.Tls | RdpProtocol.Hybrid),
            };
            foreach (var (label, want) in matrix)
            {
                try
                {
                    using var conn = RdpConnection.Connect(new RdpConnectOptions
                    {
                        Host = probeHost,
                        Port = probePort,
                        RequestedProtocols = want,
                        TimeoutSeconds = 8,
                        Log = _ => { },
                    });
                    Console.WriteLine($"请求 {(int)want:X}({label}) → 服务端选择 " +
                        $"{RdpNegotiation.Describe(conn.Result.Protocol)} " +
                        $"raw=0x{conn.Result.SelectedProtocolRaw:X} 证书 SHA256={conn.CertificateSha256}");
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"请求 {(int)want:X}({label}) → 失败:{ex.Message.Split('\n')[0]}");
                }
            }

            return 0;
        }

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
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号密码。");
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
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号密码。");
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
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号密码。");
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

            // 密码给 - 时从设备清单取已存的那份,不让它出现在命令行里。
            var resizeUser = args[3];
            var resizePassword = args[4];
            if (resizeUser == "-" || resizePassword == "-")
            {
                if (!StoredCredential.TryGet(args[1], out var storedUser, out var storedPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号密码。");
                    return 2;
                }

                if (string.IsNullOrEmpty(resizeUser) || resizeUser == "-")
                    resizeUser = storedUser;
                resizePassword = storedPassword;
            }

            return ResizeRepro.Run(args[1], int.Parse(args[2]), resizeUser, resizePassword, w1, h1, w2, h2, dir);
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

        if (args.Length >= 1 && args[0] == "--clip")
        {
            // 用法: rdpcheck --clip <host> <port> <user> <password> [每步等待秒] [截图前缀]
            //   —— 剪贴板通道实机探针,两边各走一遍,结论只看通道日志。
            //   密码给 - 时从设备清单取已存的那份,不让它出现在命令行里。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --clip <host> <port> <user> <password> [等待秒] [截图前缀]");
                return 2;
            }

            var clipHost = args[1];
            var clipUser = args[3];
            var clipPassword = args[4];
            if (clipPassword == "-")
            {
                if (!StoredCredential.TryGet(clipHost, out var clipStoredUser, out var clipStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {clipHost} 的账号密码。");
                    return 2;
                }

                if (string.IsNullOrEmpty(clipUser) || clipUser == "-")
                    clipUser = clipStoredUser;
                clipPassword = clipStoredPassword;
            }

            var step = args.Length > 5 ? int.Parse(args[5]) : 4;
            var shotPrefix = args.Length > 6 ? args[6] : "clip";
            // 第 7 个参数给 restart 时,先把远端的 rdpclip 杀一遍再拉起来 ——
            // 用来分清「服务端剪贴板进程挂了」和「我们发的报文它没收」。
            var restart = args.Length > 7 && args[7] == "restart";
            return ClipboardProbe.Run(clipHost, int.Parse(args[2]), clipUser, clipPassword,
                step, shotPrefix, restart);
        }

        if (args.Length >= 1 && args[0] == "--fileclip")
        {
            // 用法: rdpcheck --fileclip <host> <port> <user> <password> [等待秒] [截图前缀]
            //   —— 文件剪贴板实机探针:本机→远端(桌面粘文件)、远端→本机(桌面复制再取回、逐字节比)。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --fileclip <host> <port> <user> <password> [等待秒] [截图前缀]");
                return 2;
            }

            var fileHost = args[1];
            var fileUser = args[3];
            var filePassword = args[4];
            if (filePassword == "-")
            {
                if (!StoredCredential.TryGet(fileHost, out var fileStoredUser, out var fileStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {fileHost} 的账号密码。");
                    return 2;
                }

                if (string.IsNullOrEmpty(fileUser) || fileUser == "-")
                    fileUser = fileStoredUser;
                filePassword = fileStoredPassword;
            }

            return FileClipProbe.Run(fileHost, int.Parse(args[2]), fileUser, filePassword,
                args.Length > 5 ? int.Parse(args[5]) : 4,
                args.Length > 6 ? args[6] : "fileclip");
        }

        if (args.Length >= 1 && args[0] == "--present")
        {
            // 用法: rdpcheck --present <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 走真实的 RemotePane 渲染路径,量「上屏次数 vs 贴片数」,
            //      确认贴片被合并成了整块上屏(而不是一块块爬)。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --present <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var presentHost = args[1];
            var presentUser = args[3];
            var presentPassword = args[4];
            if (presentPassword == "-")
            {
                if (!StoredCredential.TryGet(presentHost, out var presentStoredUser, out var presentStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {presentHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(presentUser) || presentUser == "-")
                    presentUser = presentStoredUser;
                presentPassword = presentStoredPassword;
            }

            return PresentProbe.Run(presentHost, int.Parse(args[2]), presentUser, presentPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 6);
        }

        if (args.Length >= 1 && args[0] == "--present2")
        {
            // 用法: rdpcheck --present2 <host> <port> <user> <password> [宽] [高] [秒] [gfx|bitmap]
            //   —— --present 的加强版:能显式指定走哪条渲染路径,并落一张截图。
            //
            //   为什么需要它:GFX 开关原本只认环境变量 TALOS_GFX_OFF,
            //   而同一台机器上反复跑对照时,上一个命令残留的环境变量会毒化
            //   下一个命令(上一次就因此把「服务端放弃 GFX」误判成了
            //   「报 AVC 会让服务端退回位图」)。参数化就没有这个坑。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --present2 <host> <port> <user> <password> [宽] [高] [秒] [gfx|bitmap]");
                return 2;
            }

            var p2Host = args[1];
            var p2User = args[3];
            var p2Password = args[4];
            if (p2Password == "-")
            {
                if (!StoredCredential.TryGet(p2Host, out var p2StoredUser, out var p2StoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {p2Host} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(p2User) || p2User == "-")
                    p2User = p2StoredUser;
                p2Password = p2StoredPassword;
            }

            var p2Path = args.Length > 8 ? args[8] : "gfx";
            var p2Shot = args.Length > 9 ? args[9] : null;
            return PresentProbe.Run(p2Host, int.Parse(args[2]), p2User, p2Password,
                args.Length > 5 ? int.Parse(args[5]) : 1460,
                args.Length > 6 ? int.Parse(args[6]) : 850,
                args.Length > 7 ? int.Parse(args[7]) : 8,
                p2Path,
                p2Shot);
        }

        if (args.Length >= 1 && args[0] == "--tileprobe")
        {
            // 用法: rdpcheck --tileprobe <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 量首屏贴片的粒度与到达节奏,定位「一块一块渲染」和「顿」的来源。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --tileprobe <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var tileHost = args[1];
            var tileUser = args[3];
            var tilePassword = args[4];
            if (tilePassword == "-")
            {
                if (!StoredCredential.TryGet(tileHost, out var tileStoredUser, out var tileStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {tileHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(tileUser) || tileUser == "-")
                    tileUser = tileStoredUser;
                tilePassword = tileStoredPassword;
            }

            return TileProbe.Run(tileHost, int.Parse(args[2]), tileUser, tilePassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 6);
        }

        if (args.Length >= 1 && args[0] == "--updates")
        {
            // 用法: rdpcheck --updates <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 列出服务端发来的所有更新类型,找「这屏画完了」的确定性信号。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --updates <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var utHost = args[1];
            var utUser = args[3];
            var utPassword = args[4];
            if (utPassword == "-")
            {
                if (!StoredCredential.TryGet(utHost, out var utStoredUser, out var utStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {utHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(utUser) || utUser == "-")
                    utUser = utStoredUser;
                utPassword = utStoredPassword;
            }

            return UpdateTimeline.Run(utHost, int.Parse(args[2]), utUser, utPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 8);
        }

        if (args.Length >= 1 && args[0] == "--alphatile")
        {
            // 用法: rdpcheck --alphatile <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 对比占位块和真内容的 alpha 平面,看能不能用 alpha 区分。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --alphatile <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var atHost = args[1];
            var atUser = args[3];
            var atPassword = args[4];
            if (atPassword == "-")
            {
                if (!StoredCredential.TryGet(atHost, out var atStoredUser, out var atStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {atHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(atUser) || atUser == "-")
                    atUser = atStoredUser;
                atPassword = atStoredPassword;
            }

            return AlphaTile.Run(atHost, int.Parse(args[2]), atUser, atPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 8);
        }

        if (args.Length >= 1 && args[0] == "--tiletimeline")
        {
            // 用法: rdpcheck --tiletimeline <host> <port> <user> <password> [宽] [高] [秒] [csv]
            //   —— 逐贴片时间线(含纯色/内容分类),用来定首屏静默期参数。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --tiletimeline <host> <port> <user> <password> [宽] [高] [秒] [csv]");
                return 2;
            }

            var tlHost = args[1];
            var tlUser = args[3];
            var tlPassword = args[4];
            if (tlPassword == "-")
            {
                if (!StoredCredential.TryGet(tlHost, out var tlStoredUser, out var tlStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {tlHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(tlUser) || tlUser == "-")
                    tlUser = tlStoredUser;
                tlPassword = tlStoredPassword;
            }

            return TileTimeline.Run(tlHost, int.Parse(args[2]), tlUser, tlPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 10,
                args.Length > 8 ? args[8] : "timeline.csv");
        }

        if (args.Length >= 1 && args[0] == "--planarprobe")
        {
            // 用法: rdpcheck --planarprobe <host> <port> <user> <password> [宽] [高]
            //   —— 手工拆 RDP 6.0 平面编码的四个平面,验证平面边界和增量语义。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --planarprobe <host> <port> <user> <password> [宽] [高]");
                return 2;
            }

            var ppHost = args[1];
            var ppUser = args[3];
            var ppPassword = args[4];
            if (ppPassword == "-")
            {
                if (!StoredCredential.TryGet(ppHost, out var ppStoredUser, out var ppStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {ppHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(ppUser) || ppUser == "-")
                    ppUser = ppStoredUser;
                ppPassword = ppStoredPassword;
            }

            return PlanarProbe.Run(ppHost, int.Parse(args[2]), ppUser, ppPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810);
        }

        if (args.Length >= 1 && args[0] == "--tileaudit")
        {
            // 用法: rdpcheck --tileaudit <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 逐矩形审计:找出「解成一整片纯色」的贴片(画面被它铺满,真内容再盖回来)。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --tileaudit <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var auditHost = args[1];
            var auditUser = args[3];
            var auditPassword = args[4];
            if (auditPassword == "-")
            {
                if (!StoredCredential.TryGet(auditHost, out var auditStoredUser, out var auditStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {auditHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(auditUser) || auditUser == "-")
                    auditUser = auditStoredUser;
                auditPassword = auditStoredPassword;
            }

            return TileAudit.Run(auditHost, int.Parse(args[2]), auditUser, auditPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 8);
        }

        if (args.Length >= 1 && args[0] == "--framesnap")
        {
            // 用法: rdpcheck --framesnap <host> <port> <user> <password> [宽] [高] [秒] [输出目录]
            //   —— 抓 GUI 渲染路径每一帧的快照,统计「最大同色块占比」。
            //      一大片纯色就是用户说的「一块一块/中间态」,和协议层数据对照即可定位。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --framesnap <host> <port> <user> <password> [宽] [高] [秒] [输出目录]");
                return 2;
            }

            var snapHost = args[1];
            var snapUser = args[3];
            var snapPassword = args[4];
            if (snapPassword == "-")
            {
                if (!StoredCredential.TryGet(snapHost, out var snapStoredUser, out var snapStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {snapHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(snapUser) || snapUser == "-")
                    snapUser = snapStoredUser;
                snapPassword = snapStoredPassword;
            }

            return FrameSnap.Run(snapHost, int.Parse(args[2]), snapUser, snapPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1444,
                args.Length > 6 ? int.Parse(args[6]) : 810,
                args.Length > 7 ? int.Parse(args[7]) : 10,
                args.Length > 8 ? args[8] : "snap");
        }

        if (args.Length >= 1 && args[0] == "--alphacheck")
        {
            // 验证:WPF 把 alpha=0 的 WriteableBitmap 渲染成什么颜色。
            // 用户截图里 74% 的像素是同一个 (0,91,158),真实远端桌面里 0 个。
            return AlphaCheck.Run();
        }

        if (args.Length >= 1 && args[0] == "--burstprobe")
        {
            // 用法: rdpcheck --burstprobe <host> <port> <user> <password> [宽] [高] [秒]
            //   —— 把首屏那 1.5 秒拆成「服务端发的」和「我们解的」两段,
            //      钉死瓶颈到底在哪一层(旧 TileProbe 用锁采样,结论自相矛盾不可信)。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --burstprobe <host> <port> <user> <password> [宽] [高] [秒]");
                return 2;
            }

            var burstHost = args[1];
            var burstUser = args[3];
            var burstPassword = args[4];
            if (burstPassword == "-")
            {
                if (!StoredCredential.TryGet(burstHost, out var burstStoredUser, out var burstStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {burstHost} 的账号密码。");
                    return 2;
                }
                if (string.IsNullOrEmpty(burstUser) || burstUser == "-")
                    burstUser = burstStoredUser;
                burstPassword = burstStoredPassword;
            }

            return BurstProbe.Run(burstHost, int.Parse(args[2]), burstUser, burstPassword,
                args.Length > 5 ? int.Parse(args[5]) : 1024,
                args.Length > 6 ? int.Parse(args[6]) : 768,
                args.Length > 7 ? int.Parse(args[7]) : 8);
        }

        if (args.Length >= 1 && args[0] == "--desk")
        {
            // 用法: rdpcheck --desk <host> <port> <user> <password> 动作...
            //   清远端桌面上那些抢焦点的模态框、顺手做一次 PrintScreen,都靠它。
            if (args.Length < 5)
            {
                Console.Error.WriteLine("用法: rdpcheck --desk <host> <port> <user> <password> [click:X,Y|key:NAME|type:文本|prnt|shot:a.png|sleep:ms]...");
                return 2;
            }

            var deskHost = args[1];
            var deskUser = args[3];
            var deskPassword = args[4];
            if (deskPassword == "-")
            {
                if (!StoredCredential.TryGet(deskHost, out var deskStoredUser, out var deskStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {deskHost} 的账号密码。");
                    return 2;
                }

                if (string.IsNullOrEmpty(deskUser) || deskUser == "-")
                    deskUser = deskStoredUser;
                deskPassword = deskStoredPassword;
            }

            return RemoteDesk.Run(deskHost, int.Parse(args[2]), deskUser, deskPassword,
                args.Length > 5 ? args[5..] : Array.Empty<string>());
        }

        if (args.Length >= 1 && args[0] == "--clipidle")
        {
            // 用法: rdpcheck --clipidle <host> <port> <user> <password> <静置秒> [本机标记] [ping]
            //   —— A/B 对照用的静置监听:连上后不碰界面,只把通道报文连时间戳记下来。
            //   密码给 - 时从设备清单取,标记给了就先报本机格式表;
            //   末位给 ping 就在最后发一条 FORMAT_DATA_REQUEST 当主动探针(对端必有回应)。
            if (args.Length < 6)
            {
                Console.Error.WriteLine("用法: rdpcheck --clipidle <host> <port> <user> <password> <静置秒> [本机标记] [ping]");
                return 2;
            }

            var idleHost = args[1];
            var idleUser = args[3];
            var idlePassword = args[4];
            if (idlePassword == "-")
            {
                if (!StoredCredential.TryGet(idleHost, out var idleStoredUser, out var idleStoredPassword))
                {
                    Console.Error.WriteLine($"设备清单里没有 {idleHost} 的账号密码。");
                    return 2;
                }

                if (string.IsNullOrEmpty(idleUser) || idleUser == "-")
                    idleUser = idleStoredUser;
                idlePassword = idleStoredPassword;
            }

            // 开关词(ping/mute/short/notemp/burst N/single:/sec:)可以任意次序摆,
            // 剩下第一个不像开关的词就是本机标记 —— 早先标记只能占第 7 位,和 notemp/ping
            // 抢位子,导致「带内容的格式表 + 跳过临时目录」这种组合打不出来。
            // PowerShell 传空串会被吞掉,所以别指望 "" 占位。
            string? idleOffer = null;
            var idlePing = false;
            for (var i = 6; i < args.Length; i++)
            {
                if (args[i] == "ping")
                {
                    idlePing = true;
                    continue;
                }

                if (args[i] == "mute" || args[i] == "short" || args[i] == "notemp" || args[i] == "prnt"
                    || args[i] == "nopers" || args[i] == "noenc" || args[i] == "rawopts" || args[i] == "mirror")
                    continue;

                if (args[i] == "burst")
                {
                    i++;   // 后面的条数不是标记
                    continue;
                }

                if (args[i].StartsWith("single:", StringComparison.Ordinal) ||
                    args[i].StartsWith("sec:", StringComparison.Ordinal))
                    continue;

                idleOffer ??= args[i];
            }
            var idleMute = Array.IndexOf(args, "mute") > 0;
            var idleShort = Array.IndexOf(args, "short") > 0;
            var idleNoTemp = Array.IndexOf(args, "notemp") > 0;
            // prnt:连上后往远端按 PrintScreen,拿「远端剪贴板自己变了」去逼服务端推格式表。
            var idlePrnt = Array.IndexOf(args, "prnt") > 0;
            // burst 后面可以跟条数,不跟就是 200 —— 只用来放大服务端进程的 I/O 读计数。
            var idleBurst = 0;
            var burstAt = Array.IndexOf(args, "burst");
            if (burstAt > 0)
                idleBurst = args.Length > burstAt + 1 && int.TryParse(args[burstAt + 1], out var burstCount)
                    ? burstCount
                    : 200;

            // single:xxx —— 整场只发一条报文,用来逐条判定「哪一条让 rdpclip 失联」。
            string? idleSingle = null;
            foreach (var a in args)
            {
                if (a.StartsWith("single:", StringComparison.Ordinal))
                    idleSingle = a["single:".Length..];
            }

            // 安全层对照:钉死成纯 TLS 或 CredSSP,单独看这个变量的影响。
            string? idleSecurity = null;
            foreach (var a in args)
            {
                if (a.StartsWith("sec:", StringComparison.Ordinal))
                    idleSecurity = a[4..];
            }

            return ClipboardProbe.RunIdle(idleHost, int.Parse(args[2]), idleUser, idlePassword,
                int.Parse(args[5]), idleOffer, idlePing, idleMute, idleShort, idleNoTemp, idleBurst, idleSingle,
                idleSecurity, idlePrnt);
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
                Console.Error.WriteLine($"设备清单里没有 {args[1]} 的账号密码。");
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
            Console.Error.WriteLine("密码填 - 则从设备清单取本机已存的那份。");
            return 2;
        }

        var host = args[0];
        var port = int.Parse(args[1]);
        var user = args[2];
        var password = args[3];

        // 密码传 "-" 时,去设备清单里取本机已存的那份(DPAPI 解密,仅当前用户可用)。
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码,请直接给出密码。");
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

            // 像素可能来自会话的整幅帧缓冲(零拷贝),也可能是脏块本身 —— 口径收在 RemoteFrame 里。
            var source = frame.PixelSource;
            if (source.Length == 0 || frame.Width == 0 || frame.Height == 0)
                return;

            var stride = frame.PixelStride;
            if (source.Length < stride * frame.Height)
                return;

            for (var row = 0; row < frame.Height; row++)
            {
                var dstY = frame.Y + row;
                if (dstY < 0 || dstY >= Height)
                    continue;

                var dst = dstY * Width * 4 + frame.X * 4;
                var src = frame.PixelOffset + row * stride;
                var copy = Math.Min(frame.Width * 4, Width * 4 - frame.X * 4);
                if (copy <= 0)
                    continue;

                Buffer.BlockCopy(source, src, Pixels, dst, copy);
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
