using System;
using System.Collections.Generic;
using System.IO;
using TalosDesk.Platform;

namespace TalosDesk.Rdp;

/// <summary>
/// MS-RDPEGFX 能力协商的探针:拼一条 CAPS_ADVERTISE、认 CAPS_CONFIRM,
/// 以及在 <see cref="DumpDirectory"/> 打开时把服务端发来的命令原样落盘,
/// 给离线解码实验当 golden 数据。
///
/// 真正的绘图命令由 <see cref="RdpGfxRenderer"/> 解 —— 这里只管「问清楚能力」和「留样本」。
/// 拆信封/RDP8 解压那一段和产品路径共用 <see cref="RdpGfxWire"/>。
///
/// 报文口径(MS-RDPEGFX):
/// <code>
///   RDPGFX_HEADER   = cmdId(2) | flags(2) | length(4)   // length 含这 8 字节头
///   CAPS_ADVERTISE  = header | capsSetCount(2) | CAPSET[]
///   CAPSET(≥8)      = version(4) | capsDataLength(4) | flags(4)
///   CAPS_CONFIRM    = header | version(4) | dataLength(4) | data
/// </code>
/// </summary>
public static class RdpGfxProbe
{
    /// <summary>服务端在 drdynvc 上发起的 GFX 通道名。</summary>
    public const string ChannelName = "Microsoft::Windows::RDS::Graphics";

    /// <summary>用户确认「支持 GFX」的那一位。没有它服务端根本不建通道。</summary>
    public const ushort CsSupportGfxProtocol = 0x0100;

    private const ushort CmdWireToSurface1 = RdpGfxWire.CmdWireToSurface1;
    private const ushort CmdWireToSurface2 = RdpGfxWire.CmdWireToSurface2;
    private const ushort CmdCapsAdvertise = RdpGfxWire.CmdCapsAdvertise;
    private const ushort CmdCapsConfirm = RdpGfxWire.CmdCapsConfirm;

    private const uint Version8 = 0x00080004;
    private const uint Version81 = 0x00080105;
    private const uint Version10 = 0x000A0002;
    private const uint Version101 = 0x000A0100;
    private const uint Version102 = 0x000A0200;
    private const uint Version103 = 0x000A0301;
    private const uint Version104 = 0x000A0400;
    private const uint Version105 = 0x000A0502;
    private const uint Version106 = 0x000A0600;
    private const uint Version107 = 0x000A0701;

    /// <summary>
    /// 从 10.3 起才有的 AVC 开关:置上 = 「H.264 一律别发」(只发 bitmap)。
    /// 不置 = 客户端能解 YUV444 的 H.264(AVC444)。8.0 里 0x20 不是这个意思,
    /// 所以下面只对 ≥10.3 的版本按这个口径解释。
    ///
    /// 【默认置上】10.3 档不置它 = 正式承诺「我会解 YUV444 的 H.264」,
    /// 而 AVC444 我们还没实现,不能签这份承诺。
    /// 详见 <see cref="BuildCapsAdvertise"/> 的说明。
    /// </summary>
    private const uint AvcDisabled = 0x00000020;

    /// <summary>
    /// 8.1 起的「本端能解 AVC420」开关。不置它服务端就只会在 GFX 上发位图
    /// (实测:只置 0 时回来的是 codecId=0x0009 CA_PROGRESSIVE,一条 H.264 都没有)。
    ///
    /// 注意:10.3 的 flags 里 0x10 是保留位 —— 在 10.3 档上置它服务端会直接断链
    /// (实测,连 CAPS_CONFIRM 都不回)。所以要请求 AVC420 只能报 ≤10.2 的档。
    ///
    /// 【必须和 SMALL_CACHE 一起置】规范 2.2.3.2 规定 8.1 档的 flags
    /// SHOULD 是 THINCLIENT / SMALL_CACHE / SMALL_CACHE|AVC420_ENABLED /
    /// SMALL_CACHE|AVC420_ENABLED|THINCLIENT 这四种之一,「其它组合 SHOULD NOT」。
    /// 只报 0x10(光秃秃一个 AVC420)是违规组合 —— 实测服务端干脆不建 GFX 通道,
    /// 于是「报了 AVC 就退回位图」这个现象的真正原因被掩盖了:
    /// 其实不是 AVC 的锅,是非法 flags 组合的锅。
    /// </summary>
    private const uint Avc420Enabled = 0x00000010;

