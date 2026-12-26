using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// RDP 协议层的诊断开关,全部收在这一个类型里 —— 它们是探针阶段的遗留,过去散落在
/// <see cref="RdpClient"/> / <see cref="RdpMcs"/> / <see cref="RdpCapabilities"/> / <see cref="RdpInput"/>,
/// 谁也不知道到底有几处、哪一处被谁开着。
///
/// 协议探针会改变**发出去的字节**:能力集摆法、通道声明位、FastPath 长度字段口径。
/// 产品路径必须取默认值,<c>RdpDiagnosticsTests</c> 把默认值钉住,改默认值就会红。
/// 分层性能统计仅计时并汇总日志,默认开启,不改变协议或刷新参数。
///
/// 有意**没有**搬进来的:
/// <list type="bullet">
/// <item><c>RdpClient.TraceBitmaps</c> / <c>MuteCliprdr</c> / <c>CliprdrShortNames</c> ——
///   工具按单个 client 实例设(一次跑多个会话要分别开),是实例属性不是全局状态。</item>
/// <item><c>RdpRleDecoder.TraceOrders</c> / <c>LastStop</c> / <c>RdpPlanarDecoder.LastStop</c> ——
///   解码器内部逐块轨迹,被 <c>tools/</c> 下三十多处直接读,搬过来只是换个前缀。</item>
/// <item>环境变量形式的探针 <c>RDP_TAP</c> / <c>TALOSDESK_RDP_DUMP</c> —— 它们只在进程
///   启动时读一次,不构成全局可变状态,留在各自靠近数据路径的地方更好读。</item>
/// </list>
/// </summary>
public static class RdpDiagnostics
{
    // ---- cliprdr(剪贴板)行为 ----

    /// <summary>
    /// 诊断开关:本端能力集不在会话就绪时抢先报,回到「等 Monitor Ready 才报」的老摆法。
    /// </summary>
    public static bool CliprdrLateCaps { get; set; }

    /// <summary>
    /// 诊断开关:把「能力交换收尾应答」那条**非规范**报文(0x0010)塞回通道。
    /// MS-RDPECLIP 2.2.1 的 msgType 表止于 CB_UNLOCK_CLIPDATA(0x000B),3.1.4 的初始化序列
    /// 也只有五步,没有这一步;历史上这个类型是照着一份误读文档加的,发给 rdpclip 之后
    /// 整条通道再也不回话。留成开关只为在真机上做一次 A/B 复现。默认不发。
    /// </summary>
    public static bool CliprdrSendWildCapsResponse { get; set; }

    /// <summary>
    /// 诊断开关:本端能力集的 generalFlags 不报自己的 0x0E,而是原样镜像服务端的 0x3E
    /// (多 CB_CAN_LOCK_CLIPDATA + 0x20 大文件那两位)。默认 false。
    ///
    /// 为什么值得试:出站投递已经被 rdpdr 钉死是通的(服务端在收到我们的 id 确认之后才发
    /// 能力请求、设备清单也是逐台 status 0),而 cliprdr 这边发了 2000 条零回应。剩下的差别
    /// 只在报文语义 —— 能力协商没谈拢,rdpclip 就可能停在"还没初始化完",一条都不再读。
    /// </summary>
    public static bool CliprdrMirrorServerCaps { get; set; }

    /// <summary>诊断开关:本端格式表里要不要报「首选放置效果」。默认报。</summary>
    public static bool ClipOfferDropEffect { get; set; } = true;

    // ---- cliprdr 通道声明位(CS_NET 里的 channelOptions)----

    /// <summary>
    /// 诊断开关:声明 cliprdr 时抹掉 CHANNEL_OPTION_PERSISTENT(0x00200000)。默认 false。
    /// </summary>
    public static bool CliprdrDropPersistent { get; set; }

    /// <summary>
    /// 诊断开关:声明 cliprdr 时抹掉 CHANNEL_OPTION_ENCRYPT_RDP(0x40000000),
    /// 即按 rdpdr 那种「不要求 RDP 安全层加密」的摆法报 0x80A00000。默认 false。
    /// </summary>
    public static bool CliprdrDropEncrypt { get; set; }

