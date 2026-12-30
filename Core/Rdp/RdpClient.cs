using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using TalosDesk.Remote;

namespace TalosDesk.Rdp;

/// <summary>
/// 自研 RDP 客户端,只走「纯 TLS + 自研 MCS + FastPath 位图/输入」这一条路。
///
/// 为什么不是 NLA:这台服务端允许 SSL-only 的安全层,NLA 非强制,跳过 CredSSP 反而
/// 少一整层证书绑定要验证。代价是必须自己把 MCS 四步握手、能力协商、位图解码做完 ——
/// 这些在 <c>TalosDesk.Rdp</c> 里都已实机验证过。
///
/// 线程模型和 <see cref="TalosDesk.Vnc.VncClient"/> 一致:连接与握手在调用线程完成,
/// 之后一条读线程负责收帧,输入从 UI 线程发。所有写操作共用一把锁,因为 TCP 流上
/// 一条 PDU 只有一次 Write。
/// </summary>
public sealed partial class RdpClient : IRemoteSession
{
    public const int DefaultWidth = 1024;
    public const int DefaultHeight = 768;

    // 服务端能接受的桌面尺寸范围(MS-RDPEDISP 给的是 200..8192)。
    // 统一对齐成偶数:奇数会让服务端自己向下取整,回来的尺寸就不是请求的那个了。
    private const int MinWidth = 320;
    private const int MinHeight = 240;
    private const int MaxWidth = 3840;
    private const int MaxHeight = 2160;

    private readonly RdpConnection _conn;
    private readonly RdpFrameReader _reader;
    private readonly Action<string> _log;
    private readonly object _sendLock = new();

    // 解码线程和窗格共用同一窗口/编号,读超时也汇总,不为统计新增 UI 定时器。
    internal RenderPerformance Performance { get; } = new("RDP分层性能");

    internal void ReportPerformance(bool force = false)
    {
        if (Performance.Enabled && Performance.TryReport(Stopwatch.GetTimestamp(), force) is { } report)
            _log(report);
    }

    /// <summary>帧缓冲。改分辨率时整个换掉,所以不是 readonly。</summary>
    private RdpFramebuffer _frame;

    // ---- 解码耗时统计 ----
    //
    // 「打开/关闭远端程序时画面晚半拍」到底晚在哪:是服务端没发、还是我们解得慢、
    // 还是上屏挤不进去。这三件事在代码里隔了好几层,不计数就只能猜。
    // 这里每 3 秒落一行日志:块数、压缩方式、合计/峰值耗时。稳态下这笔开销可以忽略。
    private long _decodeWindowTicks = Stopwatch.GetTimestamp();
    private long _decodeTicks;
    private long _decodeMaxTicks;
    private int _decodePdus;
    private int _decodePlanar;
    private int _decodeRle;

    /// <summary>虚拟通道号 → 通道名(靠 CS_NET 的声明顺序对号)。</summary>
    private readonly Dictionary<ushort, string> _channelNames = [];

    /// <summary>声明里带 SHOW_PROTOCOL 的通道号:发帧时这些通道的 CHANNEL_PDU_HEADER 要带 0x10。</summary>
    private readonly HashSet<ushort> _showProtocolChannels = [];

    /// <summary>通道名 → 接收重组器。静态通道的数据可能被服务端拆成几片,一条通道攒一份。</summary>
    private readonly Dictionary<string, RdpChannelChunker.Assembler> _channelIn = [];

    private ushort? _drdynvcChannel;
    private ushort? _displayChannel;

    /// <summary>
    /// GFX 通道号。服务端建了 <c>Microsoft::Windows::RDS::Graphics</c> 才有值 ——
    /// 有它的时候画面全走 GFX(CA_PROGRESSIVE),慢路径位图就成了后备。
    /// </summary>
    private ushort? _gfxChannel;

    /// <summary>GFX 报文的分片缓冲。一条报文可能被拆成 DATA_FIRST + 若干 DATA。</summary>
    private List<byte>? _gfxPending;

    /// <summary>DATA_FIRST 声明的整条报文长度,没声明(0)时按「不拆片」处理。</summary>
    private int _gfxExpected;

    /// <summary>GFX 的拆包器(拆信封 + RDP8 解压)。RDP8 的历史跨报文连续,必须全通道共用一个。</summary>
    private readonly RdpGfxWire _gfxWire = new();

    /// <summary>GFX 绘图命令分派器。画布换掉(改分辨率)时重建,所以不是 readonly。</summary>
    private RdpGfxRenderer? _gfx;

    /// <summary>原始 GFX 报文落盘的序号(TALOS_GFX_RAWDIR 打开时用)。</summary>
    private int _gfxRawCount;

    /// <summary>GFX 的第几帧、上一次打统计日志时的帧号、能力集是否已打过日志。</summary>
    private int _gfxLoggedFrame;

    private bool _gfxCapsLogged;

    /// <summary>
    /// 上一次打「GFX 异常计数」日志时的快照。
    ///
    /// 缓存缺槽 / 无主 surface 这类故障丢的是「整条 PDU 的全部目标点」,屏幕上一片 64 对齐的黑,
    /// 但它们不会让脏区变大、也不会让帧数停,以前只在首帧和 300 帧时打统计 ——
    /// 结果就是画面已经黑了、日志里一个字都找不到。这里数字一变就记一行。
    ///
    /// 「未知命令」和「其它编码」也在这个快照里:它们丢的是**整条命令**,
    /// 屏幕上是那块区域永远停在旧帧上(残影),同样是静默的。
    /// </summary>
    private (int CacheMisses, int StoreFailures, int SurfaceMisses, int OutOfRange, int Broken, int Unknown, int OtherCodecs, int ClearFailures, int AlphaFailures, int PlanarFailures, int RawFailures, int AvcFailures, int TileFailures) _gfxAnomaly;

    /// <summary>
    /// 诊断用的时钟:给每条 GFX 报文打个到达时刻。帧率不对时靠相邻两条的时间差
    /// 分辨「服务端在憋」还是「我们在拖」—— 二者调优方向完全不同。
    /// </summary>
    private static readonly System.Diagnostics.Stopwatch GfxClock = System.Diagnostics.Stopwatch.StartNew();

    private ushort? _cliprdrChannel;
    private ushort? _rdpdrChannel;
    private ushort? _rdpsndChannel;

    /// <summary>声音重定向会话。首次收到 rdpsnd 数据且开关+后端都就绪时创建。</summary>
    private RdpRdpsndSession? _rdpsnd;

    /// <summary>
    /// rdpdr 握手进度:还没听到服务端宣告 → 已回 id 确认+计算机名、等能力请求 →
    /// 已回能力应答(下一步才是设备宣告)。重激活或能力集重发时退回起点。
    /// </summary>
    private enum RdpdrState { WaitingAnnounce, Announced, Capable }
    private RdpdrState _rdpdrState;

    /// <summary>
    /// 是否在能力协商后紧接着宣告本地磁盘(设备清单)。默认关:打开了会把本地固定盘以**只读**
    /// 形式暴露给远端浏览,属于敏感的隐私面,所以只在探针/对照实验里显式打开。
    /// </summary>
    private bool _rdpdrDriveRedir;

    /// <summary>驱动器映射是否允许写(只有 <see cref="_rdpdrDriveRedir"/> 打开时才有意义)。默认只读。</summary>
    private bool _rdpdrWritable;

    /// <summary>剪贴板重定向总开关。关着时不报格式表、不应答远端格式表,整条 cliprdr 静默。</summary>
    private bool _clipboardEnabled = true;

    /// <summary>声音重定向总开关(rdpsnd);没有音频后端时即使开着也不启用通道。</summary>
    private bool _audioEnabled;

    /// <summary>
    /// 驱动器映射的只读后端:宣告设备清单时按"设备 id→本地根"建好,之后每条 IRP 交它处理。
    /// 只有 <see cref="_rdpdrDriveRedir"/> 打开才会实例化,生产端默认是 null。
    /// </summary>
    private RdpRdpdrDrive? _rdpdrDrive;

    /// <summary>串口重定向的本地端口名(如 COM3)。为空表示不开串口重定向。</summary>
    private string? _rdpdrSerialPort;

    /// <summary>串口设备后端:宣告设备清单时建好,之后该设备 id 的 IRP 全交它处理。</summary>
    private RdpRdpdrSerial? _rdpdrSerial;

    /// <summary>设备选项里的「多显示器」开关:连接时把桌面并排宣告成两台显示器。</summary>
    private bool _multiMonitorEnabled;

    /// <summary>本次会话是否真的以多显示器建立(服务端声明了扩展客户端数据且已发 CS_MONITOR)。</summary>
    private bool _multiMonitorActive;