    /// <summary>
    /// 10.3 起的「本端偏好 YUV444 模式的 H.264」开关(规范 2.2.3.6)。
    /// 置上 = 告诉服务端「优先发 AVC444/AVC444v2」。
    /// 置上时 MUST NOT 同时置 AVC_DISABLED(0x20)。
    /// </summary>
    private const uint AvcThinClient = 0x00000040;

    /// <summary>8.1 档的 SMALL_CACHE。规范要求 AVC420_ENABLED 必须和它一起出现。</summary>
    private const uint SmallCache = 0x00000002;

    /// <summary>
    /// 探针开关:改成报「明说支持 AVC420」的档位,看服务端会不会从 CA_PROGRESSIVE 切成 H.264。
    ///
    /// 【★ 1.0.18 实测结论:10.2 档不能带 AVC420_ENABLED】
    /// 原来这里是「8.1 + 10.2 两档都置 AVC420_ENABLED」。实测(198.51.100.59):
    ///   caps:8.1:12,10.2:0   → 5.0 fps,正常发 CA_PROGRESSIVE
    ///   caps:8.1:0,10.2:12   → **0 帧**,GFX 通道建了但服务端一条数据都不发
    ///   caps:8.1:12,10.2:12  → **0 帧**,同上
    ///   caps:8.1:12          → 5.1 fps,正常
    /// 也就是说**只要 10.2 那一档带上 0x10(AVC420_ENABLED),服务端就停发**。
    ///
    /// 规范 2.2.3.5 印证了这一点:10.2 档的 flags 只定义了
    /// SMALL_CACHE(0x02)和 AVC_DISABLED(0x20),
    /// AVC420_ENABLED(0x10)**根本不是 10.2 档的合法 flag**。
    /// 报一个这档不认识的位,服务端就按「客户端能力不明」处理,直接不发了。
    /// 之前代码注释里写「只能报 ≤10.2 的档」是把 8.1 的 flag 错安到 10.2 头上。
    ///
    /// 现在改成:要 AVC420 就**只报 8.1 档**;10.x 档一律不带 0x10。
    /// </summary>
    public static bool AdvertiseAvc { get; set; }

    /// <summary>
    /// <see cref="AdvertiseAvc"/> 打开时两档能力集的 flags。默认 AVC420_ENABLED | SMALL_CACHE。
    ///
    /// 【为什么必须带 SMALL_CACHE】规范 2.2.3.2 明确:8.1 档的 flags
    /// SHOULD 只取 THINCLIENT / SMALL_CACHE / SMALL_CACHE|AVC420_ENABLED /
    /// SMALL_CACHE|AVC420_ENABLED|THINCLIENT 四种之一。
    /// 之前这里默认是光秃秃的 0x10(只有 AVC420),属于「其它组合」——
    /// 实测服务端直接不建 GFX 通道,现象看起来像「报 AVC 就退回位图」。
    ///
    /// 置 0 就是对照组 —— 用来分清「服务端装死」是因为版本档位还是因为 AVC 声明。
    /// </summary>
    public static uint AvcFlags { get; set; } = Avc420Enabled | SmallCache;

    /// <summary>
    /// 测试钩子:覆盖默认能力集是否请求 AVC444v2 的判定。null = 走
    /// <see cref="RdpDiagnostics.GfxAvc444"/>(环境变量 TALOS_GFX_AVC)。
    /// 能力集默认摆法必须能被测试钉住,所以留这个口子,和 <see cref="AvcAvailableOverride"/> 同类。
    /// </summary>
    internal static Func<bool>? RequestAvc444Override { get; set; }

    /// <summary>
    /// 非 null 时把每条解开压缩后的 GFX 报文原样写成 <c>msg-NNNN.bin</c>,
    /// 并把命令序列追加到同目录的 <c>index.txt</c>。
    ///
    /// 存的是「拆完信封、解完 RDP8」的明文,也就是 RDPGFX_HEADER 起始的那一段:
    /// 离线实验要切 WIRE_TO_SURFACE 里的 bitmapData 时,按各命令的 length 走即可,
    /// 不必再碰信封和压缩。
    /// </summary>
    public static string? DumpDirectory { get; set; }