    /// <summary>
    /// 诊断开关:抹掉 CHANNEL_OPTION_SHOW_PROTOCOL(0x00200000)。名字和上面那条不同,
    /// 但这一位就是 SHOW_PROTOCOL —— 上一轮把它误记成 PERSISTENT 试过一次,症状不变。
    /// 留着是因为「抹一位」和「整条换掉」是两种试法,后面还要用。
    /// </summary>
    public static bool CliprdrDropShowProtocol { get; set; }

    /// <summary>
    /// 诊断开关:cliprdr 整条通道选项照抄 rdpdr 的 0x80800000(INITIALIZED + PRI_HIGH,
    /// 不带 ENCRYPT_RDP、不带 COMPRESS、不带 SHOW_PROTOCOL)。默认 false。
    ///
    /// 到目前为止唯一双向可用的静态通道就是 rdpdr,而它是这批声明里唯一
    /// 「连 ENCRYPT_RDP 都没带」的一条。前两轮只抹过单独一位,没试过完整照抄,
    /// 剩下的差别位(COMPRESS_RDP 0x00C00000 那一族)只有整条换掉才能一次排除干净。
    /// </summary>
    public static bool CliprdrRdpdrOptions { get; set; }

    // ---- GFX 探针 ----

    /// <summary>
    /// 诊断开关:声明支持 MS-RDPEGFX,并在服务端建 Graphics 通道时接受它。
    ///
    /// 打开后只做能力协商(CAPS_ADVERTISE → CAPS_CONFIRM),不接绘图命令 ——
    /// 真正的解码由 <see cref="RdpGfxRenderer"/> 做,产品路径默认就走它。
    /// 这里留着是因为 <see cref="RdpGfxProbe.DumpDirectory"/> 的日志路径还挂在它上面。
    /// </summary>
    public static bool GfxProbe { get; set; }

    /// <summary>
    /// 逃生开关:环境变量 TALOS_GFX_OFF=1 时退回 RDPEGDI 位图 ——
    /// 不声明 CP_SUPPORT_DYNVC_GFX_PROTOCOL、也不接受 Graphics 通道。
    ///
    /// 接上 GFX 后画面完全靠 CA_PROGRESSIVE 解出来,万一那台服务端的编码不走寻常路,
    /// 用这个开关能一步退回到旧的慢路径,不用改代码重发版。
    /// </summary>
    public static bool GfxDisabled { get; } = ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_OFF"));

    /// <summary>
    /// 【会话级】GFX 开关,优先于 <see cref="GfxDisabled"/>。
    ///
    /// 为什么要会话级:图形管线是**连接期**由能力集协商决定的,
    /// 同一个会话里服务端只发一种编码(GFX 模式下位图更新实测为 0 次),
    /// 没法在会话中途切换。所以「自适应」只能是「这次连接选哪条管线」,
    /// 这个选择必须能按连接传下去 —— 静态只读的环境变量做不到。
    ///
    /// null = 不覆盖,沿用 <see cref="GfxDisabled"/>。
    /// </summary>
    public static bool? GfxDisabledOverride { get; set; }

    /// <summary>这一条连接实际要不要走 GFX。</summary>
    public static bool GfxOff =>
        GfxDisabledOverride ?? GfxDisabled;

    /// <summary>
    /// 诊断开关:环境变量 TALOS_GFX_TRACE=1 时,把 GFX 通道每条入站报文的命令序列
    /// 和本端回的 FRAME_ACKNOWLEDGE 字节都打进日志。
    ///
    /// 只在查「服务端为什么断链」这种问题时开:正常一帧几十条命令,日志会涨得很快。
    /// </summary>
    public static bool GfxTrace { get; } = ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_TRACE"));

    /// <summary>
    /// 诊断开关:环境变量 TALOS_GFX_NOACK=1 时不回 FRAME_ACKNOWLEDGE。
    ///
    /// 用来做单变量对照 —— 如果「不回 ack」也照样断链,那断链就不是 ack 引起的,
    /// 嫌疑要转到别的地方去。
    /// </summary>
    public static bool GfxNoAck { get; } = ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_NOACK"));

    /// <summary>
    /// 逃生开关:环境变量 TALOS_RDP_NO_HEAL=1 时,画面更新后静止也不补发
    /// 重绘请求(见 <see cref="RdpIdleHealPolicy"/>)。
    /// 只用于 A/B 对照「不补刷新会不会留下半透明窗口残影」,产品路径不会设它。
    /// </summary>
    public static bool IdleHealDisabled { get; } = ParseSwitch(Environment.GetEnvironmentVariable("TALOS_RDP_NO_HEAL"));