    /// <summary>服务端在显示器布局通道 CAPS 里报的最大显示器数(0 = 还没收到)。</summary>
    private uint _serverMaxMonitors;

    /// <summary>服务端明说只支持单台显示器、回退单屏的日志只打一次。</summary>
    private bool _multiMonitorFallbackNoted;

    /// <summary>服务端在 SC_NET 里写的分块上限,往服务端发通道数据按它拆。</summary>
    private uint _channelChunkSize = RdpChannelChunker.DefaultChunkSize;

    // ---- cliprdr(剪贴板)状态 ----
    // 会改报文语义的诊断开关统一在 RdpDiagnostics,这里只留本会话的运行状态。

    /// <summary>本端能力通告是否已发。服务端每报一次能力集就作废一次(重激活它会重来)。</summary>
    private bool _clipCapsSent;

    /// <summary>
    /// 服务端的就绪通知(CB_MONITOR_READY)已到 —— 初始化第 3/4/5 步全在这之后才发。
    /// 只收到能力集还不算:那时开口,服务端的 rdpclip 不认。
    /// </summary>
    private bool _clipReady;

    /// <summary>服务端要长格式名(UTF-16)。它的能力集里没这一位,我们报过去的格式表就用 32 字节短名槽位。</summary>
    private bool _clipServerLongNames;

    /// <summary>服务端能力集里的 generalFlags 原值,给 <see cref="RdpDiagnostics.CliprdrMirrorServerCaps"/> 用。</summary>
    private uint _clipServerGeneralFlags;

    /// <summary>本机最新的剪贴板文本,远端来要就从这里取(不在接收线程里回头问 UI)。</summary>
    private string? _localClipText;

    /// <summary>本机剪贴板里的位图(CF_DIB 原始字节,BITMAPINFOHEADER 开头)。</summary>
    private byte[]? _localClipDib;

    /// <summary>本机剪贴板里的 HTML 片段。</summary>
    private string? _localClipHtml;

    /// <summary>当前这份 <see cref="_localClipText"/> 是否已经报过格式表。</summary>
    private bool _localClipOffered;

    /// <summary>刚从远端取回来的文本。本机剪贴板因此变化时不再报回远端,免得两边来回弹。</summary>
    private string? _lastRemoteClipText;

    /// <summary>刚从远端取回的位图。回环判定用。</summary>
    private byte[]? _lastRemoteClipDib;

    /// <summary>刚从远端取回的 HTML。回环判定用。</summary>
    private string? _lastRemoteClipHtml;

    /// <summary>本机剪贴板里的文件清单(CF_HDROP)快照。有它时格式表里多报 FileGroupDescriptorW + FileContents。</summary>
    private string[]? _localClipFiles;

    /// <summary>刚从远端取回的文件路径。同 <see cref="_lastRemoteClipText"/>,只用来挡回环。</summary>
    private string[]? _lastRemoteClipFiles;

    /// <summary>
    /// 最近一次报给远端的那份文件清单对应的本机路径(下标与清单条目一一对应)。
    /// 远端按 lindex 回来取内容,拿的是**清单里的下标** —— 读不动的条目会被跳过,
    /// 所以不能拿 <see cref="_localClipFiles"/> 直接对号,得留住当时报出去的那一份。
    /// </summary>
    private string[]? _clipServedPaths;

    /// <summary>
    /// 报给远端的那份 FILEGROUPDESCRIPTORW 原文,连同它对应的路径清单和条目数。
    /// 远端对同一份清单会连问几十次(实测真机 1.7~4 次/秒),每次都去 stat 一遍既白费
    /// 文件系统的力气,也把「描述符 = 复制那一刻的快照」这个语义弄丢了 ——
    /// 复制之后文件再变,报出去的清单不该跟着变。所以算一次、留着、原样重发。
    /// </summary>
    private byte[]? _localClipDescriptor;
    private string[]? _localClipDescriptorPaths;
    private string[]? _localClipDescriptorFor;

    /// <summary>这一份快照被远端要过几次(只用来把日志收成一条)。</summary>
    private int _localClipDescriptorAsks;

    private readonly object _clipLock = new();

    // ---- cliprdr 文件取回状态(只在接收线程摸,不用锁)----

    private enum ClipFetchPhase { Idle, AwaitingDescriptor, Running }

    /// <summary>本轮已向远端要了哪一种剪贴板格式(应答里不带格式 id,只能靠记的)。</summary>
    private enum RemoteClipFormat { None, Text, Html, Dib }

    private RemoteClipFormat _pendingRemoteFormat;

    /// <summary>本轮文件取回走到哪一步了。</summary>
    private ClipFetchPhase _clipFetchPhase;

    /// <summary>解出来的远端文件清单,一条条按流号对序。</summary>
    private RdpClipFiles.Descriptor[] _clipFetchItems = [];

    /// <summary>短格式名模式下每条 FileContents 的格式 id(长名模式用分块报文,不走这张表)。</summary>
    private uint[] _clipFetchContentIds = [];

    /// <summary>落盘的临时目录和每条文件的目标路径(名字已消毒、去重)。</summary>
    private string _clipFetchDir = "";
    private string[] _clipFetchPaths = [];

    /// <summary>每条流在临时目录下的相对路径(带子目录时含 '\')。</summary>
    private string[] _clipFetchRelPaths = [];

    /// <summary>清单里属于顶层的那些下标;取回后交给本机剪贴板的就是它们。</summary>
    private int[] _clipFetchTopLevel = [];

    /// <summary>当前在取第几条流、已写到哪。内容应答到达时按这两对号。</summary>
    private int _clipFetchIndex;
    private ulong _clipFetchPos;

    /// <summary>当前流的写入句柄,流结束/异常时关掉。</summary>
    private FileStream? _clipFetchStream;

    /// <summary>服务端已发 Deactivate All、新的 Demand Active 还没到 —— 这期间不收新的改尺寸请求。</summary>
    private bool _reactivating;

    /// <summary>重激活开始的时刻。服务端万一不回 Demand Active,不能一直把请求堵在队列里。</summary>
    private DateTime _reactivatingSince;

    /// <summary>重激活期间攒下的目标尺寸,确认完新尺寸后补发。</summary>
    private (int Width, int Height)? _pendingResize;

    /// <summary>已发出、还没等到服务端落地的布局目标。真机实测服务端会话刚起时会偶发吞掉第一条布局请求(隧道已 ACK 但尺寸不变),靠它定时重发。</summary>
    private (int Width, int Height)? _layoutInFlight;
    private DateTime _layoutSentAt;
    private int _layoutRetries;
    private const int LayoutRetrySeconds = 2;
    private const int LayoutMaxRetries = 2;

    /// <summary>同一种非位图更新(FastPath)只记一次日志,不然每帧刷一屏。</summary>
    private readonly HashSet<int> _notedUpdates = [];

    /// <summary>最近一次调色板更新(256 项 BGRA),8bpp 位图靠它查色;没收过为 null。只在接收线程读写。</summary>
    private byte[]? _palette;

    private ushort _userId;
    private ushort _ioChannel;
    private uint _shareId;

    private volatile bool _alive;
    private bool _disposed;
    private Thread? _loop;
    private int _firstFrame;
    private int _fullUpdateRequested;
    private RdpFramebuffer? _firstImageRefreshTarget;

    /// <summary>
    /// 「一段画面更新之后突然静止」的判定器:命中就按这一波改过的区域补一条
    /// Refresh Rect,让服务端按真实桌面重画,盖掉动画收尾时漏发最终重绘留下的陈旧像素。
    /// 判定逻辑是纯函数,见 <see cref="RdpIdleHealPolicy"/>。
    /// </summary>
    private readonly RdpIdleHealPolicy _idleHeal = new();

    private int _lastX = -1;
    private int _lastY = -1;
    private int _lastButtons;

    /// <summary>
    /// 不足一格的滚轮余量。触摸板/高精度滚轮给的是零碎增量(几十单位),
    /// 攒够 120 才算一格 —— 否则一格会被切成好几次各发一格,滚起来发飘。
    /// </summary>
    private int _wheelRemainder;

    /// <summary>横向滚轮的不足一格余量,和竖向分开攒,免得两个方向互相抵消。</summary>
    private int _hwheelRemainder;

    /// <summary>Client Info PDU 里提交给服务端的性能标志(0 = 服务端默认,不做降质)。</summary>
    private uint _performanceFlags;