    /// <summary>落盘上限,防止长时间会话把磁盘写满。可用 TALOS_GFX_DUMP_MAX 覆盖(取证长录)。</summary>
    private static readonly int MaxDumpedMessages = ReadDumpLimit();

    private static int _dumped;

    private static int ReadDumpLimit()
    {
        var raw = Environment.GetEnvironmentVariable("TALOS_GFX_DUMP_MAX");
        return int.TryParse(raw, out var value) && value > 0 ? value : 500;
    }

    /// <summary>
    /// GFX 通道专用的拆包器。必须全通道共用一个实例 —— 压缩历史跟报文连续,
    /// 每条报文新建一个的话,后一条里的匹配就指不到前一条的内容了。
    /// </summary>
    private static readonly RdpGfxWire Wire = new();

    /// <summary>
    /// 非 null 时按这个清单拼 CAPS_ADVERTISE,覆盖默认的两档。
    ///
    /// 【为什么需要它】规范里 AVC420_ENABLED(0x10)只出现在 8.1 档:
    /// 10.2/10.3 档的 flags 定义只有 SMALL_CACHE 和 AVC_DISABLED。
    /// 在 10.2 档上置 0x10 等于报了一个这档不认识的位 —— 服务端的反应
    /// 是干脆不建 GFX 通道,退回旧位图路径(实测 5.6 fps → 100+ fps,
    /// 看着像「变快了」,其实是画面整个换了编码路径)。
    ///
    /// 所以要单独试每一档,只能让调用方直接给清单。
    /// </summary>
    public static (uint Version, uint Flags)[]? CapsSetsOverride { get; set; }

    /// <summary>
    /// 测试钩子:覆盖「本机能不能解 H.264」的判定。null = 走真实探针
    /// (<see cref="PlatformServices.H264"/>)。
    /// 能力集降级与否必须能在没有 MF 的机器上也被测试钉住,所以留这个口子。
    /// </summary>
    internal static Func<bool>? AvcAvailableOverride { get; set; }

    private static bool _avcFallbackLogged;

    /// <summary>降级只记一次:每次连接都刷一行会把日志淹掉。</summary>
    private static void LogAvcFallbackOnce()
    {
        if (_avcFallbackLogged)
            return;
        _avcFallbackLogged = true;
        AppLog.Write("RDP: 系统无 Media Foundation 组件,H.264 不可用,能力集已置 AVC_DISABLED —— 服务端改发位图/渐进编码,画面正常但帧率较低。");
    }