    /// <summary>
    /// A/B 对照开关:环境变量 TALOS_GFX_NO_AVC=1 时,默认能力集不请求 H.264
    /// (10.4 档置 AVC_DISABLED=0x20),服务端改走 CA_PROGRESSIVE / ClearCodec 位图。
    /// 默认关:10.4 档置 AVC_THINCLIENT(0x40),优先 H.264(AVC444v2)。
    /// 只用于 A/B 对照,产品路径不设它;见 <see cref="RdpGfxProbe.BuildCapsAdvertise"/>。
    /// </summary>
    public static bool GfxNoAvc { get; } = ParseSwitch(Environment.GetEnvironmentVariable("TALOS_GFX_NO_AVC"));

    /// <summary>
    /// 默认收集固定桶分层耗时,每 3 秒有活动才汇总一行,不输出逐帧日志。
    /// TALOS_RENDER_PERF=0 可关闭以做开销 A/B;不改变协议能力和刷新参数。
    /// </summary>
    public static bool RenderPerformanceEnabled { get; } =
        Environment.GetEnvironmentVariable("TALOS_RENDER_PERF") is not { } raw || ParseSwitch(raw);

    // ---- 环境变量口径 ----

    /// <summary>
    /// 探针用的覆盖开关:环境变量 TALOS_INPUT_FLAGS(十六进制)非空时替代 inputFlags。
    /// 排查「服务端认不认 FastPath 输入」时用来做单变量对照,产品路径不会设它。
    /// </summary>
    public static ushort? InputFlagsOverride { get; } =
        ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_INPUT_FLAGS"));

    /// <summary>
    /// 探针用的覆盖开关:环境变量 TALOS_CS_EARLY_FLAGS(十六进制)非空时替代
    /// CS_CORE 里的 earlyCapabilityFlags。
    ///
    /// 产品默认 0x0043 = ERRINFO(0x01) | WANT_32BPP(0x02) | MONITOR_LAYOUT(0x40),
    /// 里头**没有** RNS_UD_CS_SUPPORT_DYNVC_GFX_PROTOCOL(0x0100) —— 所以服务端
    /// 从来不建 Graphics 通道。探针置 0x0143 就是为了把这一位补上再看一遍。
    /// </summary>
    public static ushort? EarlyCapabilityFlagsOverride { get; } =
        ParseInputFlags(Environment.GetEnvironmentVariable("TALOS_CS_EARLY_FLAGS"));

    /// <summary>
    /// 探针用的覆盖开关:环境变量 TALOS_CS_MT_FLAGS(十六进制)非空时替代
    /// CS_MULTITRANSPORT 里的客户端能力位(默认 0x201 = UDPFECR|SOFTSYNC)。
    /// 排查「服务端认哪几个能力位才回 SC_MULTITRANSPORT」时做单变量对照,产品路径不会设它。
    /// </summary>
    public static uint? MultitransportFlagsOverride { get; } =
        ParseUInt32(Environment.GetEnvironmentVariable("TALOS_CS_MT_FLAGS"));

    /// <summary>
    /// 探针用的覆盖开关:环境变量 TALOS_CS_VERSION(十六进制)非空时替代
    /// CS_CORE 里的 version 字段(默认 0x00080004 = RDP 5.0)。
    /// 排查「服务端是否按客户端版本号决定回不回 SC_MULTITRANSPORT」时做单变量对照,产品路径不会设它。
    /// </summary>
    public static uint? ClientVersionOverride { get; } =
        ParseUInt32(Environment.GetEnvironmentVariable("TALOS_CS_VERSION"));

    /// <summary>
    /// length 字段是否只算事件字节(不含 fpInputHeader/length1)。
    /// 探针用环境变量 TALOS_FP_LEN=excl 把它切成另一种写法做单变量对照:规范在输入方向上
    /// 只说了“长度”而没说含不含头,这一字之差恰好能解释“服务端收了但不当回事”。
    /// </summary>
    public static bool FastPathLengthExcludesHeader { get; } =
        ParseFastPathLength(Environment.GetEnvironmentVariable("TALOS_FP_LEN"));