    // ---- 输入发送线程 ----
    //
    // 【为什么输入不在调用线程(UI 线程)直接写 TLS】
    // SendRaw 要拿 _sendLock 做一次同步 SslStream.Write + Flush,而读线程回
    // FRAME_ACKNOWLEDGE 也要拿同一把锁。整屏刷新时读线程高频回 ack、鼠标又被
    // 快速拖动,两边在锁和 socket 写上互相阻塞 —— UI 线程一卡,鼠标就不跟手。
    // 改成 FIFO 队列 + 专用输入线程:调用线程只入队(微秒级),写网络在后台做。
    // 顺序仍与调用顺序一致;连续的无按键悬停移动在出队时合并成最新位置。
    private readonly object _inputLock = new();
    private readonly LinkedList<InputOp> _inputQueue = new();
    private readonly AutoResetEvent _inputSignal = new(false);
    private Thread? _inputThread;
    private bool _inputStop;

    private enum InputKind { Pointer, Key, Text, Wheel, HWheel }

    private readonly record struct InputOp(
        InputKind Kind, int X, int Y, int Buttons, int Keysym, bool Down, int Delta, string? Payload)
    {
        public static InputOp PointerAt(int x, int y, int buttons) =>
            new(InputKind.Pointer, x, y, buttons, 0, false, 0, null);

        public static InputOp KeyEvent(bool down, int keysym) =>
            new(InputKind.Key, 0, 0, 0, keysym, down, 0, null);

        public static InputOp TextEvent(string text) =>
            new(InputKind.Text, 0, 0, 0, 0, false, 0, text);

        public static InputOp WheelEvent(int x, int y, int delta) =>
            new(InputKind.Wheel, x, y, 0, 0, false, delta, null);

        public static InputOp HWheelEvent(int x, int y, int delta) =>
            new(InputKind.HWheel, x, y, 0, 0, false, delta, null);
    }

    public event Action<RemoteFrame>? Frame;
    public event Action<string>? Status;
    public event Action<int>? Closed;

    /// <summary>
    /// 服务端断开时用 Set Error Info 告诉的 ERRINFO 错误码;不是这种方式断开的为 null。
    /// 断开后读它,可区分「被别处登录挤下线」这类不该自动重连的原因。
    /// </summary>
    public uint? CloseErrorInfo { get; private set; }

    /// <summary>
    /// 每收到一块 H.264 码块(AVC420/AVC444/AVC444v2)就回调一次(codec + 原始字节)。
    ///
    /// 只用于诊断:AVC444 的线格式必须对着真字节验(两个子流怎么切、
    /// 辅助视图能不能单独解),光看规范那张插图定不下来。
    /// </summary>
    public event Action<ushort, byte[]>? H264BlockReceived;

    /// <summary>远端光标形状/可见性变化。可能在接收线程触发,窗格自己回 UI 线程。</summary>
    public event Action<RemotePointerState>? Pointer;

    /// <summary>服务端报告的光标位置(实测这两台服务端不发,留着备用)。</summary>
    public event Action<int, int>? PointerPosition;

    /// <summary>
    /// 远端复制了文本、内容已经取回来。窗格据此写进本机剪贴板。
    /// 可能在接收线程触发,UI 侧自己回主线程。
    /// </summary>
    public event Action<string>? ClipboardFromRemote;

    /// <summary>
    /// 远端复制了文件、内容已经取回到本机临时目录。
    /// 窗格据此把它写成本机剪贴板的文件列表(CF_HDROP)。
    /// 可能在接收线程触发,UI 侧自己回主线程。
    /// </summary>
    public event Action<IReadOnlyList<string>>? ClipboardFilesFromRemote;

    /// <summary>远端复制了位图,内容为 CF_DIB 原始字节。可能在接收线程触发。</summary>
    public event Action<byte[]>? ClipboardImageFromRemote;

    /// <summary>远端复制了 HTML,内容为 HTML 片段。可能在接收线程触发。</summary>
    public event Action<string>? ClipboardHtmlFromRemote;

    /// <summary>远端文件取回进度:(已完成条数, 总条数, 当前条目名)。可能在接收线程触发。</summary>
    public event Action<int, int, string>? ClipboardFetchProgress;

    /// <summary>服务端指针缓存(0xB 装填,0xA 引用)。只在接收线程摸,不用加锁。</summary>
    private readonly Dictionary<ushort, RemotePointerShape> _pointerCache = new();
    private bool _notedBadPointer;

    /// <summary>FastPath 分片重组/压缩保护状态,只在接收线程摸。</summary>
    private readonly RdpFastPathReassembler _fastPathReassembler = new();
    private int _loggedFpDroppedCompressed;
    private int _loggedFpDroppedFragments;

    /// <summary>服务端证书 SHA-256,和 SSH 主机密钥一样记住再比对。</summary>
    public string CertificateSha256 => _conn.CertificateSha256;

    public bool IsAlive => _alive;
    public int Width => _frame.Width;
    public int Height => _frame.Height;

    private RdpClient(RdpConnection conn, int width, int height, Action<string> log)
    {
        _conn = conn;
        _log = log;
        _frame = new RdpFramebuffer(width, height);
        _reader = new RdpFrameReader(conn.Stream);
    }