    /// <summary>
    /// 拼一条 CAPS_ADVERTISE,两档让服务端自己挑。
    ///
    /// 默认:8.0 + 10.4,10.4 档置 AVC_DISABLED(0x20) —— 明说「H.264 一律别发」,
    /// 服务端走 CA_PROGRESSIVE 位图。
    ///
    /// 【★ 1.1.90 改版:默认不再请求 AVC444v2,让服务端走 CA_PROGRESSIVE】
    /// 1.0.18 起默认是 10.4 档 + AVC_THINCLIENT(0x40) = 「我优先要 YUV444 的 H.264」,
    /// 服务端于是发 AVC444v2。176.59 实测(wind 循环 Win+D,12s):
    ///   AVC444v2 1024x768 只有 106 帧,每次切换突发仅 7~13 帧、间隔 40~120ms 顿挫,
    ///   服务端还大量跳帧号;640x480 同样只有 112 帧 —— 与分辨率无关,不是编码吞吐,
    ///   是服务端 AVC444 路径本身的发帧节奏。客户端解码仅 2.7~3.5ms/帧、占用 2~3%。
    ///   同激励走 CA_PROGRESSIVE(8.1 flags=0x12 实测)有 139 帧、突发内 12~52ms 稳定递进。
    /// 所以 10.4 档改回 AVC_DISABLED(0x20) —— 即 1.0.18 之前 8.0+10.3+0x20 的老口径。
    /// 需要 A/B 对照时置环境变量 TALOS_GFX_AVC=1 切回 10.4 + AVC_THINCLIENT,
    /// 见 <see cref="RdpDiagnostics.GfxAvc444"/>。
    ///
    /// 规范依据(MS-RDPEGFX):
    ///   2.2.3.7 RDPGFX_CAPSET_VERSION104 的 flags 含
    ///        SMALL_CACHE(0x02) / AVC_DISABLED(0x20) / AVC_THINCLIENT(0x40)。
    ///   2.2.3.6 AVC_THINCLIENT 置上时 MUST NOT 同时置 AVC_DISABLED。
    ///   2.2.1.6 能力集档次 ≥10.1 隐含支持 AVC444v2。
    /// </summary>
    public static byte[] BuildCapsAdvertise()
    {
        var sets = CapsSetsOverride;
        if (sets is not null)
        {
            var custom = new RdpWriter().UInt16((ushort)sets.Length);
            foreach (var (version, flags) in sets)
                custom.UInt32(version).UInt32(4).UInt32(flags);
            return WithHeader(CmdCapsAdvertise, custom.ToArray());
        }

        // 【组件缺席时的降级】没有 Media Foundation 的机器(Server 未装该功能、
        // N/KN 无媒体版)解不了 H.264 —— 能力集就不能签这份承诺,否则服务端发来
        // AVC 帧我们只能整块丢掉,画面大面积缺块。置 AVC_DISABLED 让服务端改发
        // 位图/渐进编码:帧率低一点,但画面完整。探针实验用的 CapsSetsOverride
        // 是调用方显式给的清单,不做干预。
        var avcReady = AvcAvailableOverride?.Invoke() ?? (PlatformServices.H264?.IsAvailable == true);
        if (!avcReady)
            LogAvcFallbackOnce();

        // 默认不请求 AVC444v2(见上面改版说明);TALOS_GFX_AVC=1 才切回旧的
        // 10.4 + AVC_THINCLIENT(0x40)。没有 MF 时无论开关如何都置 AVC_DISABLED。
        var requestAvc444 = avcReady && (RequestAvc444Override?.Invoke() ?? RdpDiagnostics.GfxAvc444);

        var body = AdvertiseAvc && avcReady
            ? new RdpWriter()
                // ★ 只报 8.1 档。10.x 档带 AVC420_ENABLED(0x10)是非法组合,
                // 服务端会直接停发(实测 0 帧),详见 AdvertiseAvc 的说明。
                .UInt16(1)
                .UInt32(Version81).UInt32(4).UInt32(AvcFlags)
            : new RdpWriter()
                .UInt16(2)
                .UInt32(Version8).UInt32(4).UInt32(0)                // 8.0:不用 thin client,缓存按默认
                .UInt32(Version104).UInt32(4).UInt32(requestAvc444 ? AvcThinClient : AvcDisabled);  // 10.4:默认 AVC_DISABLED 走 CA_PROGRESSIVE;TALOS_GFX_AVC=1 才请求 AVC444

        return WithHeader(CmdCapsAdvertise, body.ToArray());
    }

    /// <summary>
    /// 把服务端回来的 GFX 报文译成人话。不认识的命令只报命令号。
    ///
    /// 服务端发来的字节外面套了一层 RDP_SEGMENTED_DATA,里面的 GFX 报文是 RDP8 压缩的 ——
    /// 先拆信封、再解压,最后才看得到 RDPGFX_HEADER。
    /// </summary>
    public static string Describe(byte[] payload)
    {
        if (payload.Length < 2)
            return $"过短({payload.Length} 字节): {Convert.ToHexString(payload)}";

        if (!Wire.TryUnwrap(payload, out var plain, out var note))
            return $"拆不开信封({Wire.LastError}): {Convert.ToHexString(payload.AsSpan(0, Math.Min(32, payload.Length)))}";

        if (plain.Length < 8)
            return $"{note} 内层过短({plain.Length} 字节): {Convert.ToHexString(plain)}";

        var cmdId = (ushort)(plain[0] | (plain[1] << 8));

        // 认不出来时把整条报文里的命令序列吐出来 —— 探针阶段靠这个判断
        // 服务端到底在发什么(是 H.264、平面编码,还是纯 bitmap)。
        if (cmdId != CmdCapsConfirm)
        {
            var walked = Walk(plain);
            Dump(plain, walked);
            return $"{note} {walked}";
        }

        if (plain.Length < 16)
            return $"CAPS_CONFIRM 过短({plain.Length} 字节): {Convert.ToHexString(plain)}";

        var version = BitConverter.ToUInt32(plain, 8);
        var dataLength = BitConverter.ToUInt32(plain, 12);
        var data = plain.Length >= 20 ? BitConverter.ToUInt32(plain, 16) : 0u;

        // 只有 10.3 及以上才把 0x20 当 AVC_DISABLED 解释,低版本那个位是别的含义。
        // 0x40(AVC_THINCLIENT,10.3+)表示服务端也偏好 YUV444 的 H.264。
        var avc = version >= Version103 && (data & AvcDisabled) != 0
            ? "H.264 被禁用(只发 bitmap)"
            : version >= Version103 && (data & AvcThinClient) != 0
                ? "H.264 可用(AVC444,服务端偏好 YUV444)"
                : version >= Version103
                    ? "H.264 可用(AVC444)"
                    : "该版本没有 AVC444 概念";

        return $"CAPS_CONFIRM version=0x{version:X8}({VersionName(version)}) " +
            $"dataLen={dataLength} flags=0x{data:X8} → {avc} {note} 原始={Convert.ToHexString(plain)}";
    }