    /// <summary>解析 TALOS_INPUT_FLAGS:十六进制,解析不出来当作没设。</summary>
    internal static ushort? ParseInputFlags(string? raw) =>
        ushort.TryParse(raw, NumberStyles.HexNumber, null, out var flags) ? flags : null;

    /// <summary>解析 TALOS_CS_MT_FLAGS:十六进制,解析不出来当作没设。</summary>
    internal static uint? ParseUInt32(string? raw) =>
        uint.TryParse(raw, NumberStyles.HexNumber, null, out var flags) ? flags : null;

    /// <summary>解析 TALOS_FP_LEN:只认 excl(不分大小写)。</summary>
    internal static bool ParseFastPathLength(string? raw) =>
        string.Equals(raw, "excl", StringComparison.OrdinalIgnoreCase);

    /// <summary>解析开关型环境变量:1/true/on/yes 算打开。</summary>
    internal static bool ParseSwitch(string? raw) =>
        raw is not null &&
        (raw == "1" || raw.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("on", StringComparison.OrdinalIgnoreCase) ||
            raw.Equals("yes", StringComparison.OrdinalIgnoreCase));
}

/// <summary>层级允许嵌套,总耗时不能与其内部 codec/Flush 耗时相加。</summary>
internal enum RenderStage
{
    GfxUnwrap, GfxProcess, AvcCommands, ProgressiveCommands, OtherCommands, SurfaceFlush, BitmapDecode,
    ReceiveLock, BackCopy, PresentLock, BitmapLock, BitmapCopy, BatchOldest, BatchLatest,
    Avc420, Avc444, Avc444V2, AvcDecode, AvcPlanes, AvcColor,
}

internal readonly record struct RenderTimingSnapshot(
    long Count, long TotalTicks, long MaxTicks, long P50Ticks, long P90Ticks, long P99Ticks,
    long SlowCount, long Bytes);

/// <summary>
/// 固定内存直方图:热路径只取单调时钟和累加,不创建 Stopwatch/样本对象、不排序或写日志。
/// 分位数是桶上界估计(每倍区间分 8 桶,通常误差不超过 12.5%);峰值为真实测量值。
/// 每实例独立,小锁只保护统计账本,不持它执行解码、复制、日志回调或用户代码。
/// </summary>
internal sealed class RenderPerformance
{
    private const int BucketCount = 256;
    internal static readonly long ReportIntervalTicks = Stopwatch.Frequency * 3;
    private static readonly string[] Names =
    [
        "GFX拆包", "GFX总处理", "AVC解码转换贴图", "渐进解码贴图", "其它绘图命令", "surface刷新覆盖", "位图解码",
        "收帧锁等待", "后备复制", "UI锁等待", "位图锁", "位图复制", "批次最早等待", "批次最新等待",
        "AVC420", "AVC444", "AVC444v2", "AVC后端解码取帧", "AVC平面合成", "AVC颜色转换",
    ];
    private static int _nextId;
    private readonly object _gate = new();
    private readonly Timing[] _timings;
    private readonly string _label;
    private long _windowStart;

    internal RenderPerformance(string label, bool? enabled = null, long? startedAtTicks = null)
    {
        Enabled = enabled ?? RdpDiagnostics.RenderPerformanceEnabled;
        Id = Interlocked.Increment(ref _nextId);
        _label = label;
        _windowStart = startedAtTicks ?? Stopwatch.GetTimestamp();
        _timings = Enabled ? Enumerable.Range(0, Names.Length).Select(_ => new Timing()).ToArray() : [];
    }

    internal bool Enabled { get; }
    internal int Id { get; }
    internal long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    internal void Finish(RenderStage stage, long startedAtTicks, long bytes = 0)
    {
        if (Enabled)
            Record(stage, Stopwatch.GetTimestamp() - startedAtTicks, bytes);
    }

    internal void Record(RenderStage stage, long elapsedTicks, long bytes = 0)
    {
        if (!Enabled)
            return;
        elapsedTicks = Math.Max(0, elapsedTicks);
        // 以微秒分桶,极端长样本进末桶,其分位数退回该窗口真实峰值。
        var us = (uint)Math.Min(uint.MaxValue, Math.Ceiling(elapsedTicks * 1_000_000.0 / Stopwatch.Frequency));
        var bucket = 0;
        if (us > 0)
        {
            var exponent = BitOperations.Log2(us);
            var basis = 1UL << exponent;
            bucket = Math.Min(BucketCount - 1, 1 + exponent * 8 + (int)((us - basis) * 8 / basis));
        }
        lock (_gate)
        {
            var timing = _timings[(int)stage];
            timing.Count++;
            timing.Total += elapsedTicks;
            timing.Max = Math.Max(timing.Max, elapsedTicks);
            timing.Slow += elapsedTicks > Stopwatch.Frequency * 0.016 ? 1 : 0;
            timing.Bytes += Math.Max(0, bytes);
            timing.Buckets[bucket]++;
        }
    }