    /// <summary>
    /// 连一台 RDP 服务端并跑到「可以出画面」为止:TCP → TLS → MCS → Client Info →
    /// Demand Active → Confirm Active。返回时读线程还没起,首帧通过 <see cref="Frame"/> 推。
    /// 失败直接抛 <see cref="RdpException"/>,消息可以原样给用户看。
    /// </summary>
    /// <param name="width">初始桌面宽。窗格会按自己的大小给,后续改尺寸走 <see cref="Resize"/>。</param>
    /// <param name="requestedProtocols">X.224 协商要请求的安全层。默认 TLS+Hybrid+HybridEx 全请求让服务端挑;
    /// 钉成 <see cref="RdpProtocol.Tls"/> 可强制纯 TLS 跳过 NLA(服务端允许 SSL-only 时用于验证整条 TLS 链)。</param>
    /// <param name="driveRedirection">能力协商后是否宣告本地磁盘(设备清单)。默认关,只在探针/对照实验里开:
    /// 打开后会建一个**只读**文件系统后端(<see cref="RdpRdpdrDrive"/>)应答 IRP——远端可浏览/读盘,
    /// 任何写请求一律回写保护。生产路径保持关,避免默认把本地盘暴露给远端。</param>
    /// <param name="proxy">设备挂的代理设置。为空直连;给了就走 SOCKS5 / HTTP CONNECT / 跳板机,
    /// 和 SSH 系完全同一套连路语义。</param>
    /// <param name="serialPort">串口重定向的本地端口名(如 COM3)。非空时在设备清单里宣告一台串口设备,
    /// 并把它的 IRP 落到本机串口;空则不开串口重定向。</param>
    /// <param name="multiMonitor">是否以多显示器会话连接:把窗格桌面并排拆成两台等宽显示器,
    /// 经 CS_MONITOR 宣告给服务端。服务端未声明支持扩展客户端数据时自动退回单显示器。</param>
    public static RdpClient Connect(
        string host, int port, string user, string password, Action<string> log,
        string? expectedFingerprint = null, int width = DefaultWidth, int height = DefaultHeight,
        RdpProtocol requestedProtocols = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx,
        bool driveRedirection = false, ProxyRecord? proxy = null,
        bool driveWritable = false, bool clipboard = true, bool audio = false,
        bool skipNla = false, int timeoutSeconds = 0, CancellationToken cancellationToken = default,
        Func<RdpCertificateVerification, bool>? certificateAcceptor = null, bool udpTransport = false,
        string? serialPort = null, bool multiMonitor = false, uint performanceFlags = 0)
    {
        RdpConnection? conn = null;
        var timing = Stopwatch.StartNew();
        CancellationTokenRegistration interrupt = default;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            conn = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = host,
                Port = port,
                // 三个都请求出去让服务端挑:能纯 TLS 就用 TLS,服务端强制 NLA(只请求 TLS 会被
                // 当场拒成失败码 5)就落到 Hybrid。下面按服务端实际选中的那一个决定要不要跑 CredSSP。
                // 调用方也可以把它钉成单个 TLS 来强制跳过 NLA(验证纯 TLS 全链时用)。
                RequestedProtocols = skipNla ? RdpProtocol.Tls : requestedProtocols,
                ExpectedFingerprint = expectedFingerprint,
                CertificateAcceptor = certificateAcceptor,
                TimeoutSeconds = timeoutSeconds > 0 ? timeoutSeconds : 15,
                Proxy = proxy,
                CancellationToken = cancellationToken,
                // 只有显式启用 RDP-UDP 或多显示器时才向服务端要「扩展客户端数据」(RDP_NEG_RSP.flags 的 0x01):
                // 前者用 CS_MULTITRANSPORT,后者用 CS_MONITOR,两者都是扩展客户端数据块。
                // 默认连接保持原样,不改变已有链路的协商报文。
                ExtendedClientData = udpTransport || multiMonitor,
                Log = log,
            });
            cancellationToken.ThrowIfCancellationRequested();

            // 后面的 CredSSP 与 MCS 握手同样是同步读写,取消时关连接把它们从阻塞里叫醒。
            interrupt = cancellationToken.Register(() =>
            {
                try
                {
                    conn.Dispose();
                }
                catch
                {
                    // 关连接只是为了让阻塞读提前返回
                }
            });

            // 用户名支持 DOMAIN\user;user@domain 按 UPN 原样作用户名(域留空)。
            var credentials = RdpCredentials.Split(user);
            var nla = conn.Result.Protocol is RdpProtocol.Hybrid or RdpProtocol.HybridEx;

            // 服务端选了 CredSSP/Hybrid:MCS 之前必须先在这条 TLS 隧道上把 NLA 走完,
            // 否则第一个 MCS 报文就会被服务端直接断掉。
            if (nla)
            {
                timing.Restart();
                log($"RDP 服务端要求 NLA,开始 CredSSP 身份验证(账户 {credentials.Display})");
                RdpCredSsp.Authenticate(conn, credentials.User, credentials.Domain, password, log);
                log($"[rdp-timing] nla={timing.ElapsedMilliseconds}ms");
                cancellationToken.ThrowIfCancellationRequested();
            }

            var client = new RdpClient(conn, width, height, log);
            client._rdpdrDriveRedir = driveRedirection;
            client._rdpdrWritable = driveRedirection && driveWritable;
            client._clipboardEnabled = clipboard;
            client._audioEnabled = audio;
            client._udpTransportEnabled = udpTransport;
            client._rdpdrSerialPort = string.IsNullOrWhiteSpace(serialPort) ? null : serialPort.Trim();
            client._multiMonitorEnabled = multiMonitor;
            client._performanceFlags = performanceFlags;
            timing.Restart();
            client.Handshake(credentials, password, nla);
            log($"[rdp-timing] mcs+activation={timing.ElapsedMilliseconds}ms");
            cancellationToken.ThrowIfCancellationRequested();

            // 握手完成:取消注册到此为止,之后关闭会话不再受建连令牌影响。
            interrupt.Dispose();
            client.Start();
            var result = client;
            conn = null;
            return result;
        }
        catch (Exception ex) when (cancellationToken.IsCancellationRequested)
        {
            interrupt.Dispose();
            conn?.Dispose();
            throw new OperationCanceledException("RDP 连接已取消", ex, cancellationToken);
        }
        catch
        {
            interrupt.Dispose();
            conn?.Dispose();
            throw;
        }
    }

    // ---- 握手 ----

    private void Handshake(RdpCredentials credentials, string password, bool nla)
    {
        // 握手阶段是一次次「发一条、等一条」,这里要的是长超时;
        // 等到 500ms 轮询节拍去等 Demand Active,会把正常延迟误判成没数据。
        _conn.Stream.ReadTimeout = 10000;

        // CS_CORE.serverSelectedProtocol 必须原样回写 X.224 协商里服务端真正选中的那个值
        // (MS-RDPBCGR 2.2.1.3.1)。这一步写错,服务端在 MCS 交接处会直接断连:
        //   纯 TLS(0x01)写 0x01、CredSSP/HYBRID(0x02)写 0x02、HybridEx(0x08)写 0x08。
        // 之前这里靠枚举分支映射,服务端选 0x08 时被落到「Hybrid」分支写成 0x02,直接被断。
        // 所以优先用服务端回的原始值,只有拿不到时才退回映射。
        var selectedProtocol = _conn.Result.SelectedProtocolRaw;
        if (selectedProtocol == 0)
        {
            selectedProtocol = _conn.Result.Protocol switch
            {
                RdpProtocol.HybridEx => 0x00000008,
                RdpProtocol.Hybrid => 0x00000002,
                _ => 0x00000001,
            };
        }

        // 多显示器:两台并排虚拟显示器(总桌面尺寸与窗格一致)。CS_MONITOR 是扩展客户端数据块,
        // 只有服务端在 RDP_NEG_RSP 里声明支持(0x01)才能发;否则退回单显示器。
        IReadOnlyList<RdpMonitor>? monitors = null;
        if (_multiMonitorEnabled)
        {
            if (_conn.Result.ExtendedClientData)
            {
                monitors = RdpDynamicChannel.SplitMonitors(_frame.Width, _frame.Height);
                _multiMonitorActive = true;
                var totalWidth = monitors[^1].Left + monitors[^1].Width;
                var totalHeight = monitors[0].Height;
                if (totalWidth != _frame.Width || totalHeight != _frame.Height)
                {
                    _frame = new RdpFramebuffer(totalWidth, totalHeight);
                    _log($"RDP 多显示器:桌面尺寸对齐到 {totalWidth}x{totalHeight}");
                }
                _log($"RDP 多显示器:宣告 {monitors.Count} 台并排显示器" +
                    $"(每台 {monitors[0].Width}x{monitors[0].Height},虚拟桌面 {totalWidth}x{totalHeight})");
            }
            else
            {
                _log("RDP 多显示器:服务端没声明支持扩展客户端数据,退回单显示器");
            }
        }

        // 只有本次显式启用 RDP-UDP 且服务端回 RDP_NEG_RSP 声明支持扩展客户端数据时才带
        // CS_MULTITRANSPORT;老服务端看到多出来的未知 GCC 块会直接拒绝连接。
        var initial = RdpMcs.BuildConnectInitial((ushort)_frame.Width, (ushort)_frame.Height,
            serverSelectedProtocol: selectedProtocol,
            multitransport: _udpTransportEnabled && _conn.Result.ExtendedClientData,
            monitors: monitors);
        _conn.WriteTpkt(initial);
        _log($"发出 MCS Connect Initial({initial.Length + 4} 字节,serverSelectedProtocol=0x{selectedProtocol:X}),等 Connect Response");
        var connectResponse = ReadConnectResponse(nla);
        if (Environment.GetEnvironmentVariable("TALOS_DUMP_MCS") == "1")
            _log($"MCS Connect Response({connectResponse.Length} 字节): {Convert.ToHexString(connectResponse)}");
        var info = RdpMcs.ParseConnectResponse(connectResponse);
        if (info.Result != 0)
            throw new RdpException($"MCS 连接被服务端拒绝(结果码 {info.Result})");

        _ioChannel = info.IoChannelId;
        _channelChunkSize = info.ChannelChunkSize;
        _serverMultitransport = info.MultitransportFlags;
        _messageChannel = info.MessageChannelId;
        BindChannelNames(info);
        _log($"RDP MCS 已建立: {info}");

        // Erect Domain 没有确认包,发完就往下走。
        _conn.WriteTpkt(RdpMcs.BuildErectDomainRequest());

        _conn.WriteTpkt(RdpMcs.BuildAttachUserRequest());
        _userId = RdpMcs.ParseAttachUserConfirm(RdpConnection.ReadTpkt(_conn.Stream, _log));
        _log($"RDP 已挂上用户通道 userId={_userId}");

        // 顺序有讲究:先自己的用户通道,再 I/O 通道,最后才是各虚拟通道。
        // 服务端回了 SC_MCS_MSGCHANNEL(声明过 CS_MCS_MSGCHANNEL 才会有)的话,
        // 把消息通道也加进去 —— Server Initiate Multitransport Request 走的就是它,
        // MCS 不加入这条通道就收不到上面的数据。
        var targets = new List<ushort> { _userId, info.IoChannelId };
        targets.AddRange(info.VirtualChannels);
        if (info.MessageChannelId != 0)
            targets.Add(info.MessageChannelId);
        JoinChannels(_userId, targets, packet => _conn.WriteTpkt(packet), () => RdpConnection.ReadTpkt(_conn.Stream, _log), _log);
        _log($"RDP 通道已加入 {targets.Count} 个(含虚拟通道 {string.Join(",", info.VirtualChannels)})");

        var clientInfo = RdpClientInfo.Build(credentials.Domain, credentials.User, password,
            performanceFlags: _performanceFlags);
        _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, _ioChannel, clientInfo));
        _log($"RDP 凭据已发出(用户 {credentials.Display}),等服务端下发能力协商");

        // 之后服务端随时可能安静,改成短超时把「没动静」变成可轮询的节拍。
        _conn.Stream.ReadTimeout = 500;
        Bootstrap();

        _alive = true;
        _log($"RDP 会话就绪 shareId=0x{_shareId:X8} 桌面 {_frame.Width}x{_frame.Height}");

        var lockState = RdpKeyboardState.Read();
        SendRaw(RdpInput.BuildFastPathSync(lockState.NumLock, lockState.CapsLock, lockState.ScrollLock));
        _log($"RDP 初始键盘同步事件已发(NumLock={lockState.NumLock} CapsLock={lockState.CapsLock} ScrollLock={lockState.ScrollLock})");
        if (!RdpDiagnostics.CliprdrLateCaps) SendClipCapabilities(ownIntent: true);
    }

    // MS-RDPBCGR 1.3.1.1 允许批量发送 Join 请求，全部确认后才发 Client Info。
    internal static void JoinChannels(ushort user, IReadOnlyList<ushort> channels, Action<byte[]> send,
        Func<byte[]> receive, Action<string> log)
    {
        foreach (var channel in channels) send(RdpMcs.BuildChannelJoinRequest(user, channel));
        foreach (var channel in channels)
        {
            var confirm = receive();

            // T.125 ChannelJoinConfirm:首字节 0x3E(APPLICATION 15)、紧跟 result(0=成功),
            // 失败时末尾没有 channelId 字段、只剩 requested,所以只比末尾通道号会把失败当成功。
            var isConfirm = confirm.Length >= 9 && (confirm[7] & 0xFC) == 0x3C;
            var result = isConfirm ? confirm[8] : 0xFF;
            if (!isConfirm || result != 0)
                log($"RDP 通道 {channel} 加入失败(result={result}, 原文 {Convert.ToHexString(confirm)})");
            else if (((confirm[^2] << 8) | confirm[^1]) != channel)
                log($"RDP 通道 {channel} 的加入回执通道号对不上({Convert.ToHexString(confirm)}),先继续");
        }
    }

    /// <summary>
    /// 读 MCS Connect Response。NLA 走完时服务端可能先发一条收尾 TSRequest(DER,0x30 开头):
    /// 成功(errorCode=0)就吞掉继续读 TPKT;失败则翻译成明确的 NLA 错误。
    /// </summary>
    private byte[] ReadConnectResponse(bool nla)
    {
        if (!nla)
            return RdpConnection.ReadTpkt(_conn.Stream, _log);

        try
        {
            return RdpConnection.ReadTpkt(_conn.Stream, _log, stream => RdpCredSsp.HandleServerFinal(stream, _log));
        }
        catch (RdpException ex) when (ex.Message.Contains("提前关闭"))
        {
            // 这条消息刻意不含「提前关闭」:RemotePane.IsTransient 会把带这个词的错误当偶发故障重连,
            // 而凭据被拒重试多少次都一样。
            throw new RdpException(
                "NLA 身份验证失败:服务端在身份验证后关闭了连接,请检查用户名、密码、域是否正确," +
                "以及账户是否被锁定、禁用或密码已过期。", ex);
        }
    }

    /// <summary>读帧直到 Demand Active 处理完(此时会话才算建立),顺带把之前来的 PDU 都过一遍。</summary>
    private void Bootstrap()
    {
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (_shareId == 0)
        {
            if (DateTime.UtcNow > deadline)
                throw new RdpException("服务端一直没有下发 Demand Active,会话协商没有完成");

            RdpFrame? frame;
            try
            {
                frame = _reader.Read();
            }
            catch (Exception ex) when (IsReadTimeout(ex))
            {
                continue;      // 只是这会儿没数据
            }

            HandleFrame(frame);
        }
    }

    /// <summary>
    /// 读线程。先等窗格把 <see cref="Frame"/> 挂上:画面是服务端主动推的,
    /// 握手刚结束那几帧正好落在「Connect 返回」和「挂回调」之间的话,首屏就得再等一次重绘。
    /// </summary>
    private void Start()
    {
        _loop = new Thread(Pump)
        {
            IsBackground = true,
            Name = "rdp-read",
        };
        _loop.Start();
    }

    /// <summary>
    /// 诊断:累计收到的帧数(快慢路径都算)。用来判断「服务端到底有没有往回发字节」——
    /// 某段时间里这个数一动不动,就说明对端一个字都没发,不是我们解错了。
    /// </summary>
    public long FramesReceived => Interlocked.Read(ref _framesReceived);

    /// <summary>慢路径/快路径累计收到的 RDP 帧数(探针用:区分服务端来的是哪条路)。</summary>
    public int SlowFrames => _reader.SlowPathFrames;
    public int FastFrames => _reader.FastPathFrames;

    /// <summary>诊断开关:环境变量 TALOS_RDP_READTRACE=1 时逐条打印收到的 RDP 帧头。</summary>
    private static readonly bool ReadTrace =
        Environment.GetEnvironmentVariable("TALOS_RDP_READTRACE") == "1";

    /// <summary>
    /// 画面走的是哪条路径:GFX(Graphics Pipeline)还是旧的 RDPEGDI 位图。
    ///
    /// 【为什么要有这个】这两条路的帧率差着数量级 —— 实测同一台服务端、同样 20 秒窗口:
    /// 走 GFX(CA_PROGRESSIVE)约 6 fps,走旧位图路径约 30 fps。
    /// 而服务端选哪条,取决于我们报的能力集(报 AVC420 会让它退回旧位图路径)。
    /// 所以「现在走的是哪条」是排查画面不顺时的第一手事实。
    /// </summary>
    public string FramePath => _gfx is null
        ? "RDPEGDI 位图(未启用 GFX)"
        : $"GFX {(_gfx.Stats.FramesDecoded > 0 ? "CA_PROGRESSIVE" : "待定")}" +
          $" 帧={_gfx.Stats.Frames} 解出={_gfx.Stats.FramesDecoded}";

    /// <summary>GFX 渲染统计的快照。没启用 GFX 时是 null。</summary>
    public RdpGfxRenderStats? GfxStats => _gfx?.Stats;

    /// <summary>累计收到的位图更新批数(RDPEGDI 路径)。</summary>
    public long DecodePduCount => _decodePdus;

    /// <summary>累计的位图解码块数(RDPEGDI 路径:平面 + 交错 RLE)。</summary>
    public long DecodeBlockCount => _decodePlanar + _decodeRle;

    private long _framesReceived;

    private void Pump()
    {
        var graceUntil = DateTime.UtcNow.AddSeconds(2);
        while (_alive && Frame is null && DateTime.UtcNow < graceUntil)
            Thread.Sleep(10);

        try
        {
            while (_alive)
            {
                // 隧道线程只负责收;drdynvc/GFX 状态都在 Pump 线程处理,先喂掉隧道攒下的数据。
                DrainTunnelInbox();
                RetryLayoutIfNeeded();

                RdpFrame? frame;
                try
                {
                    frame = _reader.Read();
                }
                catch (Exception ex) when (IsReadTimeout(ex))
                {
                    // 读超时是「静下来了」的节拍之一:动画收尾后服务端偶尔会漏发
                    // 最终重绘(半透明窗口轮廓冻在画面上),靠这里对这一波改过的区域补一条
                    // Refresh Rect,让服务端按真实桌面合成重画那一块。
                    TryIdleHeal();
                    ReportPerformance();
                    continue;
                }

                Interlocked.Increment(ref _framesReceived);
                if (ReadTrace)
                {
                    var head = frame.Payload.AsSpan(0, Math.Min(8, frame.Payload.Length));
                    _log($"RDP 读 t={GfxClock.ElapsedMilliseconds}ms {(frame.IsFastPath ? "快" : "慢")} {frame.Payload.Length} 字节 首 {Convert.ToHexString(head)}");
                }
                HandleFrame(frame);

                // 服务端可能一直有零碎报文(指针/输入确认/通道数据)让读永不超时,
                // 所以每过一帧也查一次:判定器自己看「距上次大改动有没有静够」。
                TryIdleHeal();
                ReportPerformance();
            }
        }
        catch (Exception ex)
        {
            if (_alive)
            {
                _log($"RDP 读循环结束: {ex.Message}");
                Status?.Invoke("连接断开: " + ex.Message);
            }
        }
        finally
        {
            var wasAlive = _alive;
            _alive = false;
            ReportPerformance(force: true);
            if (wasAlive)
                Closed?.Invoke(1);
        }
    }

    /// <summary>
    /// 如果在读循环里调:命中「大改动后静够久」就给服务端补一条局部 Refresh Rect。
    /// </summary>
    private void TryIdleHeal()
    {
        if (RdpDiagnostics.IdleHealDisabled)
            return;

        if (_idleHeal.TryTakeIdleRefresh(Environment.TickCount64, out var idleFrames, out var healRect))
        {
            _log($"RDP 画面更新 {idleFrames} 帧后静止,补发重绘请求 {healRect}(防动画收尾残影)");
            RequestRefresh(healRect);
        }
    }

    /// <summary>读超时(Socket 层)不是断链:断链是 RST/FIN,错误码不是这两个,仍然当致命。</summary>
    private static bool IsReadTimeout(Exception ex) =>
        ex is TimeoutException ||
        ex.InnerException is SocketException { SocketErrorCode: SocketError.TimedOut or SocketError.WouldBlock };

    /// <summary>
    /// 诊断开关:逐块打印收到的位图矩形。默认关,只在排查「某片区域没人画」时打开。
    /// </summary>
    /// <summary>
    /// 收到一块位图贴片时的回调,参数是贴片本身(诊断用,默认 null)。
    /// 用来把服务端发的贴片原样 dump 出来,对比「画面正常」和「画面是花的」两次会话的差别。
    /// </summary>
    public Action<RdpBitmapRect>? TileReceived;

    /// <summary>
    /// 收到整条位图更新时的原始字节(TS_BITMAP_DATA,含 updateType/count/各项头)。
    /// 排查码流错位时需要它:贴片是从里面切出来的,切错偏移就解不出画面。
    /// </summary>
    public Action<byte[]>? RawBitmapData;

    /// <summary>
    /// 收到 FastPath 帧时的回调,参数是这一帧里解析出来的所有 update。
    /// 排查「服务端把位图更新分片了」时需要它:fragment 不为 0 就说明是分片。
    /// </summary>
    public Action<IReadOnlyList<FastPathUpdate>>? FastPathUpdates;

    public bool TraceBitmaps { get; set; }

    private int _tracedSamples;

    // ---- 发 PDU ----

    /// <summary>客户端→服务端的会话 PDU:套 MCS Send Data Request 再套 TPKT。</summary>
    private void SendSharePdu(byte[] pdu)
    {
        lock (_sendLock)
        {
            _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, _ioChannel, pdu));
        }
    }

    /// <summary>输入走 FastPath:不套 TPKT/X.224/MCS,整条 PDU 自己就是最外层。</summary>
    private void SendRaw(byte[] pdu)
    {
        lock (_sendLock)
        {
            if (!_alive)
                return;
            _conn.WriteRaw(pdu);
        }
    }

    private void ConfirmActive(byte[] rdp, ushort serverChannel)
    {
        var demand = RdpCapabilities.ParseDemandActive(rdp);
        _shareId = demand.ShareId;

        // 尺寸以服务端 Bitmap 能力集里写的为准:首次连接是它按 Client Core Data 定的,
        // 改过分辨率之后是它按显示器布局重算的。自己另存一份早晚会和它打架。
        var width = demand.DesktopWidth > 0 ? demand.DesktopWidth : _frame.Width;
        var height = demand.DesktopHeight > 0 ? demand.DesktopHeight : _frame.Height;
        var resized = width != _frame.Width || height != _frame.Height;

        _log($"RDP Demand Active: shareId=0x{demand.ShareId:X8} 服务端通道={serverChannel} {demand}");

        var (bitmapCaps, _) = RdpCapabilities.FilterCapabilityBytes(rdp, [2]);
        _log($"   服务端位图能力集: {Convert.ToHexString(bitmapCaps)}");

        // 每次激活都是新的绘图基线，包括同尺寸的会话重激活。
        // 旧的像素覆盖/纯色复核不能授权新一轮初始化填充。
        _frame = new RdpFramebuffer(width, height);
        if (resized)
        {
            _log($"RDP 桌面尺寸切到 {width}x{height}");
        }

        SendSharePdu(RdpCapabilities.BuildConfirmActive(
            _userId, _shareId, serverChannel, (ushort)width, (ushort)height, 0,
            soundEnabled: _audioEnabled && PlatformServices.Audio is { IsAvailable: true }));

        // 能力协商之后服务端就等这四件套;顺序按参考实现来,漏了 Refresh Rect 会一直黑屏。
        SendSharePdu(RdpSharePdus.BuildSynchronize(_userId, _shareId, _userId));
        SendSharePdu(RdpSharePdus.BuildControlCooperate(_userId, _shareId));
        SendSharePdu(RdpSharePdus.BuildControlRequestControl(_userId, _shareId));
        SendSharePdu(RdpSharePdus.BuildFontList(_userId, _shareId));
        SendRefreshRect(0, 0, (ushort)(width - 1), (ushort)(height - 1));
        _log("RDP Confirm Active + 同步/协作/控制权/字体表 + 全屏重绘请求已发");

        // 剪贴板这路按规范是服务端先开口,而且它开两句:CB_CLIP_CAPS(0x0007)紧接着
        // CB_MONITOR_READY(0x0001),中间不等本端 —— 真机上这两条只差 2ms。本端的能力集、
        // 临时目录、格式表全都在就绪通知之后才发(见 HandleCliprdr)。抢在就绪之前发,
        // 服务端的 rdpclip 不认,初始化收不了尾,此后远端复制什么都不推过来。

        // 改过尺寸时窗格还按旧画布画着:先推一帧新尺寸的空画面,让它重建位图。
        Emit(0, 0, width, height, resized: true);

        // 重激活期间攒下的最后一个目标尺寸(窗口可能还在拖),这时才是能发的时候。
        _reactivating = false;
        if (_layoutInFlight is { } sent && sent.Width == width && sent.Height == height)
            _layoutInFlight = null;
        if (_pendingResize is { } pending)
        {
            _pendingResize = null;
            if (pending.Width != width || pending.Height != height)
                SendMonitorLayout(pending.Width, pending.Height);
        }
    }

    private void SendRefreshRect(ushort left, ushort top, ushort right, ushort bottom)
    {
        SendSharePdu(RdpSharePdus.BuildRefreshRect(_userId, _shareId, left, top, right, bottom));
    }

    // ---- IRemoteSession ----

    public void RequestFullUpdate()
    {
        Interlocked.Exchange(ref _fullUpdateRequested, 1);
        lock (_sendLock)
        {
            var target = _frame;
            if (RequestRefresh(new GfxRect(0, 0, target.Width, target.Height)))
                Interlocked.Exchange(ref _firstImageRefreshTarget, target);
        }
    }

    /// <summary>请求服务端重绘指定区域(局部 Refresh Rect;整屏走 <see cref="RequestFullUpdate"/>)。</summary>
    private bool RequestRefresh(GfxRect rect)
    {
        if (!_alive || _shareId == 0 || _frame.Width <= 0 || _frame.Height <= 0 ||
            rect.Width <= 0 || rect.Height <= 0)
            return false;

        try
        {
            var left = Math.Clamp(rect.X, 0, _frame.Width - 1);
            var top = Math.Clamp(rect.Y, 0, _frame.Height - 1);
            var right = Math.Clamp(rect.X + rect.Width - 1, left, _frame.Width - 1);
            var bottom = Math.Clamp(rect.Y + rect.Height - 1, top, _frame.Height - 1);
            SendRefreshRect(
                (ushort)Math.Min(left, ushort.MaxValue), (ushort)Math.Min(top, ushort.MaxValue),
                (ushort)Math.Min(right, ushort.MaxValue), (ushort)Math.Min(bottom, ushort.MaxValue));
            return true;
        }
        catch (Exception ex)
        {
            _log($"RDP 请求重绘失败: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 把远端桌面改成指定像素尺寸(窗口大小变了时调)。
    /// 走 MS-RDPEDISP:在显示器布局通道上发一条 MONITOR_LAYOUT,服务端自己走
    /// Deactivate/Reactivate,新尺寸随后从它下发的 Demand Active 里确认回来。
    /// </summary>
    public void Resize(int width, int height)
    {
        if (!_alive || _shareId == 0)
            return;

        // 多显示器下每台至少 200 宽:两台并排总宽下限 400,否则每台会被服务端夹到 200。
        var minWidth = _multiMonitorActive ? RdpDynamicChannel.MinMonitorSize * 2 : MinWidth;
        var targetWidth = ClampEven(width, minWidth, MaxWidth);
        var targetHeight = ClampEven(height, MinHeight, MaxHeight);
        if (targetWidth == _frame.Width && targetHeight == _frame.Height)
            return;

        // 正在等服务端重激活时再发一条布局它不会理:先记下最新目标,等新尺寸确认回来再补发。
        // 窗口拖动会连着来好几条,不排队的话中间那几条全部丢掉,最后停在错误尺寸上。
        // 但重激活超过 3 秒还没转回来(服务端没回 Demand Active)就当它不会回了,照发不误。
        if (_reactivating && DateTime.UtcNow - _reactivatingSince < TimeSpan.FromSeconds(3))
        {
            _pendingResize = (targetWidth, targetHeight);
            _log($"RDP 服务端正在重激活,{targetWidth}x{targetHeight} 排队等它完成");
            return;
        }

        SendMonitorLayout(targetWidth, targetHeight);
    }

    /// <summary>
    /// 布局请求发出两秒还没见于服务端就重发。服务端会话刚起时偶发把第一条布局请求吞掉
    /// (UDP 隧道已 ACK、日志也无报错,尺寸就是不变),重发一次通常就能落地。
    /// </summary>
    private void RetryLayoutIfNeeded()
    {
        if (_layoutInFlight is not { } target)
            return;
        if (_frame.Width == target.Width && _frame.Height == target.Height)
        {
            _layoutInFlight = null;
            return;
        }
        if (_reactivating || (DateTime.UtcNow - _layoutSentAt).TotalSeconds < LayoutRetrySeconds)
            return;
        if (_layoutRetries >= LayoutMaxRetries)
        {
            _layoutInFlight = null;
            _log($"RDP 服务端没确认 {target.Width}x{target.Height} 的尺寸变化,已重试 {LayoutMaxRetries} 次,不再重发");
            return;
        }

        _layoutRetries++;
        _log($"RDP 尺寸 {target.Width}x{target.Height} 还没等到服务端确认,重发布局(第 {_layoutRetries} 次)");
        SendMonitorLayout(target.Width, target.Height, retry: true);
    }

    private void SendMonitorLayout(int targetWidth, int targetHeight, bool retry = false)
    {
        if (_drdynvcChannel is not { } drdynvc || _displayChannel is not { } display)
        {
            // 通道还没建起来(连接初期服务端建通道有早有晚)时先记下目标,
            // 等能力集到了再补发,免得这一次改尺寸白丢。
            _pendingResize = (targetWidth, targetHeight);
            _log($"RDP 服务端还没开显示器布局通道,{targetWidth}x{targetHeight} 先记下,等通道就绪再发");
            return;
        }

        try
        {
            // 服务端能力集明说只支持单台显示器时,多显示器会话也只能按单屏发布局。
            var useMulti = _multiMonitorActive && (_serverMaxMonitors == 0 || _serverMaxMonitors >= 2);
            if (_multiMonitorActive && !useMulti && !_multiMonitorFallbackNoted)
            {
                _multiMonitorFallbackNoted = true;
                _log($"RDP 显示器布局:服务端能力集只支持 {_serverMaxMonitors} 台显示器,后续改尺寸按单显示器发");
            }

            RdpMonitor[]? monitors = useMulti
                ? RdpDynamicChannel.SplitMonitors(targetWidth, targetHeight)
                : null;
            var layout = monitors is not null
                ? RdpDynamicChannel.BuildMonitorLayout(monitors)
                : RdpDynamicChannel.BuildMonitorLayout(targetWidth, targetHeight);
            SendChannelData(drdynvc, RdpDynamicChannel.BuildData(display, layout));
            if (!retry || _layoutInFlight is not { } old || old.Width != targetWidth || old.Height != targetHeight)
                _layoutRetries = 0;
            _layoutInFlight = (targetWidth, targetHeight);
            _layoutSentAt = DateTime.UtcNow;
            var size = monitors is not null
                ? $"多显示器并排 {monitors.Length} 台(每台 {monitors[0].Width}x{monitors[0].Height},虚拟桌面 {targetWidth}x{targetHeight})"
                : $"{targetWidth}x{targetHeight}";
            _log($"RDP 请求远端桌面改成 {size}" +
                $"(布局 PDU {layout.Length} 字节: {Convert.ToHexString(layout.AsSpan(0, Math.Min(16, layout.Length)))})");
        }
        catch (Exception ex)
        {
            _log($"RDP 改分辨率失败: {ex.Message}");
        }
    }

    /// <summary>服务端对奇数尺寸会自己向下对齐,先对齐成偶数省一次回环。</summary>
    private static int ClampEven(int value, int min, int max) => Math.Clamp(value, min, max) & ~1;

    public void SendKey(bool down, int keysym)
    {
        if (!_alive || !RdpKeymap.TryMap(keysym, out _, out _, out _))
            return;

        EnqueueInput(InputOp.KeyEvent(down, keysym));
    }

    private void SendKeyCore(bool down, int keysym)
    {
        if (!_alive || !RdpKeymap.TryMap(keysym, out var scanCode, out var extended, out var extended1))
            return;

        try
        {
            SendRaw(RdpInput.BuildFastPathKey(scanCode, down, extended, extended1));
        }
        catch (Exception ex)
        {
            _log($"RDP 发送按键失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 注入通道的文本(远控软件的 KEYEVENTF_UNICODE、屏幕键盘、语音输入)。
    /// 这些字符没有扫描码,只能走 FastPath 的 Unicode 事件:服务端按字符直接注入,
    /// 不经过键盘布局 —— 中文、表情这类才进得去。
    ///
    /// 一个 UTF-16 码元一件 down+up;代理对(表情)是两个码元,服务端自己拼。
    /// 事件成对切 PDU:一条 FastPath 输入最多 15 件,按 14 件一组切,
    /// 保证 down/up 不会被拆到两条 PDU 的边界上。
    /// </summary>
    public void SendText(string text)
    {
        if (!_alive || string.IsNullOrEmpty(text))
            return;

        EnqueueInput(InputOp.TextEvent(text));
    }

    private void SendTextCore(string text)
    {
        if (!_alive || string.IsNullOrEmpty(text))
            return;

        try
        {
            var events = new List<byte[]>(RdpInput.MaxEventsPerFastPathInput);

            void FlushIfFull()
            {
                if (events.Count >= RdpInput.MaxEventsPerFastPathInput - 1)
                {
                    SendRaw(RdpInput.BuildFastPathInput(events.ToArray()));
                    events.Clear();
                }
            }

            void AddKey(ushort scanCode)
            {
                events.Add(RdpInput.KeyEvent(scanCode, down: true));
                events.Add(RdpInput.KeyEvent(scanCode, down: false));
                FlushIfFull();
            }

            for (var i = 0; i < text.Length; i++)
            {
                var ch = text[i];

                // 控制字符:\r \n \t \b ESC 按物理键位送服务端才认;其余控制符没有键位,丢掉。
                // \r\n 合成一次 Enter,不敲出空行。
                if (char.IsControl(ch))
                {
                    switch (ch)
                    {
                        case '\r':
                            if (i + 1 < text.Length && text[i + 1] == '\n')
                                i++;
                            AddKey(0x1C);
                            break;
                        case '\n':
                            AddKey(0x1C);
                            break;
                        case '\t':
                            AddKey(0x0F);
                            break;
                        case '\b':
                            AddKey(0x0E);
                            break;
                        case '\u001b':
                            AddKey(0x01);
                            break;
                    }
                    continue;
                }

                events.Add(RdpInput.UnicodeEvent(ch, down: true));
                events.Add(RdpInput.UnicodeEvent(ch, down: false));
                FlushIfFull();
            }

            if (events.Count > 0)
                SendRaw(RdpInput.BuildFastPathInput(events.ToArray()));
        }
        catch (Exception ex)
        {
            _log($"RDP 发送文本失败: {ex.Message}");
        }
    }

    /// <summary>
    /// 鼠标:窗格给的是 X11 掩码(1 左 / 2 中 / 4 右),RDP 那边是独立的按键位。
    /// 这里按状态差分出事件序列,一条 PDU 里带多个事件,省往返。
    ///
    /// 按钮事件**不能**带 <see cref="RdpPointer.Move"/>:实测这台服务端看到
    /// MOVE 位就只当「移动」处理,按键位被忽略 —— 现象是光标会动、但怎么点都没反应。
    /// 位置变化单独发一条 MOVE 事件(同一 PDU 里排在前面),和参考实现一致。
    /// </summary>
    public void SendPointer(int x, int y, int buttons)
    {
        if (!_alive)
            return;

        EnqueueInput(InputOp.PointerAt(x, y, buttons));
    }

    private void SendPointerCore(int x, int y, int buttons)
    {
        if (!_alive)
            return;

        var px = (ushort)Math.Clamp(x, 0, _frame.Width - 1);
        var py = (ushort)Math.Clamp(y, 0, _frame.Height - 1);

        var changed = buttons ^ _lastButtons;
        var events = new List<byte[]>(4);

        if (_lastX != px || _lastY != py)
            events.Add(RdpInput.MouseEvent(RdpPointer.Move, px, py));

        if ((changed & 1) != 0)
            events.Add(ButtonEvent(RdpPointer.Button1, (buttons & 1) != 0, px, py));
        if ((changed & 2) != 0)
            events.Add(ButtonEvent(RdpPointer.Button3, (buttons & 2) != 0, px, py));   // 中键 = BUTTON3
        if ((changed & 4) != 0)
            events.Add(ButtonEvent(RdpPointer.Button2, (buttons & 4) != 0, px, py));   // 右键 = BUTTON2

        _lastButtons = buttons;
        _lastX = px;
        _lastY = py;

        if (events.Count == 0)
            return;

        try
        {
            SendRaw(RdpInput.BuildFastPathInput(events.ToArray()));
        }
        catch (Exception ex)
        {
            _log($"RDP 发送鼠标失败: {ex.Message}");
        }
    }

    private static byte[] ButtonEvent(ushort buttonFlag, bool down, ushort x, ushort y) =>
        RdpInput.MouseEvent((ushort)(buttonFlag | (down ? RdpPointer.Down : 0)), x, y);

    public void SendWheel(int x, int y, int buttons, int delta)
    {
        if (!_alive || delta == 0)
            return;

        EnqueueInput(InputOp.WheelEvent(x, y, delta));
    }

    /// <summary>横向滚轮:delta 为正向右、为负向左。</summary>
    public void SendHWheel(int x, int y, int buttons, int delta)
    {
        if (!_alive || delta == 0)
            return;

        EnqueueInput(InputOp.HWheelEvent(x, y, delta));
    }

    private void SendWheelCore(int x, int y, int delta, bool horizontal = false)
    {
        if (!_alive || delta == 0)
            return;

        // 一格 = WHEEL_DELTA(120)。零碎增量先攒着,凑满一格才发。
        // 反向时丢掉上一方向的零头,不然往回滚的第一格会被它抵掉。
        var remainder = horizontal ? _hwheelRemainder : _wheelRemainder;
        if (remainder != 0 && Math.Sign(remainder) != Math.Sign(delta))
            remainder = 0;

        var total = remainder + delta;
        var notches = total / 120;
        remainder = total - notches * 120;
        if (horizontal)
            _hwheelRemainder = remainder;
        else
            _wheelRemainder = remainder;
        if (notches == 0)
            return;

        var px = (ushort)Math.Clamp(x, 0, _frame.Width - 1);
        var py = (ushort)Math.Clamp(y, 0, _frame.Height - 1);

        try
        {
            // 一条 PDU 里的滚轮事件最多带 2 格(9 位补码上限),格数多就排成多条 PDU。
            while (notches != 0)
            {
                var step = Math.Clamp(notches, -RdpInput.MaxNotchesPerPdu, RdpInput.MaxNotchesPerPdu);
                SendRaw(horizontal
                    ? RdpInput.BuildFastPathHWheel(step, px, py)
                    : RdpInput.BuildFastPathWheel(step, px, py));
                notches -= step;
            }
        }
        catch (Exception ex)
        {
            _log(horizontal ? $"RDP 发送横向滚轮失败: {ex.Message}" : $"RDP 发送滚轮失败: {ex.Message}");
        }
    }

    /// <summary>把一条输入事件追加到输入队列(调用线程只做入队,不碰网络)。</summary>
    private void EnqueueInput(InputOp op)
    {
        if (!_alive)
            return;

        lock (_inputLock)
        {
            if (_inputStop || !_alive)
                return;

            if (_inputThread is null)
            {
                var thread = new Thread(InputLoop)
                {
                    IsBackground = true,
                    Name = "rdp-input",
                    Priority = ThreadPriority.AboveNormal,
                };
                _inputThread = thread;
                thread.Start();
            }

            _inputQueue.AddLast(op);
        }

        _inputSignal.Set();
    }

    /// <summary>输入发送线程主循环:按 FIFO 取事件,悬停移动合并后交给核心发送。</summary>
    private void InputLoop()
    {
        while (true)
        {
            InputOp op;

            while (true)
            {
                lock (_inputLock)
                {
                    if (_inputStop)
                        return;

                    if (_inputQueue.First is null)
                        break; // 队列空:出锁等信号

                    var node = _inputQueue.First;
                    op = node.Value;
                    _inputQueue.RemoveFirst();

                    // hover 移动合并:当前没有按任何键时,连续的无按键移动只需要
                    // 最新位置 —— 中间那些位置没人会观察到,徒增网络与远端处理。
                    // 只合并「纯悬停」:一旦跨到按键/滚轮/键盘事件就停,顺序语义不变。
                    if (op.Kind == InputKind.Pointer && op.Buttons == 0 && _lastButtons == 0)
                    {
                        while (_inputQueue.First is { } next &&
                            next.Value.Kind == InputKind.Pointer && next.Value.Buttons == 0)
                        {
                            op = next.Value;
                            _inputQueue.RemoveFirst();
                        }
                    }
                }

                ExecuteInput(op);
            }

            _inputSignal.WaitOne(100);
        }
    }

    private void ExecuteInput(InputOp op)
    {
        if (!_alive)
            return;

        switch (op.Kind)
        {
            case InputKind.Pointer:
                SendPointerCore(op.X, op.Y, op.Buttons);
                break;
            case InputKind.Key:
                SendKeyCore(op.Down, op.Keysym);
                break;
            case InputKind.Text:
                if (op.Payload is not null)
                    SendTextCore(op.Payload);
                break;
            case InputKind.Wheel:
                SendWheelCore(op.X, op.Y, op.Delta);
                break;
            case InputKind.HWheel:
                SendWheelCore(op.X, op.Y, op.Delta, horizontal: true);
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        // 会话还活着就按规程先通知服务端正常断开(换成别人关连接会当成异常断线),
        // 再关连接。已经断了(读循环已退出)就不必再发。
        var wasAlive = _alive;
        _disposed = true;
        _alive = false;
        if (wasAlive)
            SendDisconnectUltimatum();

        Thread? tunnelThread;
        CancellationTokenSource? tunnelAbort;
        RdpTunnelConnection? tunnel;
        lock (_tunnelLock)
        {
            tunnelThread = _tunnelThread;
            tunnelAbort = _tunnelAbort;
            tunnel = _tunnel;
        }

        try
        {
            tunnelAbort?.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 隧道线程收尾时已经把这个 CTS 释放了
        }

        try
        {
            tunnel?.Dispose();
        }
        catch
        {
            // 关隧道只是为了让隧道读线程尽快醒来
        }

        Thread? input;
        lock (_inputLock)
        {
            _inputStop = true;
            input = _inputThread;
        }
        _inputSignal.Set();

        try
        {
            _conn.Dispose();
        }
        catch
        {
            // 关连接失败没什么可做的
        }

        if (_loop is { IsAlive: true } && _loop != Thread.CurrentThread)
            _loop.Join(500);

        if (tunnelThread is { IsAlive: true } && tunnelThread != Thread.CurrentThread)
            tunnelThread.Join(500);

        if (input is { IsAlive: true } && input != Thread.CurrentThread)
            input.Join(500);

        if (input is null || !input.IsAlive)
            _inputSignal.Dispose();

        // 接收线程停了再收尾在途的文件取回,免得两边同时碰 _clipFetchStream。
        AbortClipFileFetch();

        // 接收线程停了之后再关只读后端,免得两边同时动句柄表里的 FileStream。
        try
        {
            _rdpdrDrive?.Dispose();
        }
        catch
        {
            // 释放文件句柄失败不影响关闭流程
        }
        _rdpdrDrive = null;

        // 接收线程停了再关串口后端:它会取消并等挂起的 READ/WAIT_ON_MASK 结束再端口。
        try
        {
            _rdpdrSerial?.Dispose();
        }
        catch
        {
            // 关闭串口失败不影响关闭流程
        }
        _rdpdrSerial = null;

        // 接收线程停了再关声音播放流,免得两边同时动后端。
        try
        {
            _rdpsnd?.Dispose();
        }
        catch
        {
            // 关闭音频输出失败不影响关闭流程
        }
        _rdpsnd = null;
    }

    /// <summary>
    /// 主动断开的 MCS Disconnect Provider Ultimatum;发不出去(连接已断/写失败)就静默略过,
    /// 后面照常关连接。与其它写操作同走 _sendLock,免得和读线程回帧交错。
    /// </summary>
    private void SendDisconnectUltimatum()
    {
        try
        {
            lock (_sendLock)
            {
                _conn.WriteTpkt(RdpMcs.BuildDisconnectProviderUltimatum());
            }
        }
        catch
        {
            // 连接已断或对端不收了:关连接时自然会断开。
        }
    }
}