    /// <summary>
    /// 顺着 RDPGFX_HEADER 的长度把内层明文里所有命令走一遍。
    ///
    /// 一个 RDP_SEGMENTED_DATA 里可能装好几条命令(实测过:MAP_SURFACE_TO_OUTPUT 后面
    /// 紧跟下一条),所以不能只看头一条 —— 每条都带自己的 length(含 8 字节头),
    /// 顺着走到报文尾为止。连续重复的同形命令(一帧里几十条 CACHE_TO_SURFACE)
    /// 折叠成一条带次数的,免得日志被刷爆。
    ///
    /// 对 WIRE_TO_SURFACE_1/2 额外读 codecID,这是「服务端到底发不发 H.264」的最终判据:
    /// 0x000B = AVC420、0x000E/0x000F = AVC444、0x000A = 平面编码、0x0000 = 没压的位图。
    /// </summary>
    private static string Walk(byte[] plain)
    {
        var parts = new List<string>();
        var offset = 0;

        while (offset + 8 <= plain.Length)
        {
            var cmd = (ushort)(plain[offset] | (plain[offset + 1] << 8));
            var length = BitConverter.ToUInt32(plain, offset + 4);

            if (length < 8 || offset + length > plain.Length)
            {
                parts.Add($"0x{cmd:X4}/长度{length} 越界(此处只剩 {plain.Length - offset} 字节)");
                return string.Join(" → ", parts);
            }

            var text = $"0x{cmd:X4}/{length}";
            var name = CommandName(cmd);
            if (name.Length > 0)
                text += $" {name}";

            // 两种 WIRE_TO_SURFACE 的字段顺序都是 surfaceId(2) 紧跟 codecId(2),
            // 所以 codecId 都在命令起点 +10 处(头 8 字节 + surfaceId 2 字节)。
            // 0x0002 后面才是 codecContextId,别把两位搞反了。
            if ((cmd == CmdWireToSurface1 || cmd == CmdWireToSurface2) && length >= 12)
            {
                var codec = (ushort)(plain[offset + 10] | (plain[offset + 11] << 8));
                text += $" codec={CodecName(codec)}";

                // CLEARCODEC 的层结构(残差/条带/子编码)在 body 里,只能从数据头读。
                // PDU_1 的 data 在命令起点 +25 处,长度在 +21;日志里看到「条带=0 子编码=0」
                // 就知道那块是纯残差片。PDU_2 没有 destRect,目前不解,也就不读了。
                if (cmd == CmdWireToSurface1 && codec == RdpGfxWire.CodecClearCodec && length >= 25)
                {
                    var dataLength = (int)BitConverter.ToUInt32(plain, offset + 21);
                    if (dataLength > 0 && 25 + dataLength <= length)
                        text += $" {RdpClearCodec.Describe(plain.AsSpan(offset + 25, dataLength))}";
                }
            }

            if (parts.Count > 0 && SameShape(parts[^1], text))
            {
                parts[^1] = BumpCount(parts[^1]);
            }
            else
            {
                parts.Add(text);
            }

            offset += (int)length;
        }

        if (offset < plain.Length)
            parts.Add($"尾巴 {plain.Length - offset} 字节");

        return parts.Count == 0 ? $"内层 {plain.Length} 字节走不出命令" : string.Join(" → ", parts);
    }

    /// <summary>
    /// 对**已经拆完信封**的明文行走一遍命令,只给命令序列的摘要。
    /// 调用方(产品路径)自己拆的开销已经付过,不该再拆一遍。
    /// </summary>
    public static string DescribePlain(byte[] plain) =>
        plain.Length < 8 ? $"内层过短({plain.Length} 字节)" : Walk(plain);

