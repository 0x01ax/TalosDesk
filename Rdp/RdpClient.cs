using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Threading;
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

    /// <summary>虚拟通道号 → 通道名(靠 CS_NET 的声明顺序对号)。</summary>
    private readonly Dictionary<ushort, string> _channelNames = [];

    private ushort? _drdynvcChannel;
    private ushort? _displayChannel;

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

    private int _lastX = -1;
    private int _lastY = -1;
    private int _lastButtons;

    public event Action<RemoteFrame>? Frame;
    public event Action<string>? Status;
    public event Action<int>? Closed;

    /// <summary>远端光标形状/可见性变化。可能在接收线程触发,窗格自己回 UI 线程。</summary>
    public event Action<RemotePointerState>? Pointer;

    /// <summary>服务端报告的光标位置(实测这两台服务端不发,留着备用)。</summary>
    public event Action<int, int>? PointerPosition;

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
    public static RdpClient Connect(
        string host, int port, string user, string password, Action<string> log,
        string? expectedFingerprint = null, int width = DefaultWidth, int height = DefaultHeight,
        RdpProtocol requestedProtocols = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx)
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
            if (confirm.Length < 8 || (ushort)((confirm[^2] << 8) | confirm[^1]) != channel)
                _log($"RDP 通道 {channel} 的加入回执对不上({Convert.ToHexString(confirm)}),先继续");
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
                    continue;
                }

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

        if (!RdpSharePdus.TryReadHeader(rdp, out var pduType, out var pduSource, out var pduType2, out var offset))
        {
            _log($"RDP 收到无法识别的慢路径帧({rdp.Length} 字节),丢弃");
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

            // 逐块日志只在 trace 或解码异常真的涨了时才落盘:AppLog 每行开一次文件,
            // 全屏渐变刷新(如 176.59 的锁屏壁纸)上千块 64x64 瓦片会把收帧线程卡在磁盘 I/O 上,
            // 画面表现为一点点爬着渲染。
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

        if (maxX > minX && maxY > minY)
            Emit(minX, minY, maxX - minX, maxY - minY);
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
                if (!RdpPointerCodec.TryParseShape(data, out var shape, out var cacheIndex))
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

        var block = new byte[width * 4 * height];
        for (var row = 0; row < height; row++)
            Buffer.BlockCopy(frame.Pixels, (y + row) * stride + x * 4, block, row * width * 4, width * 4);

        if (Interlocked.Exchange(ref _firstFrame, 1) == 0)
        {
            _log($"RDP 首帧已到({screenWidth}x{screenHeight})");
            Status?.Invoke($"已连上 {screenWidth}x{screenHeight}");
        }

        Frame?.Invoke(new RemoteFrame
        {
            X = x,
            Y = y,
            Width = width,
            Height = height,
            Block = block,
            ScreenWidth = screenWidth,
            ScreenHeight = screenHeight,
            Resized = resized,
        });
    }

    // ---- 虚拟通道 ----

    /// <summary>
    /// 静态虚拟通道数据。rdpdr/cliprdr/rdpsnd 本端没接,直接丢;
    /// drdynvc 是通道管理器,显示器布局(自适应分辨率)就挂在它下面。
    /// </summary>
    private void HandleChannelData(string channelName, byte[] data)
    {
        if (channelName != RdpMcs.DrdynvcChannelName)
            return;

        if (_drdynvcChannel is not { } drdynvc)
            return;

        if (!RdpDynamicChannel.TryUnwrapChannelData(data, out var dvc))
        {
            _log($"RDP drdynvc 报文长度不对({data.Length} 字节),丢弃: " +
                Convert.ToHexString(data.AsSpan(0, Math.Min(16, data.Length))));
            return;
        }

        if (!RdpDynamicChannel.TryParse(dvc, out var pdu))
        {
            _log($"RDP drdynvc 报文读不出命令,丢弃: " +
                Convert.ToHexString(dvc.AsSpan(0, Math.Min(16, dvc.Length))));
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
                // 只认显示器布局通道:其它通道答应了也用不上,明确拒绝比干挂着好。
                var supported = pdu.ChannelName == RdpDynamicChannel.DisplayControlChannelName;
                if (supported)
                    _displayChannel = pdu.ChannelId;

                SendChannelData(drdynvc, RdpDynamicChannel.BuildCreateResponse(
                    pdu.ChannelId, supported ? 0 : RdpDynamicChannel.StatusNotFound));
                _log($"RDP 动态通道 {pdu.ChannelName ?? "(未命名)"}" +
                    (supported ? $" 已接受(通道 {pdu.ChannelId})" : " 不受支持,已拒绝"));
                break;
            }

            case RdpDynamicChannel.CmdData:
            case RdpDynamicChannel.CmdDataFirst:
                // 显示器布局通道上服务端也可能回数据(比如它自己的能力通告),先只记录下来。
                _log($"RDP 动态通道 {pdu.ChannelId} 回数据 {pdu.Payload.Length} 字节: " +
                    Convert.ToHexString(pdu.Payload.AsSpan(0, Math.Min(24, pdu.Payload.Length))));
                break;
        }
    }

    /// <summary>
    /// 往静态虚拟通道写数据:套 MCS Send Data Request 发到它自己的通道号上。
    /// 注意**没有**会话 PDU 头 —— 通道载荷就是它自己的协议。
    /// </summary>
    private void SendChannelData(ushort channel, byte[] payload)
    {
        lock (_sendLock)
        {
            if (_disposed)
                return;

            _conn.WriteTpkt(RdpMcs.BuildSendDataRequest(
                _userId, channel, RdpDynamicChannel.WrapChannelData(payload)));
        }
    }

    /// <summary>把 SC_NET 回来的通道号与 CS_NET 的声明顺序对上号。</summary>
    private void BindChannelNames(RdpMcs.McsConnectInfo info)
    {
        for (var i = 0; i < info.VirtualChannels.Length && i < RdpMcs.StaticChannels.Length; i++)
            _channelNames[info.VirtualChannels[i]] = RdpMcs.StaticChannels[i].Name;

        foreach (var (id, name) in _channelNames)
        {
            if (name == RdpMcs.DrdynvcChannelName)
                _drdynvcChannel = id;
        }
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
        if (!_alive)
            return;

        // 一格 = WHEEL_DELTA(120)。触摸板那种小增量按符号兜底成至少一格。
        var notches = delta / 120;
        if (notches == 0)
            notches = delta > 0 ? 1 : -1;

        try
        {
            SendRaw(RdpInput.BuildFastPathWheel(
                notches,
                (ushort)Math.Clamp(x, 0, _frame.Width - 1),
                (ushort)Math.Clamp(y, 0, _frame.Height - 1)));
        }
        catch (Exception ex)
        {
            _log($"RDP 发送滚轮失败: {ex.Message}");
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _alive = false;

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
    }
}