    internal RenderTimingSnapshot Snapshot(RenderStage stage)
    {
        if (!Enabled)
            return default;
        lock (_gate)
            return TakeSnapshot(_timings[(int)stage]);
    }

    /// <summary>只取走已到期且有活动的窗口,调用方在统计锁外写日志;静止/断开时可排空尾窗口。</summary>
    internal string? TryReport(long nowTicks, bool force = false)
    {
        if (!Enabled)
            return null;
        if (!force && nowTicks - Volatile.Read(ref _windowStart) < ReportIntervalTicks)
            return null;
        RenderTimingSnapshot[] snapshots;
        long elapsed;
        lock (_gate)
        {
            elapsed = Math.Max(0, nowTicks - _windowStart);
            if (!force && elapsed < ReportIntervalTicks)
                return null;
            var active = false;
            foreach (var t in _timings)
                active |= t.Count > 0;
            _windowStart = nowTicks;
            if (!active)
                return null;
            snapshots = new RenderTimingSnapshot[_timings.Length];
            for (var i = 0; i < _timings.Length; i++)
            {
                var timing = _timings[i];
                snapshots[i] = TakeSnapshot(timing);
                timing.Count = timing.Total = timing.Max = timing.Slow = timing.Bytes = 0;
                Array.Clear(timing.Buckets);
            }
        }
        // 格式化和日志都不占账本锁;新的样本可以直接进入下一窗口。
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture,
            $"{_label}#{Id} {elapsed * 1.0 / Stopwatch.Frequency:F1}s 耗时ms(分位数≈桶上界,层级嵌套勿相加,等待至CPU位图提交):");
        for (var i = 0; i < snapshots.Length; i++)
        {
            var s = snapshots[i];
            if (s.Count == 0)
                continue;
            var ms = 1000.0 / Stopwatch.Frequency;
            text.Append(CultureInfo.InvariantCulture,
                $" {Names[i]}[n={s.Count} Σ={s.TotalTicks * ms:F1} p50/p90/p99≈{s.P50Ticks * ms:F2}/{s.P90Ticks * ms:F2}/{s.P99Ticks * ms:F2} max={s.MaxTicks * ms:F2} >16={s.SlowCount}");
            if (i <= (int)RenderStage.OtherCommands || i == (int)RenderStage.BitmapDecode)
                text.Append(CultureInfo.InvariantCulture, $" 入站B={s.Bytes}");
            else if (i is (int)RenderStage.BackCopy or (int)RenderStage.BitmapCopy)
                text.Append(CultureInfo.InvariantCulture, $" 复制B={s.Bytes}");
            text.Append(']');
        }
        return text.ToString();
    }

    private static RenderTimingSnapshot TakeSnapshot(Timing t) =>
        new(t.Count, t.Total, t.Max, Quantile(t, 50), Quantile(t, 90), Quantile(t, 99), t.Slow, t.Bytes);

    private static long Quantile(Timing t, int percentile)
    {
        if (t.Count == 0)
            return 0;
        var target = (t.Count * percentile + 99) / 100;
        long seen = 0;
        for (var i = 0; i < t.Buckets.Length; i++)
        {
            seen += t.Buckets[i];
            if (seen < target)
                continue;
            if (i == 0)
                return 0;
            if (i == BucketCount - 1)
                return t.Max;
            var exponent = (i - 1) / 8;
            var fraction = (i - 1) % 8;
            var upperUs = ((1L << exponent) * (9 + fraction) + 7) / 8;
            return Math.Min(t.Max, (long)Math.Ceiling(upperUs * Stopwatch.Frequency / 1_000_000.0));
        }
        return t.Max;
    }

    private sealed class Timing
    {
        internal readonly long[] Buckets = new long[BucketCount];
        internal long Count, Total, Max, Slow, Bytes;
    }
}