    /// <summary>
    /// 把明文报文原样落盘,并在 index.txt 里记一行摘要。
    ///
    /// 只有 <see cref="DumpDirectory"/> 打开时才动手;测试路径上它是 null,不会碰磁盘。
    /// 磁盘写失败不该影响会话(这是留样本),所以异常一律吞掉。
    /// </summary>
    public static void Dump(byte[] plain, string walked)
    {
        var dir = DumpDirectory;
        if (dir is null || _dumped >= MaxDumpedMessages)
            return;

        try
        {
            Directory.CreateDirectory(dir);
            var name = $"msg-{++_dumped:D4}.bin";
            File.WriteAllBytes(Path.Combine(dir, name), plain);
            File.AppendAllText(
                Path.Combine(dir, "index.txt"),
                $"{name} len={plain.Length} {walked}{Environment.NewLine}");
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>判断上一条已经记下的描述是不是「同一条命令」,用来折叠连续重复。</summary>
    private static bool SameShape(string previous, string current)
    {
        const string Suffix = " ×";
        var bare = previous;
        var mark = previous.IndexOf(Suffix, StringComparison.Ordinal);
        if (mark >= 0)
            bare = previous[..mark];

        return bare == current;
    }

    private static string BumpCount(string previous)
    {
        const string Suffix = " ×";
        var mark = previous.IndexOf(Suffix, StringComparison.Ordinal);
        if (mark < 0)
            return previous + Suffix + "2";

        var count = int.TryParse(previous[(mark + Suffix.Length)..], out var n) ? n : 1;
        return previous[..mark] + Suffix + (count + 1).ToString();
    }

    private static string CommandName(ushort cmd) => cmd switch
    {
        0x0001 => "WIRE_TO_SURFACE_1",
        0x0002 => "WIRE_TO_SURFACE_2",
        0x0003 => "DELETE_ENCODING_CONTEXT",
        0x0004 => "SOLID_FILL",
        0x0005 => "SURFACE_TO_SURFACE",
        0x0006 => "SURFACE_TO_CACHE",
        0x0007 => "CACHE_TO_SURFACE",
        0x0008 => "EVICT_CACHE_ENTRY",
        0x0009 => "CREATE_SURFACE",
        0x000A => "DELETE_SURFACE",
        0x000B => "START_FRAME",
        0x000C => "END_FRAME",
        0x000D => "FRAME_ACKNOWLEDGE",
        0x000E => "RESET_GRAPHICS",
        0x000F => "MAP_SURFACE_TO_OUTPUT",
        0x0010 => "CACHE_IMPORT_OFFER",
        0x0011 => "CACHE_IMPORT_REPLY",
        0x0012 => "CAPS_ADVERTISE",
        0x0013 => "CAPS_CONFIRM",
        0x0015 => "MAP_SURFACE_TO_WINDOW",
        0x0017 => "MAP_SURFACE_TO_SCALED_OUTPUT",
        0x0018 => "MAP_SURFACE_TO_SCALED_WINDOW",
        _ => "",
    };

    private static string CodecName(ushort codec) => codec switch
    {
        0x0000 => "UNCOMPRESSED",
        0x0003 => "CAVIDEO",
        0x0008 => "CLEARCODEC",
        0x0009 => "CA_PROGRESSIVE",
        0x000A => "PLANAR",
        0x000B => "AVC420",
        0x000C => "ALPHA",
        0x000D => "CA_PROGRESSIVE_V2",
        0x000E => "AVC444",
        0x000F => "AVC444v2",
        _ => $"0x{codec:X4}",
    };

    private static byte[] WithHeader(ushort cmdId, byte[] body) =>
        new RdpWriter()
            .UInt16(cmdId)
            .UInt16(0)
            .UInt32((uint)(body.Length + 8))
            .Raw(body)
            .ToArray();

    private static string VersionName(uint version) => version switch
    {
        Version8 => "8.0",
        Version81 => "8.1",
        Version10 => "10.0",
        Version101 => "10.1",
        Version102 => "10.2",
        Version103 => "10.3",
        Version104 => "10.4",
        Version105 => "10.5",
        Version106 => "10.6",
        Version107 => "10.7",
        _ => "未知",
    };
}
