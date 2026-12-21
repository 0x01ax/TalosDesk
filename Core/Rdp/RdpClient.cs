using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using TalosDesk.Hosts;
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
public sealed class RdpClient : IRemoteSession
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

    /// <summary>
    /// 驱动器映射的只读后端:宣告设备清单时按"设备 id→本地根"建好,之后每条 IRP 交它处理。
    /// 只有 <see cref="_rdpdrDriveRedir"/> 打开才会实例化,生产端默认是 null。
    /// </summary>
    private RdpRdpdrDrive? _rdpdrDrive;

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

    /// <summary>当前这份 <see cref="_localClipText"/> 是否已经报过格式表。</summary>
    private bool _localClipOffered;

    /// <summary>刚从远端取回来的文本。本机剪贴板因此变化时不再报回远端,免得两边来回弹。</summary>
    private string? _lastRemoteClipText;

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

    /// <summary>本轮文件取回走到哪一步了。</summary>
    private ClipFetchPhase _clipFetchPhase;

    /// <summary>解出来的远端文件清单,一条条按流号对序。</summary>
    private RdpClipFiles.Descriptor[] _clipFetchItems = [];

    /// <summary>短格式名模式下每条 FileContents 的格式 id(长名模式用分块报文,不走这张表)。</summary>
    private uint[] _clipFetchContentIds = [];

    /// <summary>落盘的临时目录和每条文件的目标路径(名字已消毒、去重)。</summary>
    private string _clipFetchDir = "";
    private string[] _clipFetchPaths = [];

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

    /// <summary>同一种非位图更新(FastPath)只记一次日志,不然每帧刷一屏。</summary>
    private readonly HashSet<int> _notedUpdates = [];

    private ushort _userId;
    private ushort _ioChannel;
    private uint _shareId;

    private volatile bool _alive;
    private bool _disposed;
    private Thread? _loop;
    private int _firstFrame;

    /// <summary>
    /// 「一波密集帧之后突然静止」的判定器:命中就补一条全屏 Refresh Rect,
    /// 让服务端重画全屏,盖掉动画收尾时服务端漏发最终重绘留下的陈旧像素。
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

    private enum InputKind { Pointer, Key, Text, Wheel }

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
    }

    public event Action<RemoteFrame>? Frame;
    public event Action<string>? Status;
    public event Action<int>? Closed;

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

    /// <summary>服务端指针缓存(0xB 装填,0xA 引用)。只在接收线程摸,不用加锁。</summary>
    private readonly Dictionary<ushort, RemotePointerShape> _pointerCache = new();
    private bool _notedBadPointer;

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
    public static RdpClient Connect(
        string host, int port, string user, string password, Action<string> log,
        string? expectedFingerprint = null, int width = DefaultWidth, int height = DefaultHeight,
        RdpProtocol requestedProtocols = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx,
        bool driveRedirection = false, ProxyRecord? proxy = null)
    {
        RdpConnection? conn = null;
        try
        {
            conn = RdpConnection.Connect(new RdpConnectOptions
            {
                Host = host,
                Port = port,
                // 三个都请求出去让服务端挑:能纯 TLS 就用 TLS,服务端强制 NLA(只请求 TLS 会被
                // 当场拒成失败码 5)就落到 Hybrid。下面按服务端实际选中的那一个决定要不要跑 CredSSP。
                // 调用方也可以把它钉成单个 TLS 来强制跳过 NLA(验证纯 TLS 全链时用)。
                RequestedProtocols = requestedProtocols,
                ExpectedFingerprint = expectedFingerprint,
                TimeoutSeconds = 15,
                Proxy = proxy,
                Log = log,
            });

            // 服务端选了 CredSSP/Hybrid:MCS 之前必须先在这条 TLS 隧道上把 NLA 走完,
            // 否则第一个 MCS 报文就会被服务端直接断掉。本地账户的域传空串。
            if (conn.Result.Protocol is RdpProtocol.Hybrid or RdpProtocol.HybridEx)
            {
                log("RDP 服务端要求 NLA,开始 CredSSP 身份验证");
                RdpCredSsp.Authenticate(conn, user, "", password, log);
            }

            var client = new RdpClient(conn, width, height, log);
            client._rdpdrDriveRedir = driveRedirection;
            client.Handshake(user, password);
            client.Start();
            return client;
        }
        catch
        {
            conn?.Dispose();
            throw;
        }
    }

    // ---- 握手 ----

    private void Handshake(string user, string password)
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

        var initial = RdpMcs.BuildConnectInitial((ushort)_frame.Width, (ushort)_frame.Height, serverSelectedProtocol: selectedProtocol);
        _conn.WriteTpkt(initial);
        _log($"发出 MCS Connect Initial({initial.Length + 4} 字节,serverSelectedProtocol=0x{selectedProtocol:X}),等 Connect Response");
        var info = RdpMcs.ParseConnectResponse(RdpConnection.ReadTpkt(_conn.Stream, _log));
        if (info.Result != 0)
            throw new RdpException($"MCS 连接被服务端拒绝(结果码 {info.Result})");

        _ioChannel = info.IoChannelId;
        _channelChunkSize = info.ChannelChunkSize;
        BindChannelNames(info);
        _log($"RDP MCS 已建立: {info}");

        // Erect Domain 没有确认包,发完就往下走。
        _conn.WriteTpkt(RdpMcs.BuildErectDomainRequest());

        _conn.WriteTpkt(RdpMcs.BuildAttachUserRequest());
        _userId = RdpMcs.ParseAttachUserConfirm(RdpConnection.ReadTpkt(_conn.Stream, _log));
        _log($"RDP 已挂上用户通道 userId={_userId}");

        // 顺序有讲究:先自己的用户通道,再 I/O 通道,最后才是各虚拟通道。
        var targets = new List<ushort> { _userId, info.IoChannelId };
        targets.AddRange(info.VirtualChannels);
        foreach (var channel in targets)
        {
            _conn.WriteTpkt(RdpMcs.BuildChannelJoinRequest(_userId, channel));
            var confirm = RdpConnection.ReadTpkt(_conn.Stream, _log);

            // T.125 ChannelJoinConfirm:首字节 0x3E(APPLICATION 15)、紧跟 result(0=成功),
            // 失败时末尾没有 channelId 字段、只剩 requested,所以只比末尾通道号会把失败当成功。
            var isConfirm = confirm.Length >= 9 && (confirm[7] & 0xFC) == 0x3C;
            var result = isConfirm ? confirm[8] : 0xFF;
            if (!isConfirm || result != 0)
                _log($"RDP 通道 {channel} 加入失败(result={result}, 原文 {Convert.ToHexString(confirm)})");
            else if (((confirm[^2] << 8) | confirm[^1]) != channel)
                _log($"RDP 通道 {channel} 的加入回执通道号对不上({Convert.ToHexString(confirm)}),先继续");
        }
        _log($"RDP 通道已加入 {targets.Count} 个(含虚拟通道 {string.Join(",", info.VirtualChannels)})");

        var clientInfo = RdpClientInfo.Build("", user, password);
        _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, _ioChannel, clientInfo));
        _log($"RDP 凭据已发出(用户 {user}),等服务端下发能力协商");

        // 之后服务端随时可能安静,改成短超时把「没动静」变成可轮询的节拍。
        _conn.Stream.ReadTimeout = 500;
        Bootstrap();

        _alive = true;
        _log($"RDP 会话就绪 shareId=0x{_shareId:X8} 桌面 {_frame.Width}x{_frame.Height}");

        // 能力交换的第一步由客户端开头:通道一开就主动报本端能力集,而不是等服务端那句
        // Monitor Ready(3 ms 前它的能力集刚到,回得再快也已经在人家后面了)。
        // 系统自带远程桌面和 FreeRDP 都是这个摆法:客户端 CAPS → 服务端 CAPS → 客户端 CAPS_RESPONSE →
        // 服务端 Monitor Ready。服务端那两句几乎同时发出,说明它根本没等我们,
        // 那么它的收包状态机多半是在「客户端 CAPS 应当已经在库里」的前提下跑的 ——
        // 我们直到 Monitor Ready 才补第一句,前面那轮就没人认领。
        if (!RdpDiagnostics.CliprdrLateCaps)
            SendClipCapabilities(ownIntent: true);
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
                RdpFrame? frame;
                try
                {
                    frame = _reader.Read();
                }
                catch (Exception ex) when (IsReadTimeout(ex))
                {
                    // 读超时是这条线程唯一的「静下来了」节拍:动画收尾后服务端偶尔会漏发
                    // 最终重绘(半透明窗口轮廓冻在画面上),靠这里补一条全屏 Refresh Rect,
                    // 让服务端按真实桌面合成重画一遍。
                    if (!RdpDiagnostics.IdleHealDisabled &&
                        _idleHeal.TryTakeIdleRefresh(Environment.TickCount64, out var idleFrames))
                    {
                        _log($"RDP 连续 {idleFrames} 帧后画面静止,补发全屏重绘请求(防动画收尾残影)");
                        RequestFullUpdate();
                    }
                    continue;
                }

                Interlocked.Increment(ref _framesReceived);
                _idleHeal.OnFrame(Environment.TickCount64);
                HandleFrame(frame);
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
            if (wasAlive)
                Closed?.Invoke(1);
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

    // ---- 收帧 ----

    private void HandleFrame(RdpFrame frame)
    {
        if (frame.IsFastPath)
        {
            var updates = RdpFastPath.ParseUpdates(frame.Payload);
            FastPathUpdates?.Invoke(updates);

            foreach (var update in updates)
            {
                if (update.UpdateCode == RdpFastPath.UpdateTypeBitmap)
                {
                    ApplyBitmap(update.Data);
                    continue;
                }

                if (update.UpdateCode is >= RdpFastPath.UpdateTypePointerHidden
                        and <= RdpFastPath.UpdateTypeLargePointer &&
                    update.UpdateCode != RdpFastPath.UpdateTypeSynchronize)
                {
                    HandlePointerUpdate(update.UpdateCode, update.Data);
                    continue;
                }

                NoteUpdate(update.UpdateCode, update.Data.Length);
            }
            return;
        }

        var channel = RdpMcs.TryReadServerChannel(frame.Payload);
        var rdp = RdpMcs.StripServerEnvelope(frame.Payload);

        // 虚拟通道的数据和会话 PDU 长得一模一样,只能靠 MCS 通道号分流 ——
        // 不分的话 drdynvc 的报文会被当成会话 PDU 解析,然后报「无法识别」。
        if (channel is { } channelId && _channelNames.TryGetValue(channelId, out var channelName))
        {
            HandleChannelData(channelName, rdp);
            return;
        }

        // 授权阶段的 STATUS 报文走 IO 通道、不带会话头,落到下面会被当成「无法识别的帧」丢掉。
        // MS-BMPN 要求收到 STATUS_VALID_CLIENT 后回一条 CLIENT_FAILURE 把这轮握手关掉,先认它。
        if (TryHandleLicenseStatus(rdp))
            return;

        if (!RdpSharePdus.TryReadHeader(rdp, out var pduType, out var pduSource, out var pduType2, out var offset))
        {
            // 只报「读不出头部」不够:这条要么是被认错通道号的虚拟通道数据,要么是更麻烦的东西。
            // 把 MCS 头的两个通道号字段和原文一起打出来,才看得清它到底是从哪条通道来的。
            var head = Convert.ToHexString(frame.Payload.AsSpan(0, Math.Min(32, frame.Payload.Length)));
            _log($"RDP 收到无法识别的慢路径帧({rdp.Length} 字节),丢弃:" +
                (channel.HasValue ? $" 通道号 {channel.Value}" : " 无通道号") + $" 原文 {head}");
            return;
        }

        if (pduType == RdpCapabilities.PduTypeDemandActive)
        {
            ConfirmActive(rdp, pduSource);
            return;
        }

        if (pduType == RdpSharePdus.PduTypeDeactivateAll)
        {
            // 服务端改分辨率前的标准动作:先撤掉当前激活,再发一份带新尺寸的 Demand Active。
            _log("RDP 服务端发来 Deactivate All(要改分辨率),等它重新下发 Demand Active");
            _reactivating = true;
            _reactivatingSince = DateTime.UtcNow;
            return;
        }

        if (pduType == RdpSharePdus.PduTypeData &&
            pduType2 == RdpSharePdus.PduType2Update &&
            offset + RdpSharePdus.ShareDataHeaderLength < rdp.Length)
        {
            // 慢路径位图:共享控制头 6 + 共享数据头 12 之后才是 updateType。
            ApplyBitmap(rdp[(offset + RdpSharePdus.ShareDataHeaderLength)..]);
            return;
        }

        _log($"RDP 慢路径 pduType=0x{pduType:X4}" +
            (pduType == RdpSharePdus.PduTypeData ? $" pduType2=0x{pduType2:X2}" : ""));
    }

    /// <summary>
    /// 把一条位图更新贴进帧缓冲,再把「这条 PDU 里所有矩形的外包框」合成一帧推给窗格。
    /// 不分框推送是有意的:窗格攒 64 帧就丢光并要全量重绘,一个 PDU 拆成几十个
    /// Invoke 只会让它更快走到那条兜底路径。
    /// </summary>
    private void ApplyBitmap(byte[] data)
    {
        var startedAt = Stopwatch.GetTimestamp();

        List<RdpBitmapRect> rects;
        try
        {
            rects = RdpBitmapUpdate.Parse(data);
        }
        catch (RdpException ex)
        {
            _log($"RDP 位图更新解析失败: {ex.Message}");
            return;
        }

        RawBitmapData?.Invoke(data);

        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = -1;
        var maxY = -1;
        var anomaliesSeen = _frame.DecodeAnomalies;

        foreach (var rect in rects)
        {
            try
            {
                _frame.Apply(rect);
            }
            catch (RdpException ex)
            {
                _log($"RDP 贴图失败({rect}): {ex.Message}");
                continue;
            }

            // 逐块日志只在 trace 或解码异常真的涨了时才落盘:全屏渐变刷新(如 176.59 的锁屏壁纸)
            // 一次就是上千块 64x64 瓦片,逐条拼字符串+入日志队列也够可观,排查时更读不动。
            if (TraceBitmaps || _frame.DecodeAnomalies != anomaliesSeen)
            {
                anomaliesSeen = _frame.DecodeAnomalies;
                _log($"RDP 位图 {rect} trace={TraceBitmaps} 异常={_frame.DecodeAnomalies} 停止={RdpRleDecoder.LastStop} 数据={rect.Data.Length}");
            }

            TileReceived?.Invoke(rect);

            // 诊断用:排查「某片区域一直没人画」时能看出服务端到底给了哪几块、解出来的大小对不对。
            if (TraceBitmaps)
            {
                var hex = rect.Data.Length <= 48 && _tracedSamples < 12
                    ? " 码流=" + Convert.ToHexString(rect.Data)
                    : "";
                if (hex.Length > 0)
                    _tracedSamples++;

                _log($"RDP 位图 {rect} 码流异常累计={_frame.DecodeAnomalies} 停止={RdpRleDecoder.LastStop}{hex}");
            }

            minX = Math.Min(minX, rect.DestLeft);
            minY = Math.Min(minY, rect.DestTop);
            maxX = Math.Max(maxX, rect.DestRight + 1);     // DestRight 是闭区间
            maxY = Math.Max(maxY, rect.DestBottom + 1);
        }

        CountDecode(rects, Stopwatch.GetTimestamp() - startedAt);

        if (maxX > minX && maxY > minY)
            Emit(minX, minY, maxX - minX, maxY - minY);
    }

    /// <summary>
    /// 累加一批位图的解码耗时,满一个统计窗口就落一行日志。
    /// 窗口用 Stopwatch 计,和上屏那边是同一把锤,方便两边对上时间。
    /// 只报块数的构成(平面 / 交错 RLE)和耗时 —— 这三样能直接回答「慢在解码还是慢在别处」。
    /// </summary>
    private void CountDecode(List<RdpBitmapRect> rects, long elapsedTicks)
    {
        foreach (var rect in rects)
        {
            if (!rect.IsCompressed)
                continue;

            if (rect.IsPlanarCompressed)
                _decodePlanar++;
            else
                _decodeRle++;
        }

        _decodePdus++;
        _decodeTicks += elapsedTicks;
        if (elapsedTicks > _decodeMaxTicks)
            _decodeMaxTicks = elapsedTicks;

        var window = Stopwatch.GetTimestamp() - _decodeWindowTicks;
        if (window < Stopwatch.Frequency * 3)
            return;

        var totalMs = _decodeTicks * 1000.0 / Stopwatch.Frequency;
        var maxMs = _decodeMaxTicks * 1000.0 / Stopwatch.Frequency;
        _log($"RDP 解码统计: {window * 1.0 / Stopwatch.Frequency:F1}s 内 {_decodePdus} 批 / " +
            $"{_decodePlanar + _decodeRle} 块(平面 {_decodePlanar} / 交错RLE {_decodeRle})," +
            $"合计 {totalMs:F0}ms  单批峰值 {maxMs:F1}ms");

        _decodeWindowTicks = Stopwatch.GetTimestamp();
        _decodePdus = 0;
        _decodePlanar = 0;
        _decodeRle = 0;
        _decodeTicks = 0;
        _decodeMaxTicks = 0;
    }

    private void NoteUpdate(int updateCode, int size)
    {
        // 调色板这些先不渲染,但第一次见到要留个记号:排查「为什么没有鼠标」时用得上。
        if (_notedUpdates.Add(updateCode))
            _log($"RDP 收到 {RdpFastPath.DescribeType(updateCode)}({size} 字节),暂不渲染");
    }

    /// <summary>
    /// FastPath 指针更新的分发。载荷格式见 <see cref="RdpPointerCodec"/> 的注释(实连抓包钉死的),
    /// 位置更新这条服务端不发,光标位置由窗格跟着本端鼠标镜像。
    /// </summary>
    private void HandlePointerUpdate(int updateCode, byte[] data)
    {
        switch (updateCode)
        {
            case RdpFastPath.UpdateTypePointerHidden:
                Pointer?.Invoke(new RemotePointerState(null, false));
                return;

            case RdpFastPath.UpdateTypePointerDefault:
                // 「系统默认箭头」:没有形状可画,把本地箭头还回去最省事也最准。
                Pointer?.Invoke(new RemotePointerState(null, true));
                return;

            case RdpFastPath.UpdateTypePointerPosition:
                if (data.Length >= 4)
                    PointerPosition?.Invoke(
                        data[0] | (data[1] << 8),
                        data[2] | (data[3] << 8));
                return;

            case RdpFastPath.UpdateTypeCachedPointer:
            {
                if (data.Length < 2)
                    return;

                var index = (ushort)(data[0] | (data[1] << 8));
                if (_pointerCache.TryGetValue(index, out var cached))
                    Pointer?.Invoke(new RemotePointerState(cached, true));
                else if (_notedUpdates.Add(-index))
                    _log($"RDP 指针缓存 {index} 没装填过,忽略这条 CachedPointer");
                return;
            }

            case RdpFastPath.UpdateTypeColorPointer:
            case RdpFastPath.UpdateTypeNewPointer:
            case RdpFastPath.UpdateTypeLargePointer:
            {
                if (!RdpPointerCodec.TryParseShape(data, updateCode, out var shape, out var cacheIndex))
                {
                    if (!_notedBadPointer)
                    {
                        _notedBadPointer = true;
                        _log($"RDP 指针形状载荷对不上({data.Length} 字节,code=0x{updateCode:X}),丢弃");
                    }
                    return;
                }

                _pointerCache[cacheIndex] = shape;
                Pointer?.Invoke(new RemotePointerState(shape, true));
                return;
            }

            default:
                NoteUpdate(updateCode, data.Length);
                return;
        }
    }

    private void Emit(int x, int y, int width, int height, bool resized = false)
    {
        var frame = _frame;
        var screenWidth = frame.Width;
        var screenHeight = frame.Height;
        var stride = screenWidth * 4;

        x = Math.Clamp(x, 0, screenWidth);
        y = Math.Clamp(y, 0, screenHeight);
        width = Math.Clamp(width, 0, screenWidth - x);
        height = Math.Clamp(height, 0, screenHeight - y);
        if (width <= 0 || height <= 0)
            return;

        if (Interlocked.Exchange(ref _firstFrame, 1) == 0)
        {
            _log($"RDP 首帧已到({screenWidth}x{screenHeight})");
            Status?.Invoke($"已连上 {screenWidth}x{screenHeight}");
        }

        // 【不再为每块脏矩形拷一份】:帧缓冲本来就是整幅的,窗格要的也就是这块矩形,
        // 按 SourceStride 直接读就行。以前这里 new byte[w*h*4] 再逐行 BlockCopy ——
        // 一块全屏就是 4.7MB,直接落在大对象堆上;打开/关闭远端程序时服务端一口气下发
        // 几十上百个 PDU,每个 PDU 一扔就是几十上百 MB 垃圾,GC 一停本地界面就卡一下,
        // 画面也跟着晚到。现在只递一个引用,零分配零拷贝。
        //
        // 代价是帧缓冲的生命周期变成「回调返回即失效」:订阅方必须同步把像素拷走。
        // 这也是 RemotePane.OnFrame 一进来就 Blit 的原因。
        //
        Frame?.Invoke(new RemoteFrame
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Source = frame.Pixels,
            SourceStride = stride,
            ScreenWidth = screenWidth,
            ScreenHeight = screenHeight,
            Resized = resized,
        });
    }

    // ---- 虚拟通道 ----

    /// <summary>
    /// 静态虚拟通道数据。先按通道把可能被服务端拆开的分片攒回一整条,
    /// 再分流:cliprdr 走剪贴板,rdpdr 走设备重定向,drdynvc 是通道管理器(自适应分辨率挂在它下面),
    /// rdpsnd 本端还没接,直接丢。
    /// </summary>
    private void HandleChannelData(string channelName, byte[] data)
    {
        // 诊断:攒片之前先把服务端落到通道上的原始数据记一行(见 DumpChannelData 的说明)。
        if (DumpChannelData && channelName != RdpMcs.RdpdrChannelName)
        {
            var total = data.Length >= 4 ? BitConverter.ToUInt32(data, 0) : 0u;
            var flags = data.Length >= 8 ? BitConverter.ToUInt32(data, 4) : 0u;
            // 全量十六进制:截断到 24 字节时看不到报文正文,对照不了两边的描述符。
            _log($"RDP 通道原始入站 {channelName} {data.Length} 字节 total {total} flags 0x{flags:X} " +
                Convert.ToHexString(data));
        }

        if (!Reassemble(channelName, data, out var payload))
            return;

        if (channelName == RdpMcs.CliprdrChannelName)
        {
            HandleCliprdr(payload);
            return;
        }

        if (channelName == RdpMcs.RdpdrChannelName)
        {
            HandleRdpdr(payload);
            return;
        }

        if (channelName != RdpMcs.DrdynvcChannelName)
            return;

        if (_drdynvcChannel is not { } drdynvc)
            return;

        if (!RdpDynamicChannel.TryParse(payload, out var pdu))
        {
            _log($"RDP drdynvc 报文读不出命令,丢弃: " +
                Convert.ToHexString(payload.AsSpan(0, Math.Min(16, payload.Length))));
            return;
        }

        switch (pdu.Cmd)
        {
            case RdpDynamicChannel.CmdCapability:
            {
                // 版本得跟服务端一致(通常 2 或 3),不答这一条它就不往下建通道。
                var version = RdpDynamicChannel.ReadVersion(pdu.Payload);
                SendChannelData(drdynvc, RdpDynamicChannel.BuildCapabilityResponse(version));
                _log($"RDP drdynvc 能力协商完成(版本 {version})");
                break;
            }

            case RdpDynamicChannel.CmdCreate:
            {
                // 默认只认显示器布局通道和 GFX:其它通道答应了也用不上,明确拒绝比干挂着好。
                // GFX 不在时(TALOS_GFX_OFF=1)只认显示器布局。
                var display = pdu.ChannelName == RdpDynamicChannel.DisplayControlChannelName;
                var gfx = !display && !RdpDiagnostics.GfxOff && pdu.ChannelName == RdpGfxProbe.ChannelName;
                var supported = display || gfx;

                if (display)
                    _displayChannel = pdu.ChannelId;
                else if (gfx)
                    _gfxChannel = pdu.ChannelId;

                SendChannelData(drdynvc, RdpDynamicChannel.BuildCreateResponse(
                    pdu.ChannelId, supported ? 0 : RdpDynamicChannel.StatusNotFound));
                _log($"RDP 动态通道 {pdu.ChannelName ?? "(未命名)"}" +
                    (supported ? $" 已接受(通道 {pdu.ChannelId})" : " 不受支持,已拒绝"));

                // 通道建好后服务端不会主动发东西,它在等客户端的能力集 —— 不发就永远静默。
                if (gfx)
                {
                    var caps = RdpGfxProbe.BuildCapsAdvertise();
                    SendChannelData(drdynvc, RdpDynamicChannel.BuildData(pdu.ChannelId, caps));
                    _log($"RDP gfx 已回能力集({caps.Length} 字节){Convert.ToHexString(caps)}");
                }

                break;
            }

            case RdpDynamicChannel.CmdData:
            case RdpDynamicChannel.CmdDataFirst:
                if (_gfxChannel == pdu.ChannelId)
                {
                    OnGfxData(pdu);
                    break;
                }

                // 显示器布局通道:服务端发来的是它的能力集(CAPS)。
                // MS-RDPEDISP 里没有「能力集确认」这一种报文,所以只记一笔、不回什么。
                if (_displayChannel == pdu.ChannelId)
                {
                    OnDisplayControlData(drdynvc, pdu);
                    break;
                }

                // 其它通道:只记录下来。
                _log($"RDP 动态通道 {pdu.ChannelId} 回数据 {pdu.Payload.Length} 字节: " +
                    Convert.ToHexString(pdu.Payload.AsSpan(0, Math.Min(24, pdu.Payload.Length))));
                break;
        }
    }

    /// <summary>
    /// 收显示器布局通道上的数据。
    ///
    /// 服务端建好这条通道后会先发一条能力集(CAPS),告诉客户端
    /// 「我支持几个显示器、区域多大」—— 客户端发 MONITOR_LAYOUT 时得照这个上限来。
    ///
    /// 【不用回任何确认】MS-RDPEDISP 只定义了两种报文:能力集(CAPS,服务端→客户端)
    /// 和布局请求(MONITOR_LAYOUT,客户端→服务端)。**没有「能力集确认」** ——
    /// 之前这里编过一个 type=0x00000006 的报文发出去,那是规范里没有的,
    /// 服务端只会当成未知报文丢掉。现在只记一笔,不动手。
    /// </summary>
    private void OnDisplayControlData(ushort drdynvc, RdpDynamicChannel.Pdu pdu)
    {
        if (!RdpDynamicChannel.TryParseDisplayControlCaps(
                pdu.Payload, out var maxMonitors, out var areaA, out var areaB))
        {
            _log($"RDP 显示器布局通道收到认不出的报文 {pdu.Payload.Length} 字节: " +
                Convert.ToHexString(pdu.Payload.AsSpan(0, Math.Min(24, pdu.Payload.Length))));
            return;
        }

        _log($"RDP 显示器布局 服务端能力集: 显示器数 {maxMonitors} 区域 {areaA}x{areaB}");
    }

    /// <summary>
    /// 收 GFX 通道的数据。一条 GFX 报文可能被拆成 DATA_FIRST + 若干 DATA,
    /// 只解首片的话读到的永远是半截压缩流 —— 所以先拼齐再拆信封。
    /// </summary>
    private void OnGfxData(RdpDynamicChannel.Pdu pdu)
    {
        if (RdpDiagnostics.GfxTrace)
            _log($"RDP gfx 入站片 {(pdu.Cmd == RdpDynamicChannel.CmdDataFirst ? "DATA_FIRST" : "DATA")} " +
                $"头 0x{pdu.Header:X2} 通道 {pdu.ChannelId} {pdu.Payload.Length} 字节 " +
                $"声明总长 {pdu.TotalLength} 已拼 {_gfxPending?.Count ?? 0}");

        if (pdu.Cmd == RdpDynamicChannel.CmdDataFirst)
        {
            // 上一条报文如果还没拼完就来了新的首片,那份半截数据没救了 —— 但必须记下来:
            // 漏掉它会让 RDP8 的解压历史错位,后面整条链都是错的。
            if (_gfxPending is not null && _gfxPending.Count < _gfxExpected)
                _log($"RDP gfx 半截报文被新首片顶掉:已拼 {_gfxPending.Count} / 声明 {_gfxExpected} 字节");

            _gfxPending = new List<byte>(Math.Max(pdu.TotalLength, pdu.Payload.Length));
            _gfxExpected = pdu.TotalLength;
            _gfxPending.AddRange(pdu.Payload);
        }
        else if (_gfxPending is null)
        {
            // 没有首片的独立报文:整条就是一条完整报文。
            ProcessGfx(pdu.Payload);
            return;
        }
        else
        {
            _gfxPending.AddRange(pdu.Payload);
        }

        if (_gfxPending.Count < _gfxExpected)
            return;

        var message = _gfxPending.ToArray();
        _gfxPending = null;
        _gfxExpected = 0;
        ProcessGfx(message);
    }

    /// <summary>
    /// 解一条 GFX 报文并上屏。
    ///
    /// 一条报文里可能装着好几条命令:surface 生命周期、WIRE_TO_SURFACE(CA_PROGRESSIVE)、
    /// 纯色填、缓存,最后还可能带着 END_FRAME。END_FRAME 一到就把脏区贴进帧缓冲,
    /// 按一个矩形推给窗格,并回一条 FRAME_ACKNOWLEDGE —— 不回的话服务端的待确认帧
    /// 窗口很快就满,它会把帧积在队列里、越烤越慢。
    /// </summary>
    private void ProcessGfx(byte[] message)
    {
        if (_gfx is null)
        {
            _gfx = new RdpGfxRenderer(_frame.Pixels, _frame.Width, _frame.Height);
            // 没人订阅诊断事件就别挂委托:RdpGfxRenderer 每碰到一块 H.264
            // 都会 ToArray() 一份码流再回调,整屏刷新时这也是白扔的大对象垃圾。
            _gfx.H264BlockReceived = H264BlockReceived is null
                ? null
                : (codec, bytes) => H264BlockReceived?.Invoke(codec, bytes);
            _gfx.CanvasResize = OnGfxCanvasResize;
            _gfxLoggedFrame = 0;
            _gfxCapsLogged = false;
        }
        else if (!ReferenceEquals(_gfx.Canvas, _frame.Pixels))
        {
            // 帧缓冲被 ConfirmActive 换掉(改分辨率):只挂新画布,不重建渲染器 ——
            // GFX 缓存槽、ClearCodec 的 vBar/字形缓存都得跨尺寸变化留着。
            _gfx.AttachCanvas(_frame.Pixels, _frame.Width, _frame.Height);
        }

        if (!_gfxWire.TryUnwrap(message, out var plain, out var note))
        {
            _log($"RDP gfx 拆包失败({_gfxWire.LastError}) {message.Length} 字节: " +
                Convert.ToHexString(message.AsSpan(0, Math.Min(24, message.Length))));
            return;
        }

        // 探针的落盘开关开着时把明文留一份 —— 离线实验要的就是「拆完信封、解完 RDP8」这一段。
        // 产品侧也留同一条通道:TALOS_GFX_PLAINDIR 指了目录就按同一格式写 msg-NNNN.bin,
        // 直接喂 `rdpcheck --gfxrender <目录> <输出目录>` 就能把这场会话离线重放一遍 ——
        // 画面复现不了的时候靠它分辨「服务端没发」还是「我们没画」。
        if (RdpGfxProbe.DumpDirectory is null)
        {
            var plainDir = Environment.GetEnvironmentVariable("TALOS_GFX_PLAINDIR");
            if (!string.IsNullOrEmpty(plainDir))
            {
                // 这个开关会把明文 RDP 流量(含屏幕内容)写到磁盘,只供取证:
                // 开启时必须在日志里留一行,事后排查能知道明文曾经落盘。
                RdpGfxProbe.DumpDirectory = plainDir;
                _log($"RDP gfx 明文落盘已启用(TALOS_GFX_PLAINDIR={plainDir}):流量含屏幕内容,用完即关");
            }
        }

        if (RdpGfxProbe.DumpDirectory is not null)
            RdpGfxProbe.Dump(plain, $"len={plain.Length}");

        // 拆信封前的原始报文也留一份(TALOS_GFX_RAWDIR):多段信封的段边界只能在原始字节上看。
        DumpRawGfx(message);

        // 查「服务端为什么断链」时开:把每条报文的命令序列打出来,能看到断链前最后一条是什么。
        if (RdpDiagnostics.GfxTrace)
            _log($"RDP gfx 报文 {_gfx.Stats.Messages} t={GfxClock.ElapsedMilliseconds}ms " +
                $"{message.Length}→{plain.Length} 字节 " +
                $"信封 {Convert.ToHexString(message.AsSpan(0, Math.Min(24, message.Length)))} {note} " +
                $"{RdpGfxProbe.DescribePlain(plain)}");

        if (!_gfxCapsLogged && plain.Length >= 16 && BitConverter.ToUInt16(plain, 0) == RdpGfxWire.CmdCapsConfirm)
        {
            _gfxCapsLogged = true;

            // 【这一行是「服务端选了哪档能力」的唯一事实】
            //
            // 它决定了后面所有画面的编码路径:服务端挑了 8.1 就意味着它准备发
            // AVC420(H.264),挑了 10.3+ 则是 CA_PROGRESSIVE 位图。
            // 排查「画面不顺」第一眼就要看它 —— 之前那轮对照就是因为
            // 服务端压根没建 Graphics 通道,导致我们误判成「报 AVC 会退回位图」。
            _log($"RDP gfx 能力集已确认 version=0x{BitConverter.ToUInt32(plain, 8):X8} " +
                $"flags=0x{(plain.Length >= 20 ? BitConverter.ToUInt32(plain, 16) : 0u):X8} {note}");
        }

        // 只在看得见的探针里计时,免得每报都造一个 Stopwatch。
        var started = RdpDiagnostics.GfxTrace ? GfxClock.Elapsed.TotalMilliseconds : 0;

        // 【一条坏报文不许断整条会话】坏 PDU 的越界切片、并行段的 AggregateException
        // 都会从 Process 里抛出来,而外层读循环是 fail-fast 的 —— 不接住的话,
        // 服务端一个坏包就等于一次断链。接住、记日志、丢这一条,会话继续等下一帧。
        bool completed;
        GfxRect dirty;
        uint ackFrame;
        bool shouldAck;
        try
        {
            completed = _gfx.Process(plain, out dirty, out ackFrame);
            shouldAck = _gfx.ShouldAcknowledge;
        }
        catch (Exception ex)
        {
            _log($"RDP gfx 解码异常,丢弃本条报文: {ex.Message}");
            return;
        }

        // 查「为什么这条报文没回 ack」时看这行:没成帧只能是半帧、或者命令走岔了。
        // 耗时一列用来分清帧率低是「服务端不发」还是「我们解得慢」—— 累加值接近总时长就是后者。
        if (RdpDiagnostics.GfxTrace)
        {
            var spent = GfxClock.Elapsed.TotalMilliseconds - started;
            _gfx.Stats.DecodeMilliseconds += spent;
            if (spent > _gfx.Stats.DecodeMillisecondsMax)
                _gfx.Stats.DecodeMillisecondsMax = spent;

            _log($"RDP gfx 成帧 {_gfx.Stats.Messages - 1}: " + (completed
                ? $"是 帧号 {ackFrame} 脏区 {dirty} 解出 {_gfx.FramesDecoded}"
                : $"否 坏报文累计 {_gfx.Stats.BrokenMessages} 未知命令 {_gfx.Stats.UnknownCommands}") +
                $" 解码 {spent:F1}ms");
        }

        if (!completed)
            return;

        // 异常计数先看:它们不会体现在脏区上,而且往往正是「黑块」的原因。
        (int CacheMisses, int StoreFailures, int SurfaceMisses, int OutOfRange, int Broken, int Unknown, int OtherCodecs, int ClearFailures, int AlphaFailures, int PlanarFailures, int RawFailures, int AvcFailures, int TileFailures) anomalies =
            (_gfx.Stats.CacheMisses, _gfx.Stats.CacheStoreFailures,
                _gfx.Stats.SurfaceMisses, _gfx.Stats.TileOutOfRange, _gfx.Stats.BrokenMessages,
                _gfx.Stats.UnknownCommands, _gfx.Stats.OtherCodecs,
                _gfx.Stats.ClearFailures, _gfx.Stats.AlphaFailures, _gfx.Stats.PlanarFailures,
                _gfx.Stats.RawFailures, _gfx.Stats.AvcFailures, _gfx.Stats.TileFailures);
        if (anomalies != _gfxAnomaly)
        {
            // 越界只在「从 0 变成非 0」时报一次 —— 修好之后它应该永远是 0,
            // 真又涨起来就是又一次把边界 tile 整块丢了。
            var worth = anomalies.CacheMisses > _gfxAnomaly.CacheMisses ||
                anomalies.StoreFailures > _gfxAnomaly.StoreFailures ||
                anomalies.SurfaceMisses > _gfxAnomaly.SurfaceMisses ||
                anomalies.Broken > _gfxAnomaly.Broken ||
                anomalies.Unknown > _gfxAnomaly.Unknown ||
                anomalies.OtherCodecs > _gfxAnomaly.OtherCodecs ||
                anomalies.ClearFailures > _gfxAnomaly.ClearFailures ||
                anomalies.AlphaFailures > _gfxAnomaly.AlphaFailures ||
                anomalies.PlanarFailures > _gfxAnomaly.PlanarFailures ||
                anomalies.RawFailures > _gfxAnomaly.RawFailures ||
                anomalies.AvcFailures > _gfxAnomaly.AvcFailures ||
                anomalies.TileFailures > _gfxAnomaly.TileFailures ||
                (anomalies.OutOfRange > 0 && _gfxAnomaly.OutOfRange == 0);

            if (worth)
                _log($"RDP gfx 异常计数 {_gfx.Stats}");

            _gfxAnomaly = anomalies;
        }

        // 【只有成帧才回 ack】没收到 END_FRAME 的报文(比如只有 SOLID_FILL)不该回 ——
        // 回一个陈旧帧号会让服务端的待确认窗口偏掉。帧号 0 本身合法,
        // 所以用「要不要 ack」这个独立标记来判,不能拿 0 当哨兵。
        if (!RdpDiagnostics.GfxNoAck && shouldAck &&
            _drdynvcChannel is { } drdynvc && _gfxChannel is { } gfx)
        {
            // totalFramesDecoded 用「解出多少帧」(END_FRAME 计数),不是「上屏多少次」——
            // 空帧不上屏但算解过,漏算它会和服务端的预期越跑越偏。
            var ack = RdpGfxWire.BuildFrameAcknowledge(ackFrame, (uint)_gfx.FramesDecoded);
            if (RdpDiagnostics.GfxTrace)
                _log($"RDP gfx 回 FRAME_ACKNOWLEDGE {Convert.ToHexString(ack)}");

            SendChannelData(drdynvc, RdpDynamicChannel.BuildData(gfx, ack));
        }

        // 画布刚换过尺寸:这一帧要按「换了尺寸」推出去,窗格才会重建位图、
        // 换缩放比(否则它按老比例拉,新画面又被缩小一次)。
        //
        // 【先取出来再判空】换画布可能发生在这条报文里,但如果 flush 出来是空的
        // (服务端只重建了 surface、还没画东西),早退会把「换过尺寸」这个标记丢掉 ——
        // 下一帧是空的,标记一没,窗格就永远不知道尺寸变了。
        var resized = _gfx.TakeCanvasResized();

        if (dirty.IsEmpty)
        {
            // 尺寸换了但这一帧没像素:照样推一帧空画面,把新尺寸告诉窗格。
            if (resized)
                Emit(0, 0, _frame.Width, _frame.Height, resized: true);
            return;
        }

        if (_gfxLoggedFrame == 0)
        {
            _log($"RDP gfx 首帧 {_frame.Width}x{_frame.Height} 脏区 {dirty} {note} 统计 {_gfx.Stats}");
            _gfxLoggedFrame = _gfx.Frames;
        }
        else if (_gfx.Frames - _gfxLoggedFrame >= 300)
        {
            _log($"RDP gfx 已渲染 {_gfx.Frames} 帧,统计 {_gfx.Stats}");
            _gfxLoggedFrame = _gfx.Frames;
        }

        Emit(dirty.X, dirty.Y, dirty.Width, dirty.Height, resized);
    }

    /// <summary>
    /// GFX 的输出尺寸变了,换一块新画布。
    ///
    /// 【为什么 GFX 模式下要在这里换】服务端改分辨率不会重发 Demand Active ——
    /// 它只发 RESET_GRAPHICS + 重建 surface(MS-RDPEDISP 1.3)。原来换帧缓冲只挂在
    /// ConfirmActive 上,GFX 模式下那条路根本不会走,画布就一直停在老尺寸。
    ///
    /// 换完之后:
    ///   - 帧缓冲的尺寸变了,Emit 出去的 ScreenWidth/ScreenHeight 跟着变;
    ///   - 窗格看到尺寸变了会重建后备缓冲和 WriteableBitmap,换掉缩放比。
    ///
    /// 返回 null 表示不换(尺寸不可信)—— 老画布留着,画面顶多糊一点。
    /// </summary>
    private byte[]? OnGfxCanvasResize(int width, int height)
    {
        // 上限护栏:服务端给个离谱尺寸不该把本机内存吃光。
        if (width <= 0 || height <= 0 || width > 8192 || height > 8192)
            return null;

        if (width == _frame.Width && height == _frame.Height)
            return _frame.Pixels;

        _log($"RDP gfx 远端桌面尺寸改成 {width}x{height}(原 {_frame.Width}x{_frame.Height})");

        // 换帧缓冲:旧的那块像素全作废(新尺寸下没意义),新的从零开始。
        _frame = new RdpFramebuffer(width, height);
        return _frame.Pixels;
    }

    /// <summary>
    /// 原始(未拆信封)GFX 报文落盘。只有环境变量 TALOS_GFX_RAWDIR 指了目录才动作,
    /// 写失败一律吞掉 —— 留样本不该影响会话。
    /// </summary>
    private void DumpRawGfx(byte[] message)
    {
        var dir = Environment.GetEnvironmentVariable("TALOS_GFX_RAWDIR");
        if (string.IsNullOrEmpty(dir))
            return;

        try
        {
            Directory.CreateDirectory(dir);
            var index = Interlocked.Increment(ref _gfxRawCount) - 1;
            File.WriteAllBytes(Path.Combine(dir, $"raw-{index:D4}.bin"), message);
        }
        catch
        {
            // 留样本失败不影响画面。
        }
    }

    /// <summary>
    /// 认授权(licensing)阶段的 STATUS 报文,并按规范回 CLIENT_FAILURE。
    ///
    /// 服务端在 CredSSP/TLS 之后会用 SEC_LICENSE_PKT 包一条 STATUS(bMsgType 0xFF)发过来,
    /// dwErrorcode 0x00000007 = STATUS_VALID_CLIENT,意思是「你这客户端授权没问题」。
    /// MS-BMPN 3.2.5.2 要求客户端拿同错误码的 CLIENT_FAILURE PDU 把它关掉;我们以前整帧丢弃,
    /// 于是日志里多一条「无法识别的慢路径帧」,服务端那边则多一个可以认为「握手没完成」的理由。
    /// 剪贴板那路诡异的沉默到现在也没排除掉它,那就先把它补成和系统自带远程桌面一致。
    /// </summary>
    private bool TryHandleLicenseStatus(byte[] rdp)
    {
        const uint SecLicensePkt = 0x00000080;     // 线上小端摆出来是 80 00 00 00
        const uint StatusValidClient = 0x00000007;

        // preamble 的前两个字节是 securityFlags(SEC_LICENSE_PKT = 0x0080),后两个是
        // reservedVersion;整帧读成小端 UINT32 就是 0x00000080,不是 0x80000000。
        if (rdp.Length < 16 || new RdpReader(rdp, 0).UInt32() != SecLicensePkt || rdp[4] != 0xFF)
            return false;

        var error = new RdpReader(rdp, 8).UInt32();
        var transition = new RdpReader(rdp, 12).UInt32();
        _log($"RDP 授权状态报文(错误码 0x{error:X8},状态转换 0x{transition:X8})," +
            (error == StatusValidClient ? "按 MS-BMPN 回 CLIENT_FAILURE" : "不是有效客户端,不回"));
        if (error != StatusValidClient)
            return true;

        var failure = new RdpWriter()
            .UInt32(SecLicensePkt)      // securityHeader:整帧仍是 SEC_LICENSE_PKT
            .Byte(0xFF)                 // bMsgType = LICENSE_ERROR_ALERT
            .Byte(0x03)                 // flags:随机挑的,规范不校
            .UInt16(16)                 // wMsgSize = license binary data 本身 16 字节
            .UInt32(StatusValidClient)  // dwErrorCode:把服务端那句原样还回去
            .UInt32(0x00000000)         // dwStateInformation:没有状态转换
            .ToArray();
        _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, _ioChannel, failure));
        return true;
    }

    /// <summary>
    /// 往静态虚拟通道写数据:先按服务端给的分块上限拆片(不长就不拆,逐字节和以前一样),
    /// 每片各自套一层 MCS Send Data Request 发到它自己的通道号上。
    /// 注意**没有**会话 PDU 头 —— 通道载荷就是它自己的协议。
    ///
    /// 声明里带 SHOW_PROTOCOL 的通道(本端是 cliprdr),每一片还得在 CHANNEL_PDU_HEADER 上
    /// 打 0x10。真实的系统自带远程桌面就是这么发的(0x13),而 rdpdr/drdynvc 声明里没这一位、发的是 0x03。
    /// </summary>
    private void SendChannelData(ushort channel, byte[] payload)
    {
        var showProtocol = _showProtocolChannels.Contains(channel);
        lock (_sendLock)
        {
            if (_disposed)
                return;

            foreach (var chunk in RdpChannelChunker.Split(payload, _channelChunkSize, showProtocol))
                _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(_userId, channel, chunk));
        }
    }

    /// <summary>
    /// 把一条通道数据攒回整条。服务端发的短报文(能力协商、格式表)本来就一片搞定,
    /// 走到这里直接原样返回;长文本会被拆成 FIRST..LAST 几片,凑齐之前一律返回 false。
    /// </summary>
    private bool Reassemble(string channelName, byte[] data, out byte[] payload)
    {
        if (!_channelIn.TryGetValue(channelName, out var assembler))
            _channelIn[channelName] = assembler = new RdpChannelChunker.Assembler();

        if (assembler.Push(data, out payload))
            return true;

        // 头都读不出来的东西不会攒下去,记一次就行;只是还没到 LAST 的话不打日志(那是常态)。
        if (data.Length < RdpChannelChunker.HeaderLength && !_notedBadChannelFrame)
        {
            _notedBadChannelFrame = true;
            _log($"RDP 通道 {channelName} 收到不足 8 字节的数据({data.Length} 字节),丢弃");
        }
        return false;
    }

    private bool _notedBadChannelFrame;

    // ---- cliprdr:文本剪贴板(MS-RDPECLIP)----

    /// <summary>
    /// 剪贴板通道的状态机。五条来路:
    ///   · 服务端报能力集(CB_CLIP_CAPS 0x0007)→ 只记下它支持的摆法,一条都不回;
    ///   · 服务端报就绪(CB_MONITOR_READY 0x0001)→ 按规范第 3/4/5 步依次回能力集、临时目录、
    ///     本机格式表;这三条才是初始化收尾,服务端等最后那条等不到就再不出声;
    ///   · 服务端报格式表 → 远端复制了东西:先应答 OK,再按文本去要内容;
    ///   · 服务端给内容 → 交 <see cref="ClipboardFromRemote"/> 写进本机剪贴板;
    ///   · 服务端来要内容 → 本机有文本就给,没有就如实回 FAIL。
    /// </summary>
    private void HandleCliprdr(byte[] pdu)
    {
        if (!RdpCliprdr.TryRead(pdu, out var msg))
        {
            _log($"RDP cliprdr 报文读不出头部({pdu.Length} 字节),丢弃: " +
                Convert.ToHexString(pdu.AsSpan(0, Math.Min(16, pdu.Length))));
            return;
        }

        switch (msg.MsgType)
        {
            case RdpCliprdr.MsgCapabilities:
            {
                // 初始化序列(MS-RDPECLIP 1.3.2.1)的第 1 步:服务端报能力集。
                // 这里**只记不发** —— 客户端的能力通告必须等到 Monitor Ready 之后才摆出去(见下面那个分支)。
                //
                // 以前在这一步就立刻回了自己的能力集,理由是「系统自带远程桌面/xfreerdp 都是逐条应答」。那是看错了:
                // 规范 3.2.5.1.2 写得很清楚 —— 客户端在收到 Monitor Ready 之后才发 CAPS、临时目录、格式表,
                // 4.1 的注解序列(4.1.3 客户端 CAPS → 4.1.4 临时目录 → 4.1.5 格式表)也是这个顺序。
                // 抢在 Monitor Ready 之前发能力集,服务端的 rdpclip 读到顺序违例后就再不读这条通道了。
                //
                // 真机(Windows Server 2019,192.0.2.10)上的症状与这个推断完全吻合:
                // 服务端发完 CAPS + Monitor Ready 之后,对本端**任何**报文零回应 ——
                // 连「对端必有回应」的 FORMAT_DATA_REQUEST 都不回,8 秒内 0 帧回传;
                // 同一会话里 rdpdr 的出站却被逐台接受(status 0),所以不是通道层坏了,是 rdpclip 那边不认。
                var caps = RdpCliprdr.ReadCapabilities(msg.Data);
                lock (_clipLock)
                {
                    _clipServerLongNames = (caps.GeneralFlags & RdpCliprdr.CapUseLongFormatNames) != 0;
                    _clipServerGeneralFlags = caps.GeneralFlags;
                    // 服务端重启了这路通道(重激活也会再来一次),能力集和格式表都得重新报。
                    _clipCapsSent = false;
                    _localClipOffered = false;
                }
                // 通道重来一轮,上一轮没取完的文件就作废了(半截文件留在临时目录,没人引用)。
                AbortClipFileFetch();
                _log($"RDP cliprdr 服务端能力集已到(能力集 version {caps.Version}," +
                    $"flags 0x{caps.GeneralFlags:X8},{(_clipServerLongNames ? "长" : "短")}格式名," +
                    $"本端{(UseLongFormatNames ? "跟随长名" : "用短名")})原文 {Convert.ToHexString(msg.Data)}");
                // 规范里没有「能力集收尾应答」这一步:2.2.1 的 msgType 表止于 0x000B,3.1.4 的
                // 初始化序列是「服务端 CAPS → 服务端 Monitor Ready → 本端 CAPS → 临时目录 → 格式表」。
                // 以前在这里回了一条自造的 0x0010,rdpclip 收到未知类型就把整条通道判坏,
                // 本端随后发的任何报文都不再被读(真机症状:一问三不回)。
                if (RdpDiagnostics.CliprdrSendWildCapsResponse)
                    SendCliprdr(RdpCliprdr.BuildCapsResponse(msg.Data));
                break;
            }

            case RdpCliprdr.MsgMonitorReady:
                // 第 2 步服务端报就绪;第 3 步本端回能力集;第 4 步本端回临时目录;第 5 步本端报格式表。
                // 第 5 步最关键 —— 服务端在这一刻"模仿一次本机的复制操作",逼客户端发
                // FORMAT_LIST,然后由**服务端**回 FORMAT_LIST_RESPONSE(第 6 步)。
                //
                // 这三条必须按规范 4.1.3/4.1.4/4.1.5 的顺序连着发:能力集 → 临时目录 → 格式表。
                // 顺序错了 rdpclip 会把后面的当坏报文丢掉,整条通道从此静默。
                _log("RDP cliprdr 服务端就绪通知(Monitor Ready),按规范回能力集 → 临时目录 → 格式表");
                lock (_clipLock)
                    _clipReady = true;
                SendClipCapabilities();
                SendTempDirectory();
                SendLocalFormatList();
                break;

            case RdpCliprdr.MsgFormatList:
            {
                // 远端复制了东西。先答应下来,再看它报的格式里有没有文本。
                SendCliprdr(RdpCliprdr.BuildFormatListResponse());
                // 长短名是能力集协商出来的,不看这条 PDU 的 msgFlags —— 那一位在 msgFlags 里
                // 是 CB_RESPONSE_FAIL,拿它判断会把长名表按短名读成垃圾。
                bool longNames;
                lock (_clipLock)
                    longNames = _clipServerLongNames && !CliprdrShortNames;
                var formats = RdpCliprdr.ReadFormats(msg.Data, longNames);
                // 远端复制了文件:格式表里有 FileGroupDescriptorW 就先走文件流程。
                // 文件复制的表里往往同时带 CF_HDROP/文本,清单才是文件流程的入口;
                // 没有清单才按老路子拿文本。
                if (TryStartClipFileFetch(formats))
                    break;
                if (RdpCliprdr.WantsText(formats))
                {
                    SendCliprdr(RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText));
                    _log($"RDP cliprdr 远端复制了 {formats.Length} 种格式,已按文本去要内容");
                }
                else
                {
                    _log($"RDP cliprdr 远端复制的不是文本(格式 id " +
                        string.Join(",", formats.Select(f => $"0x{f.Id:X}")) + "),这次不取");
                }
                break;
            }

            case RdpCliprdr.MsgFormatListResponse:
                // 本机报的格式表已被确认。远端要不要来取内容由它自己决定,这里没什么可做。
                // 但这一条必须打日志:它是「服务端到底收不收我们那份格式表」唯一的凭据。
                _log((msg.MsgFlags & RdpCliprdr.ResponseOk) != 0
                    ? "RDP cliprdr 服务端已收下本机格式表(OK)"
                    : $"RDP cliprdr 服务端拒了本机格式表(flags 0x{msg.MsgFlags:X})");
                break;

            case RdpCliprdr.MsgFormatDataRequest:
            {
                // 远端来取本机内容。先验文件那两种格式(清单/内容流),都不是才落到文本。
                RdpCliprdr.TryReadRequestedFormat(msg.Data, out var requested, out var streamId);
                if (TryServeClipFileRequest(requested, streamId))
                    break;

                // 文本在 UI 线程复制时就存了一份,这里直接回,不回头问 UI。
                string? text;
                lock (_clipLock)
                    text = requested == RdpCliprdr.CfUnicodeText ? _localClipText : null;

                if (text is null)
                {
                    SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                    _log($"RDP cliprdr 远端要格式 0x{requested:X},本机没有可给的文本");
                    break;
                }

                var content = RdpCliprdr.EncodeUnicodeText(text);
                SendCliprdr(RdpCliprdr.BuildFormatDataResponse(content));
                _log($"RDP cliprdr 已把本机文本交给远端({text.Length} 字 / {content.Length} 字节)");
                break;
            }

            case RdpCliprdr.MsgFormatDataResponse:
            {
                // 本轮在等远端的文件清单或内容流(文件流程),这条应答归那边处置。
                if (HandleClipFileDataResponse(msg))
                    break;

                // 内容段就是剪贴板数据本身:前面不接格式 id、也不接长度。
                if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0 || msg.Data.Length < 2)
                {
                    _log($"RDP cliprdr 远端没有给出可用的文本(flags 0x{msg.MsgFlags:X}, " +
                        $"{msg.Data.Length} 字节)");
                    break;
                }

                var text = RdpCliprdr.DecodeUnicodeText(msg.Data);
                lock (_clipLock)
                    _lastRemoteClipText = text;
                _log($"RDP cliprdr 取回远端文本({text.Length} 字 / {msg.Data.Length} 字节)");
                ClipboardFromRemote?.Invoke(text);
                break;
            }

            case RdpCliprdr.MsgFileContentsRequest:
                // 远端在按块取本机提供的文件(长格式名模式下的常规取法)。
                HandleClipFileContentsRequest(msg);
                break;

            case RdpCliprdr.MsgFileContentsResponse:
                // 本轮取回远端文件的一块内容。
                HandleClipFileContentsResponse(msg);
                break;

            default:
                _log($"RDP cliprdr 报文类型 0x{msg.MsgType:X4} 暂不支持({msg.Data.Length} 字节): " +
                    Convert.ToHexString(msg.Data.AsSpan(0, Math.Min(32, msg.Data.Length))));
                break;
        }
    }

    /// <summary>本端能力通告。一条会话发一次;发不出去也不算错(通道没开就跳过)。</summary>
    /// <param name="ownIntent">
    /// true = 抢先报(服务端能力集还没到),这时只能按本端自己的意愿摆 —— 系统自带远程桌面也是这么做的,
    /// 它发能力集时同样不知道服务端开没开长名。false = 服务端报过了,按协商结果跟随。
    /// </param>
    private void SendClipCapabilities(bool ownIntent = false)
    {
        if (_clipCapsSent || _cliprdrChannel is null)
            return;

        _clipCapsSent = true;
        // 长短名这一位必须和 SendLocalFormatList 的实际摆法一致:通告短名却发长名格式表,
        // 服务端的 rdpclip 读不动那份表,连 FORMAT_LIST_RESPONSE 都不给(真机上栽在这儿)。
        bool longNames;
        lock (_clipLock)
            longNames = ownIntent
                ? !CliprdrShortNames
                : _clipServerLongNames && !CliprdrShortNames;

        _log($"RDP cliprdr 本端能力集已发出(文本 + 文件,{(longNames ? "长" : "短")}格式名)");
        uint? mirrorFlags = null, mirrorVersion = null;
        if (RdpDiagnostics.CliprdrMirrorServerCaps)
        {
            lock (_clipLock)
            {
                mirrorFlags = _clipServerGeneralFlags;
                mirrorVersion = RdpCliprdr.CapsVersionLongNames;
            }
            _log($"RDP cliprdr 能力集按镜像服务端摆:version 0x{mirrorVersion:X8} flags 0x{mirrorFlags:X8}");
        }

        SendCliprdr(RdpCliprdr.BuildCapabilities(longNames, mirrorVersion, mirrorFlags));
    }

    /// <summary>
    /// 报本机临时目录(初始化第 4 步,收到 Monitor Ready 之后)。纯文本用不上它,
    /// 但文件剪贴板的初始化少不了 —— 而且少了这一条就不是一份完整的能力协商,
    /// rdpclip 会一直挂在"还没初始化完"。
    /// </summary>
    private void SendTempDirectory()
    {
        if (_cliprdrChannel is null || SkipTempDirectory)
            return;

        _log($"RDP cliprdr 本机临时目录已报出({Path.GetTempPath()})");
        SendCliprdr(RdpCliprdr.BuildTempDirectory(Path.GetTempPath()));
    }

    /// <summary>
    /// 诊断开关:不发临时目录那条报文。它只服务文件剪贴板,纯文本用不上,但我们现在发的是
    /// 定长 520 字节,而 FreeRDP 发的是变长字符串 —— 摆法有两种。它要是被 rdpclip 判成坏报文,
    /// 紧随其后的格式表和数据请求会跟着一起被吞,看上去就像「整条通道哑了」。
    /// </summary>
    public bool SkipTempDirectory { get; set; }

    /// <summary>
    /// 诊断用:不经状态机,直接把一条 cliprdr 报文丢到通道上。
    ///
    /// 用来给"服务端到底收不收得到"做主动探测 —— FORMAT_DATA_REQUEST 是这套协议里唯一
    /// **对端必有回应**的报文(有内容回 CB_RESPONSE_OK、没内容也得回 CB_RESPONSE_FAIL),
    /// 拿它当 ping:收到 FAIL 就说明字节能到、rdpclip 活着,问题只在上层的格式表;
    /// 连 FAIL 都没有才是通道层没通。别在产品路径上用。
    /// </summary>
    public void SendCliprdrProbe(byte[] pdu) => SendCliprdr(pdu);

    /// <summary>
    /// 诊断开关:把一条 cliprdr 报文投到**指定的任意通道号**上,不走状态机。
    ///
    /// 加它的原因很具体:往 1005 灌 800 条报文,服务端 rdpclip 的 CPU 一个字节没动
    /// (0.546875 → 0.546875),而同一套发送函数在 1004(rdpdr)上是服务端会解析、会逐台
    /// 回执的 —— 也就是说我们写到 1005 的字节没被投递给 rdpclip。剩下的唯一解释是
    /// 服务端用来收 cliprdr 客户端数据的通道号不是 1005(它往 1005 发给我们,却从另一个
    /// 号码收)。拿这个接口把候选号码逐个灌一遍,看 rdpclip 的 CPU 在哪一次跳,就能定位。
    /// </summary>
    public void SendChannelProbe(ushort channel, byte[] pdu) => SendChannelData(channel, pdu);

    /// <summary>
    /// 诊断开关:让本端对 cliprdr 通道彻底闭嘴(连能力集、临时目录、格式表都不发)。
    /// 用来把「服务端会不会主动推 FORMAT_LIST」这一条单独拿出来验,别和我们的发送混在一起。
    /// </summary>
    public bool MuteCliprdr { get; set; }

    /// <summary>
    /// 诊断开关:把服务端落到静态虚拟通道上的每一段数据,在**攒分片之前**原样记一行
    /// (通道名、字节数、CHANNEL_PDU_HEADER 的 total/flags、头 24 字节十六进制)。
    ///
    /// 加它的原因很具体:此前所有「服务端没回 cliprdr」的结论都建立在状态机日志上,
    /// 而 <see cref="Reassemble"/> 没攒到 LAST 时是静默返回 false 的 —— 分片丢了一段、
    /// 通道号认错、flags 不合,表现出来全都是「什么都没收到」。只有看到攒片之前的原始字节,
    /// 才能把「服务端根本没发」和「发了但我们自己丢在入站路上」这两件事分开。
    /// rdpdr 那条太吵(一次连接几十条 I/O 请求),不在转储范围里。
    /// </summary>
    public bool DumpChannelData { get; set; }

    /// <summary>
    /// 强制用短格式名(能力集里不报 CB_USE_LONG_FORMAT_NAMES、格式表按 36 字节定长槽)。
    ///
    /// 长名那份的每一条是「id(4) + UTF-16 名 + NUL」,标准格式没有名字,一条就只有 6 字节;
    /// 短名那份是定长 36 字节。两种摆法 rdpclip 读法不同 —— 通告长名却按变长发,只要有一处
    /// 对不上,它把后面几条读错位就当坏表,连 FORMAT_LIST_RESPONSE 都不回。短名是这套协议
    /// 最老也最经打的摆法(Windows 2003 时代的老客户端就这么发),所以留个开关做对照。
    /// </summary>
    public bool CliprdrShortNames { get; set; }

    /// <summary>
    /// 本端实际采用的格式名摆法。服务端报长名才跟着用长名,强制短名的开关一开就一律短名 ——
    /// 能力集、格式表、读对端格式表三处必须用同一个值,否则又会一边长一边短。
    /// </summary>
    private bool UseLongFormatNames
    {
        get
        {
            lock (_clipLock)
                return _clipServerLongNames && !CliprdrShortNames;
        }
    }

    /// <summary>把本机剪贴板里的文本交给远端。老路子,等价于只报文本不报文件。</summary>
    public void OfferClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text))
            return;
        OfferClipboard(text, null);
    }
    
    /// <summary>
    /// 把本机剪贴板的文本与文件清单(CF_HDROP)一起交给远端。UI 在剪贴板变更通知里调用,线程不定。
    /// 文件和文本同时存在时两种都报进格式表,远端挑哪种用哪种;清单以这次快照为准。
    /// </summary>
    public void OfferClipboard(string text, IReadOnlyList<string>? files)
    {
        if (_disposed)
            return;
    
        string[]? fileArr = files is { Count: > 0 } ? files.ToArray() : null;
        if (string.IsNullOrEmpty(text) && fileArr is null)
            return;
    
        lock (_clipLock)
        {
            // 刚从远端取回的内容又回到本机剪贴板(写本机剪贴板必然触发一次变更通知),
            // 再报给远端就成了两边来回弹,这里直接认了不报。
            if (fileArr is null && text == _lastRemoteClipText)
                return;
            if (fileArr is not null && SameFiles(fileArr, _lastRemoteClipFiles))
                return;
    
            if (string.Equals(text ?? "", _localClipText ?? "", StringComparison.Ordinal) &&
                SameFiles(fileArr, _localClipFiles) && _localClipOffered)
                return;
    
            _localClipText = string.IsNullOrEmpty(text) ? null : text;
            _localClipFiles = fileArr;
            _localClipOffered = false;
        }
    
        SendLocalFormatList();
    }
    
    /// <summary>两份路径清单是否一模一样(回环判断用,大小写不敏感)。</summary>
    private static bool SameFiles(string[]? a, string[]? b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a is null || b is null || a.Length != b.Length)
            return false;
        for (var i = 0; i < a.Length; i++)
            if (!string.Equals(a[i], b[i], StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>
    /// 把本机格式表报出去(初始化第 5 步,也是本机剪贴板变了之后的那一次通告)。
    ///
    /// 服务端能力集还没落地、或者还没收到就绪通知,一律不发 —— 早发它不认。
    /// 本机没有内容也要发,发一份空表:这一步是初始化收尾的那句话,憋着不说,
    /// 服务端的 rdpclip 就一直停在"还没初始化完",此后远端再怎么复制都不发格式表。
    /// 文本报 CF_UNICODETEXT;文件报 FileGroupDescriptorW + FileContents ——
    /// 长名下一条 FileContents 靠流号分文件,短名下每个文件各占一条 id 递增的条目。
    /// </summary>
    private void SendLocalFormatList()
    {
        if (_cliprdrChannel is null)
            return;

        string? text;
        string[]? files;
        var longNames = false;
        lock (_clipLock)
        {
            if (!_clipReady || _localClipOffered)
                return;
            _localClipOffered = true;
            text = _localClipText;
            files = _localClipFiles;
            longNames = _clipServerLongNames && !CliprdrShortNames;
        }

        var formats = new List<RdpCliprdr.Format>();
        if (!string.IsNullOrEmpty(text))
            formats.Add(new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null));
        if (files is { Length: > 0 })
        {
            formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileGroupDescriptor,
                RdpClipFiles.FormatFileGroupDescriptor));
            if (longNames)
            {
                formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase,
                    RdpClipFiles.FormatFileContents));
            }
            else
            {
                var n = Math.Min(files.Length, MaxClipOfferedFiles);
                for (var i = 0; i < n; i++)
                    formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdFileContentsBase + (uint)i,
                        RdpClipFiles.FormatFileContents));
            }

            // 一并报「首选放置效果」,和 Windows rdpclip 的做法一致:对方的资源管理器
            // 靠它判断这次粘贴是「复制」还是「移动」。只报 COPY,绝不报 MOVE ——
            // 报 MOVE 的话远端会把原文件挪走,用户复制一次就变成了移动。
            if (RdpDiagnostics.ClipOfferDropEffect)
                formats.Add(new RdpCliprdr.Format(RdpClipFiles.IdPreferredDropEffect,
                    RdpClipFiles.FormatPreferredDropEffect));
        }

        _log($"RDP cliprdr 本机格式表已报出({(formats.Count == 0 ? "本机无内容,空表" : string.Join("+", formats.Select(f => f.Name ?? $"0x{f.Id:X}")))}," +
            $"{(longNames ? "长" : "短")}格式名)");
        SendCliprdr(RdpCliprdr.BuildFormatList(longNames, formats.ToArray()));
    }

    private void SendCliprdr(byte[] pdu)
    {
        // 诊断开关:静默客户端。用来做基线对照 —— 本端一个字都不发,只看服务端会不会主动
        // 推格式表。它推,说明收的方向本来是通的、问题出在我们发的东西上;它不推,问题在更底层。
        if (MuteCliprdr)
        {
            _log($"RDP cliprdr(静默模式)本应发出 {RdpCliprdr.Describe(pdu)}");
            return;
        }

        if (_cliprdrChannel is not { } channel)
        {
            _log("RDP cliprdr 通道没开,这条报文发不出去");
            return;
        }

        // 出口原文必须看得见:「对端收了但不回话」这种半通状态,只有拿实际字节才能分清
        // 是我们摆错了、还是通道号/分帧不对。
        try
        {
            _log($"RDP cliprdr → 通道 {channel} {RdpCliprdr.Describe(pdu)} 全文 {Convert.ToHexString(pdu)}");
            SendChannelData(channel, pdu);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 发送失败: {ex.Message}");
        }
    }

    // ---- cliprdr:剪贴板文件(MS-RDPECLIP 2.2.5)----

    /// <summary>取远端文件时一次要多少字节。通道层分片是另一回事,这只是协议层"一问一答"的节奏。</summary>
    private const int ClipFetchChunk = 64 * 1024;

    /// <summary>"整个文件一把给"这类应答的上限。超了如实回 FAIL,不试图一口吞下几 GB。</summary>
    private const long ClipWholeFileLimit = 64L * 1024 * 1024;

    /// <summary>短名模式下一条 FileContents 占一格格式表,能报出去的文件条数上限。</summary>
    private const int MaxClipOfferedFiles = 1024;

    /// <summary>
    /// 远端格式表里若有 FileGroupDescriptorW,记下内容流的对号关系、先去要清单本体;
    /// 没有就返回 false 让文本流程继续。上一轮没取完的文件直接作废(用户又复制了一次)。
    /// 格式名大小写不敏感地对,老实现的 CFSample* 别名也认。
    /// </summary>
    private bool TryStartClipFileFetch(RdpCliprdr.Format[] formats)
    {
        uint descId = 0;
        var contentIds = new List<uint>();
        foreach (var f in formats)
        {
            var name = f.Name;
            if (name is null)
                continue;
            if (name.Equals(RdpClipFiles.FormatFileGroupDescriptor, StringComparison.OrdinalIgnoreCase) ||
                name.Equals("FileGroupDescriptor", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("CFSampleFileDescriptor", StringComparison.OrdinalIgnoreCase))
                descId = f.Id;
            else if (name.Equals(RdpClipFiles.FormatFileContents, StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("CFSampleFileContents", StringComparison.OrdinalIgnoreCase))
                contentIds.Add(f.Id);
        }

        if (descId == 0)
            return false;

        AbortClipFileFetch();
        _clipFetchContentIds = contentIds.ToArray();
        _clipFetchPhase = ClipFetchPhase.AwaitingDescriptor;
        SendCliprdr(RdpCliprdr.BuildFormatDataRequest(descId));
        _log($"RDP cliprdr 远端复制了文件(内容流格式 {contentIds.Count} 条),先要文件清单");
        return true;
    }

    /// <summary>
    /// 文件流程占用的 FORMAT_DATA_RESPONSE:要么是在等清单,要么(短名模式)是在等
    /// 整个文件的内容。都不归它管时返回 false,让文本流程照旧处置。
    /// </summary>
    private bool HandleClipFileDataResponse(RdpCliprdr.Pdu msg)
    {
        if (_clipFetchPhase == ClipFetchPhase.AwaitingDescriptor)
        {
            _clipFetchPhase = ClipFetchPhase.Idle;
            if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
            {
                _log("RDP cliprdr 远端没给文件清单(FAIL),这次文件取回作废");
                return true;
            }

            var items = RdpClipFiles.ParseFileGroupDescriptor(msg.Data);
            if (items.Length == 0)
            {
                _log($"RDP cliprdr 文件清单解不出来({msg.Data.Length} 字节,不是 cItems+n×588 的摆法),这次文件取回作废");
                return true;
            }

            BeginClipFileFetch(items);
            return true;
        }

        if (_clipFetchPhase == ClipFetchPhase.Running && !UseLongFormatNames)
        {
            // 短名模式:一条 FORMAT_DATA_RESPONSE 的正文就是整个流。
            if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
                _log($"RDP cliprdr 远端没给流 {_clipFetchIndex} 的内容(FAIL),跳过");
            else
            {
                WriteClipFetchChunk(0, msg.Data);
                _clipFetchPos = (ulong)msg.Data.Length;
            }
            CompleteClipFetchStream();
            return true;
        }

        // 长名模式下取内容走 FILECONTENTS_REQUEST(0x0009 应答),这里不该再见到文本以外的东西。
        return _clipFetchPhase == ClipFetchPhase.Running;
    }

    /// <summary>清单落地:建临时目录、把名字消毒去重,然后从第一条流开始取。</summary>
    private void BeginClipFileFetch(RdpClipFiles.Descriptor[] items)
    {
        _clipFetchItems = items;
        _clipFetchDir = Path.Combine(Path.GetTempPath(), "TalosRdpClip",
            DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            Directory.CreateDirectory(_clipFetchDir);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 文件取回临时目录建不起来({_clipFetchDir}):{ex.Message},这次文件取回作废");
            return;
        }

        _clipFetchPaths = new string[items.Length];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < items.Length; i++)
        {
            var baseName = RdpClipFiles.SafeFileName(items[i].FileName);
            var safe = baseName;
            for (var n = 2; !used.Add(safe); n++)
                safe = $"{baseName}-{n}";
            _clipFetchPaths[i] = Path.Combine(_clipFetchDir, safe);
        }

        _log($"RDP cliprdr 远端文件 {items.Length} 条,开始取回 {_clipFetchDir}");
        _clipFetchPhase = ClipFetchPhase.Running;
        _clipFetchIndex = -1;
        _clipFetchPos = 0;
        AdvanceClipFetch();
    }

    /// <summary>推进到下一条流:目录建好就过,文件开句柄发内容请求。取完了就收口交给本机剪贴板。</summary>
    private void AdvanceClipFetch()
    {
        CloseClipFetchStream();

        while (true)
        {
            _clipFetchIndex++;
            _clipFetchPos = 0;
            if (_clipFetchIndex >= _clipFetchItems.Length)
            {
                FinishClipFileFetch();
                return;
            }

            var item = _clipFetchItems[_clipFetchIndex];
            var path = _clipFetchPaths[_clipFetchIndex];
            if ((item.Attributes & RdpClipFiles.FileAttributeDirectory) != 0)
            {
                // 目录只建这一层:它的内容不在清单里,协议没有顺带递归取回的路子。
                try
                {
                    Directory.CreateDirectory(path);
                    _log($"RDP cliprdr 已建目录(内容不随清单报,取不到):{Path.GetFileName(path)}");
                }
                catch (Exception ex)
                {
                    _log($"RDP cliprdr 建目录 {Path.GetFileName(path)} 失败:{ex.Message}");
                }
                continue;
            }

            // 短名模式先在格式表里对好号;对不上的直接记缺,不开干等的句柄。
            if (!UseLongFormatNames &&
                (_clipFetchIndex >= _clipFetchContentIds.Length || _clipFetchContentIds[_clipFetchIndex] == 0))
            {
                _log($"RDP cliprdr 流 {_clipFetchIndex}({item.FileName})在格式表里没有对应的 FileContents,跳过");
                continue;
            }

            try
            {
                _clipFetchStream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read);
            }
            catch (Exception ex)
            {
                _log($"RDP cliprdr 建不出文件 {Path.GetFileName(path)}:{ex.Message},跳过");
                continue;
            }

            RequestClipFetchChunk();
            return;
        }
    }

    /// <summary>对当前流发一次内容请求:长名走分块 FILECONTENTS,短名按格式 id 要整个文件。</summary>
    private void RequestClipFetchChunk()
    {
        if (UseLongFormatNames)
        {
            // 流号用下标兼做对号(应答只回这一个字段),lindex 才是"第几个文件"。
            SendCliprdr(RdpClipFiles.BuildFileContentsRangeRequest(
                (uint)_clipFetchIndex, _clipFetchIndex, _clipFetchPos, ClipFetchChunk));
            return;
        }

        SendCliprdr(RdpCliprdr.BuildFormatDataRequest(_clipFetchContentIds[_clipFetchIndex]));
    }

    /// <summary>当前流取完(成功或记缺),写一笔流水账再推进。由接收线程调用。</summary>
    private void CompleteClipFetchStream()
    {
        if (_clipFetchIndex >= 0 && _clipFetchIndex < _clipFetchItems.Length && _clipFetchStream is not null)
            _log($"RDP cliprdr 流 {_clipFetchIndex}({_clipFetchItems[_clipFetchIndex].FileName})已写入 {_clipFetchPos} 字节");
        AdvanceClipFetch();
    }

    private void WriteClipFetchChunk(ulong position, byte[] data)
    {
        if (_clipFetchStream is not { } fs || data.Length == 0)
            return;
        try
        {
            fs.Seek((long)position, SeekOrigin.Begin);
            fs.Write(data, 0, data.Length);
        }
        catch (Exception ex)
        {
            _log($"RDP cliprdr 写文件块失败(偏移 {position}):{ex.Message}");
        }
    }

    /// <summary>全部流收口:把落盘成功的清单交给本机剪贴板,回环标记同步存下。</summary>
    private void FinishClipFileFetch()
    {
        _clipFetchPhase = ClipFetchPhase.Idle;
        CloseClipFetchStream();

        var all = _clipFetchPaths
            .Where(p => File.Exists(p) || Directory.Exists(p))
            .ToArray();
        if (all.Length == 0)
        {
            _log("RDP cliprdr 文件取回结束,但一个都没落盘成功,本机剪贴板不动");
            return;
        }

        lock (_clipLock)
            _lastRemoteClipFiles = all;
        _log($"RDP cliprdr 已取回 {all.Length} 条文件({(_clipFetchItems.Length > all.Length ? $"清单共 {_clipFetchItems.Length} 条" : "全数")}),写入本机剪贴板");
        ClipboardFilesFromRemote?.Invoke(all);
    }

    /// <summary>中断本轮取回(新一轮复制、通道重初始化、会话关闭都会走到)。半截文件留在临时目录,交给系统清理。</summary>
    private void AbortClipFileFetch()
    {
        if (_clipFetchPhase == ClipFetchPhase.Idle)
            return;
        _log("RDP cliprdr 上一轮文件取回被打断,作废");
        _clipFetchPhase = ClipFetchPhase.Idle;
        CloseClipFetchStream();
    }

    private void CloseClipFetchStream()
    {
        try
        {
            _clipFetchStream?.Dispose();
        }
        catch
        {
            // 关句柄失败不影响后续
        }
        _clipFetchStream = null;
    }

    /// <summary>
    /// 应答远端对我们报过的文件格式的 FORMAT_DATA_REQUEST。认出是文件流程返回 true
    /// (给不给得出内容都算 —— 给不出时内部已经如实回了 FAIL);确定不是才返回 false 走文本。
    /// </summary>
    private bool TryServeClipFileRequest(uint requested, uint streamId)
    {
        string[]? files;
        lock (_clipLock)
            files = _localClipFiles;

        // 文件报出时这两条格式 id 固定是 0xC001 / 0xC002+,本机快照清掉了也不能让请求落进文本分支。
        if (requested == RdpClipFiles.IdFileGroupDescriptor)
        {
            if (files is not { Length: > 0 })
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                _log("RDP cliprdr 远端要文件清单,但本机此刻没有报出的文件,回 FAIL");
                return true;
            }

            var (descriptor, paths, fresh) = EnsureLocalClipDescriptor(files);
            lock (_clipLock)
                _clipServedPaths = paths;
            SendCliprdr(descriptor);
            // 远端会反复来要同一份清单,只把第一回报上来,免得日志被同一个动作刷满。
            if (fresh)
                _log($"RDP cliprdr 已把本机文件清单交给远端({paths.Length} 条)");
            return true;
        }

        if (requested >= RdpClipFiles.IdFileContentsBase &&
            requested < RdpClipFiles.IdFileContentsBase + MaxClipOfferedFiles)
        {
            // 长名一条 FileContents 靠流号分文件;短名每文件一条,靠 id 对号。
            var index = UseLongFormatNames ? (int)streamId : (int)(requested - RdpClipFiles.IdFileContentsBase);
            ServeWholeClipFile(files, index);
            return true;
        }

        // 「首选放置效果」:内容是一个 4 字节 DWORD。只回 COPY —— 回 MOVE 的话
        // 远端会把原文件挪走,用户复制一次就变成了移动。
        if (requested == RdpClipFiles.IdPreferredDropEffect)
        {
            var effect = new byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(effect, RdpClipFiles.DropEffectCopy);
            SendCliprdr(RdpCliprdr.BuildFormatDataResponse(effect));
            return true;
        }

        return false;
    }

    /// <summary>
    /// 取当前这份文件清单对应的 FILEGROUPDESCRIPTORW 应答。已经算过就原样给回去 ——
    /// 远端对同一份清单会来回要很多次,每次重算既慢又会随文件变动漂移。
    /// 第三个返回值表示这次是不是新算的(日志只在新算时打一条)。
    /// </summary>
    private (byte[] Descriptor, string[] Paths, bool Fresh) EnsureLocalClipDescriptor(string[] files)
    {
        lock (_clipLock)
        {
            if (_localClipDescriptor is not null && SameFiles(files, _localClipDescriptorFor))
            {
                _localClipDescriptorAsks++;
                return (_localClipDescriptor, _localClipDescriptorPaths!, false);
            }
        }

        // 算的过程不占锁:目录里条数多的时候要把每个都 stat 一遍。
        var paths = new List<string>(files.Length);
        var items = DescribeLocalClipFiles(files, paths);
        var descriptor = RdpClipFiles.BuildFileGroupDescriptorResponse(items);
        var pathArr = paths.ToArray();
        var staleAsks = 0;

        lock (_clipLock)
        {
            // 另一个线程可能刚算完同一份,认它的。
            if (_localClipDescriptor is not null && SameFiles(files, _localClipDescriptorFor))
            {
                _localClipDescriptorAsks++;
                return (_localClipDescriptor, _localClipDescriptorPaths!, false);
            }

            staleAsks = _localClipDescriptorFor is null ? 0 : _localClipDescriptorAsks;
            _localClipDescriptor = descriptor;
            _localClipDescriptorPaths = pathArr;
            _localClipDescriptorFor = files;
            _localClipDescriptorAsks = 1;
        }

        // 日志放到锁外卖(它往下走到 UI 回调,不能带着 _clipLock)。
        if (staleAsks > 1)
            _log($"RDP cliprdr 上一份文件清单被远端要了 {staleAsks} 次(已按快照原样重发)");

        return (descriptor, pathArr, true);
    }

    /// <summary>
    /// 把本机快照的路径装成 FILEDESCRIPTORW 清单。读不动(已删/没权限)的条目跳过并记一句。
    /// <paramref name="paths"/> 收下同一份清单里每个条目对应的本机路径 ——
    /// 远端之后按 lindex(清单下标)来取内容,两边必须同长同序。
    /// </summary>
    private RdpClipFiles.Descriptor[] DescribeLocalClipFiles(string[] files, List<string> paths)
    {
        var items = new List<RdpClipFiles.Descriptor>(files.Length);
        foreach (var path in files)
        {
            try
            {
                var name = Path.GetFileName(path.TrimEnd('\\', '/'));
                if (Directory.Exists(path))
                {
                    items.Add(new RdpClipFiles.Descriptor(name,
                        RdpClipFiles.FileAttributeDirectory, 0, new DirectoryInfo(path).LastWriteTime.ToFileTime()));
                    paths.Add(path);
                    continue;
                }

                var fi = new FileInfo(path);
                if (!fi.Exists)
                {
                    _log($"RDP cliprdr 本机文件已不在清单里,不报进清单:{path}");
                    continue;
                }

                items.Add(new RdpClipFiles.Descriptor(name, (uint)fi.Attributes, (ulong)fi.Length, fi.LastWriteTime.ToFileTime()));
                paths.Add(path);
            }
            catch (Exception ex)
            {
                _log($"RDP cliprdr 读本机文件属性失败,不报进清单:{path}({ex.Message})");
            }
        }
        return items.ToArray();
    }

    /// <summary>整个文件一把给(老式 FORMAT_DATA_REQUEST)。太大不给:宁远端改走分块,也不一口吞。</summary>
    private void ServeWholeClipFile(string[]? files, int index)
    {
        if (files is null || index < 0 || index >= files.Length)
        {
            SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
            _log($"RDP cliprdr 远端要文件流 {index},超出本机清单范围({files?.Length ?? 0} 条),回 FAIL");
            return;
        }

        var path = files[index];
        try
        {
            if (Directory.Exists(path))
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataResponse([]));
                return;
            }

            var len = new FileInfo(path).Length;
            if (len > ClipWholeFileLimit)
            {
                SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
                _log($"RDP cliprdr 远端要整个 {Path.GetFileName(path)},但有 {len / 1024 / 1024}MB,超过 {ClipWholeFileLimit / 1024 / 1024}MB 上限,回 FAIL");
                return;
            }

            var content = File.ReadAllBytes(path);
            SendCliprdr(RdpCliprdr.BuildFormatDataResponse(content));
            _log($"RDP cliprdr 已把整个 {Path.GetFileName(path)} 交给远端({content.Length} 字节)");
        }
        catch (Exception ex)
        {
            SendCliprdr(RdpCliprdr.BuildFormatDataFailure());
            _log($"RDP cliprdr 读不出 {Path.GetFileName(path)}:{ex.Message},回 FAIL");
        }
    }

    /// <summary>
    /// 远端按块取本机文件。请求里的 lindex 是**文件清单里的下标**(不是流号),
    /// 每次只碰一个请求块,大文件不吃内存。
    /// </summary>
    private void HandleClipFileContentsRequest(RdpCliprdr.Pdu msg)
    {
        if (!RdpClipFiles.TryReadFileContentsRequest(
                msg.Data, out var streamId, out var index, out var flags, out var position, out var count))
        {
            _log($"RDP cliprdr 文件内容请求正文不够({msg.Data.Length} 字节),丢弃");
            return;
        }

        string[]? paths;
        lock (_clipLock)
            paths = _clipServedPaths;
        if (paths is null || index < 0 || index >= paths.Length)
        {
            SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
            _log($"RDP cliprdr 远端要第 {index} 个文件(标志 0x{flags:X},流 {streamId}),本机没有报出这一条,回 FAIL");
            return;
        }

        var path = paths[index];
        try
        {
            // 问大小:回 64 位大小。目录按空处理,协议里目录内容本来就是空的。
            if ((flags & RdpClipFiles.FileContentsSize) != 0)
            {
                var size = Directory.Exists(path) ? 0UL : (ulong)new FileInfo(path).Length;
                SendCliprdr(RdpClipFiles.BuildFileContentsSizeResponse(streamId, size));
                _log($"RDP cliprdr 远端问本机文件大小 {Path.GetFileName(path)} = {size} 字节");
                return;
            }

            if ((flags & RdpClipFiles.FileContentsRange) == 0)
            {
                SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
                _log($"RDP cliprdr 远端要文件内容的标志 0x{flags:X} 不认识,回 FAIL");
                return;
            }

            // 对端要多少都行,本端一次最多给 1MB,免得一条应答把内存顶爆。
            count = Math.Min(count, 1024u * 1024);

            if (Directory.Exists(path))
            {
                SendCliprdr(RdpClipFiles.BuildFileContentsResponse(streamId, []));
                return;
            }

            if (position == 0)
                _log($"RDP cliprdr 远端开始分块取本机文件 {Path.GetFileName(path)}({new FileInfo(path).Length} 字节)");

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            fs.Seek((long)position, SeekOrigin.Begin);
            var buffer = new byte[count];
            var got = 0;
            while (got < buffer.Length)
            {
                var n = fs.Read(buffer, got, buffer.Length - got);
                if (n <= 0)
                    break;
                got += n;
            }
            SendCliprdr(RdpClipFiles.BuildFileContentsResponse(streamId,
                got == buffer.Length ? buffer : buffer[..got]));
        }
        catch (Exception ex)
        {
            SendCliprdr(RdpClipFiles.BuildFileContentsFailure(streamId));
            _log($"RDP cliprdr 分块读 {Path.GetFileName(path)} 偏移 {position} 失败:{ex.Message},回 FAIL");
        }
    }

    /// <summary>远端回的一块文件内容:写盘、推进偏移,取完一条流再换下一条。</summary>
    private void HandleClipFileContentsResponse(RdpCliprdr.Pdu msg)
    {
        if (_clipFetchPhase != ClipFetchPhase.Running || !UseLongFormatNames)
        {
            _log($"RDP cliprdr 收到文件内容应答但没有对应的在途取回(flags 0x{msg.MsgFlags:X}),丢弃");
            return;
        }

        if (!RdpClipFiles.TryReadFileContentsResponse(msg.Data, out var streamId, out var payload))
        {
            _log($"RDP cliprdr 文件内容应答读不出({msg.Data.Length} 字节),丢弃");
            return;
        }

        if (streamId != (uint)_clipFetchIndex)
        {
            _log($"RDP cliprdr 内容应答的流号 {streamId} 与在途的 {_clipFetchIndex} 对不上,丢弃");
            return;
        }

        if ((msg.MsgFlags & RdpCliprdr.ResponseOk) == 0)
        {
            _log($"RDP cliprdr 远端没给流 {streamId} 的内容(FAIL),跳过这条文件");
            CompleteClipFetchStream();
            return;
        }

        // 应答里不带偏移(只有流号 + 数据),给的就是我们上一次要的那一段。
        WriteClipFetchChunk(_clipFetchPos, payload);
        _clipFetchPos += (ulong)payload.Length;

        var size = _clipFetchItems[_clipFetchIndex].Size;
        if (payload.Length == 0 || payload.Length < ClipFetchChunk || (size > 0 && _clipFetchPos >= size))
            CompleteClipFetchStream();   // 短块 = 到头,规范允许服务端少给
        else
            RequestClipFetchChunk();
    }

    /// <summary>
    /// 设备重定向通道 rdpdr 的握手(MS-RDPEFS)。这一版只走通"门票"那几步:
    /// 服务端宣告 → 本端回 id 确认 + 计算机名 → 服务端要能力 → 本端答能力。
    ///
    /// 它同时是**静态通道出站方向的对照实验**:规范上服务端是在收到本端的 id 确认之后
    /// 才发能力请求的。所以"我们发完 id 确认、服务端有没有接着发能力请求"这一条,
    /// 直接回答 cliprdr 卡了很久的那个悬案 —— 本端往静态通道发的字节到底到没到服务端。
    /// 到 cliprdr 那边,对端是 rdpclip(不等本端开口就自报就绪);到 rdpdr 这边,对端是 termdd
    /// (严格按握手顺序走)。两条通道各证一头。
    /// </summary>
    private void HandleRdpdr(byte[] payload)
    {
        if (_rdpdrChannel is not { } rdpdr)
            return;

        if (!RdpRdpdr.TryRead(payload, out var msg))
        {
            _log("RDP rdpdr 报文头部读不出,丢弃: " +
                Convert.ToHexString(payload.AsSpan(0, Math.Min(16, payload.Length))));
            return;
        }

        switch (msg.Id)
        {
            case RdpRdpdr.PktServerAnnounce:
            {
                if (!RdpRdpdr.TryReadAnnounce(msg.Data, out var major, out var minor, out var clientId))
                {
                    _log($"RDP rdpdr 服务端宣告正文不够({msg.Data.Length} 字节)");
                    return;
                }

                _log($"RDP rdpdr 服务端宣告(版本 {major}.{minor},客户端 id 0x{clientId:X8})");
                if (_rdpdrState != RdpdrState.WaitingAnnounce)
                {
                    // 会话重激活后服务端会重来一次。回过一次就不必再回,免得两边握手状态错开。
                    _log("RDP rdpdr 已握过手,这条宣告不再重回应答");
                    break;
                }
                SendChannelData(rdpdr, RdpRdpdr.BuildAnnounceReply(major, minor, clientId));
                SendChannelData(rdpdr, RdpRdpdr.BuildNameRequest(Environment.MachineName));
                _rdpdrState = RdpdrState.Announced;
                _log($"RDP rdpdr 本端已回 id 确认 + 计算机名({Environment.MachineName}),等能力请求");
                break;
            }

            case RdpRdpdr.PktServerCapability:
            {
                // 走到这里,说明上面那条 id 确认服务端确实收到了 —— 出站方向的铁证。
                var caps = RdpRdpdr.ReadCapabilities(msg.Data);
                RdpRdpdr.General server = default;
                foreach (var cap in caps)
                    if (cap.Type == RdpRdpdr.CapGeneral && RdpRdpdr.TryReadGeneral(cap, out var g))
                        server = g;

                _log($"RDP rdpdr 服务端能力请求已到(能力集 {caps.Count} 条," +
                    $"通用版本 {server.Version},协议 {server.Major}.{server.Minor})—— 本端 id 确认已被收下");
                SendChannelData(rdpdr, RdpRdpdr.BuildCapabilityResponse(server));
                _rdpdrState = RdpdrState.Capable;

                // 门票过了才轮到设备清单。默认关:打开即把本地盘只读暴露给远端,只在探针里显式开。
                // 宣告同时建好只读后端,之后服务端逐台回 Device Reply(出站铁证)并下发 IRP,交后端应答。
                if (_rdpdrDriveRedir)
                {
                    var drives = EnumerateLocalDrives(out var roots);
                    if (drives.Count == 0)
                    {
                        _log("RDP rdpdr 没找到可宣告的本地磁盘,设备清单跳过");
                    }
                    else
                    {
                        // 先按"设备 id→本地根"建好只读后端,再宣告 —— 服务端逐台回接收后
                        // 会立刻下发 CREATE/VOLUME 等 IRP,后端必须在第一条 IRP 到达前就位。
                        _rdpdrDrive?.Dispose();
                        _rdpdrDrive = new RdpRdpdrDrive(roots);
                        SendChannelData(rdpdr, RdpRdpdr.BuildDeviceListAnnounce(drives));
                        var names = string.Join(",", System.Linq.Enumerable.Select(drives, d => d.Name));
                        _log($"RDP rdpdr 本端已宣告设备清单({drives.Count} 台:{names}),只读后端已就位,等服务端逐台应答");
                    }
                }
                break;
            }

            case RdpRdpdr.PktDeviceReply:
            {
                if (!RdpRdpdr.TryReadDeviceReply(msg.Data, out var reply))
                {
                    _log($"RDP rdpdr 设备应答正文不够({msg.Data.Length} 字节)");
                    break;
                }

                // status 是 NTSTATUS,0 才算这台盘服务端收下了。收到任何应答,都证明本端
                // 发出去的设备清单确实抵达了服务端 —— cliprdr "发了没人收"的通道层嫌疑到此排除。
                _log(reply.Status == 0
                    ? $"RDP rdpdr 服务端已接收设备 id {reply.DeviceId}(status 0x{reply.Status:X8})—— 出站铁证"
                    : $"RDP rdpdr 服务端拒绝设备 id {reply.DeviceId}(status 0x{reply.Status:X8})");
                break;
            }

            case RdpRdpdr.PktClientIdConfirm:
                // 服务端把我们那条 id 确认原样回显回来(pakid 同值 0x4343)。握手已按此推进,这里只记一笔。
                _log("RDP rdpdr 服务端回显本端的客户端 id 确认(握手已收到,无需再动)");
                break;

            case RdpRdpdr.PktIoRequest:
            {
                // 服务端认了盘就同步等完成:不回 IRP,远端点开映射盘会一直转圈。
                // 有只读后端就整条交给它(CREATE/卷信息/目录枚举/读文件…),拿回 (status, output)
                // 包成完成响应发回;没开重定向(后端为 null)时退回统一回 STATUS_UNSUCCESSFUL,
                // 让盘显示但点开给出干净错误,而不是把会话拖死。
                if (!RdpRdpdr.TryReadIoRequest(msg.Data, out var irp))
                {
                    _log($"RDP rdpdr I/O 请求正文不够({msg.Data.Length} 字节),对不上完成 id,不回");
                    break;
                }

                if (_rdpdrDrive is null)
                {
                    SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                        irp.DeviceId, irp.CompletionId, RdpRdpdr.StatusUnsuccessful));
                    break;
                }

                if (!_rdpdrDrive.TryHandle(irp, out var ioStatus, out var output))
                {
                    _log($"RDP rdpdr I/O 请求 设备{irp.DeviceId} 完成{irp.CompletionId} " +
                        $"Major 0x{irp.Major:X8} 解析失败,回 STATUS_UNSUCCESSFUL");
                    SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                        irp.DeviceId, irp.CompletionId, RdpRdpdr.StatusUnsuccessful));
                    break;
                }

                SendChannelData(rdpdr, RdpRdpdr.BuildIoCompletion(
                    irp.DeviceId, irp.CompletionId, ioStatus, 0, output));
                _log($"RDP rdpdr I/O 请求 设备{irp.DeviceId} 文件{irp.FileId} 完成{irp.CompletionId} " +
                    $"Major 0x{irp.Major:X8} Minor 0x{irp.Minor:X8} → 0x{ioStatus:X8}(输出 {output.Length} 字节)");
                break;
            }

            default:
                _log($"RDP rdpdr {RdpRdpdr.Name(msg.Type, msg.Id)},本端这一条还没实现处理");
                break;
        }
    }

    /// <summary>把本地固定盘列成待宣告的设备表:一台文件系统设备,盘符当 8 字节 DOS 名,设备数据留空。
    /// 同时产出"设备 id→本地根路径"映射,交给只读后端 <see cref="RdpRdpdrDrive"/> 做 IRP 落地。</summary>
    private static List<RdpRdpdr.Device> EnumerateLocalDrives(out Dictionary<uint, string> roots)
    {
        var list = new List<RdpRdpdr.Device>();
        roots = new Dictionary<uint, string>();
        uint id = 1;
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.DriveType != DriveType.Fixed)
                    continue;
                // 盘符取根路径首字母("C:\" → "C"),这是服务端认设备的 DOS 名。
                var letter = drive.Name.Length > 0 ? drive.Name[..1] : drive.Name;
                list.Add(new RdpRdpdr.Device(RdpRdpdr.DtypFilesystem, id, letter, System.Array.Empty<byte>()));
                roots[id] = drive.Name;   // 根路径(如 "C:\")交给后端做路径映射
                id++;
            }
            catch
            {
                // 可移动/网络盘枚举时偶发抛异常,跳过这一台就是,不影响其余设备。
            }
        }
        return list;
    }

    /// <summary>把 SC_NET 回来的通道号与 CS_NET 的声明顺序对上号。</summary>
    private void BindChannelNames(RdpMcs.McsConnectInfo info)
    {
        for (var i = 0; i < info.VirtualChannels.Length && i < RdpMcs.StaticChannels.Length; i++)
        {
            var name = RdpMcs.StaticChannels[i].Name;
            _channelNames[info.VirtualChannels[i]] = name;
            if ((RdpMcs.DeclaredChannelOptions(name) & RdpMcs.ChannelOptionShowProtocol) != 0)
                _showProtocolChannels.Add(info.VirtualChannels[i]);
        }

        foreach (var (id, name) in _channelNames)
        {
            if (name == RdpMcs.DrdynvcChannelName)
                _drdynvcChannel = id;
            else if (name == RdpMcs.CliprdrChannelName)
                _cliprdrChannel = id;
            else if (name == RdpMcs.RdpdrChannelName)
                _rdpdrChannel = id;
        }

        // 收发都按这张表走,但它必须看得见:通道号绑错时「 inbound 能读懂、outbound 对端不认」
        // 这种半通状态只能靠这行和真机对得上号。
        _log("RDP 静态通道号绑定: " + string.Join(" ",
            _channelNames.OrderBy(kv => kv.Key).Select(kv => $"{kv.Value}={kv.Key}")));
    }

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

        if (resized)
        {
            _frame = new RdpFramebuffer(width, height);
            _log($"RDP 桌面尺寸切到 {width}x{height}");
        }

        SendSharePdu(RdpCapabilities.BuildConfirmActive(
            _userId, _shareId, serverChannel, (ushort)width, (ushort)height, 0));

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
        if (resized)
            Emit(0, 0, width, height, resized: true);

        // 重激活期间攒下的最后一个目标尺寸(窗口可能还在拖),这时才是能发的时候。
        _reactivating = false;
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
        if (!_alive || _shareId == 0)
            return;

        try
        {
            SendRefreshRect(0, 0, (ushort)(_frame.Width - 1), (ushort)(_frame.Height - 1));
        }
        catch (Exception ex)
        {
            _log($"RDP 请求重绘失败: {ex.Message}");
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

        var targetWidth = ClampEven(width, MinWidth, MaxWidth);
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

    private void SendMonitorLayout(int targetWidth, int targetHeight)
    {
        if (_drdynvcChannel is not { } drdynvc || _displayChannel is not { } display)
        {
            _log($"RDP 服务端没开显示器布局通道,{targetWidth}x{targetHeight} 这次改不了");
            return;
        }

        try
        {
            var layout = RdpDynamicChannel.BuildMonitorLayout(targetWidth, targetHeight);
            SendChannelData(drdynvc, RdpDynamicChannel.BuildData(display, layout));
            _log($"RDP 请求远端桌面改成 {targetWidth}x{targetHeight}" +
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
        if (!_alive || !RdpKeymap.TryMap(keysym, out _, out _))
            return;

        EnqueueInput(InputOp.KeyEvent(down, keysym));
    }

    private void SendKeyCore(bool down, int keysym)
    {
        if (!_alive || !RdpKeymap.TryMap(keysym, out var scanCode, out var extended))
            return;

        try
        {
            SendRaw(RdpInput.BuildFastPathKey(scanCode, down, extended));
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
            foreach (var ch in text)
            {
                // 控制字符(\r\n\t)不走文本通道:它们该由键位事件(Enter/Tab)送。
                if (char.IsControl(ch))
                    continue;

                events.Add(RdpInput.UnicodeEvent(ch, down: true));
                events.Add(RdpInput.UnicodeEvent(ch, down: false));
                if (events.Count >= RdpInput.MaxEventsPerFastPathInput - 1)
                {
                    SendRaw(RdpInput.BuildFastPathInput(events.ToArray()));
                    events.Clear();
                }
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

    private void SendWheelCore(int x, int y, int delta)
    {
        if (!_alive || delta == 0)
            return;

        // 一格 = WHEEL_DELTA(120)。零碎增量先攒着,凑满一格才发。
        // 反向时丢掉上一方向的零头,不然往回滚的第一格会被它抵掉。
        if (_wheelRemainder != 0 && Math.Sign(_wheelRemainder) != Math.Sign(delta))
            _wheelRemainder = 0;

        var total = _wheelRemainder + delta;
        var notches = total / 120;
        _wheelRemainder = total - notches * 120;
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
                SendRaw(RdpInput.BuildFastPathWheel(step, px, py));
                notches -= step;
            }
        }
        catch (Exception ex)
        {
            _log($"RDP 发送滚轮失败: {ex.Message}");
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
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _alive = false;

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
    }
}
