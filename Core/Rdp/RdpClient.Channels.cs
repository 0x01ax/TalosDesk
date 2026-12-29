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

// 虚拟通道分流、drdynvc(显示控制/GFX)与 rdpsnd 声音入口(由 RdpClient.cs 拆出)。
public sealed partial class RdpClient : IRemoteSession
{
    // ---- 虚拟通道 ----

    /// <summary>
    /// 静态虚拟通道数据。先按通道把可能被服务端拆开的分片攒回一整条,
    /// 再分流:cliprdr 走剪贴板,rdpdr 走设备重定向,rdpsnd 走声音重定向,
    /// drdynvc 是通道管理器(自适应分辨率挂在它下面)。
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

        if (channelName == RdpMcs.RdpSndChannelName)
        {
            HandleRdpsnd(payload);
            return;
        }

        if (channelName != RdpMcs.DrdynvcChannelName)
            return;

        HandleDrdynvcPayload(payload);
    }

    /// <summary>
    /// 处理一条 drdynvc 报文(裸报文:TCP drdynvc 静态通道剥掉 CHANNEL_PDU_HEADER 后的载荷,
    /// 或 RDP-UDP 隧道 Tunnel Data 的载荷)。Soft-Sync Request 不是 drdynvc 命令,先单独认。
    /// </summary>
    private void HandleDrdynvcPayload(byte[] payload)
    {
        if (RdpMultitransport.TryParseSoftSyncRequest(payload, out var softSyncRequest))
        {
            HandleSoftSyncRequest(softSyncRequest);
            return;
        }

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

        _serverMaxMonitors = maxMonitors;
        _log($"RDP 显示器布局 服务端能力集: 显示器数 {maxMonitors} 区域 {areaA}x{areaB}");

        // 连接初期通道还没建好时 Resize 先把目标记在了 _pendingResize,能力集到了才真能发。
        if (_pendingResize is { } pending)
        {
            _pendingResize = null;
            if (pending.Width != _frame.Width || pending.Height != _frame.Height)
                SendMonitorLayout(pending.Width, pending.Height);
        }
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
        // TCP 与 UDP 隧道的图形报文都从这里进入，统一在解码前开始新覆盖轮次。
        BeginRequestedFirstImageRefresh();
        if (_gfx is null)
        {
            _gfx = new RdpGfxRenderer(_frame.Pixels, _frame.Width, _frame.Height) { Performance = Performance };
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

        var unwrapStarted = Performance.Start();
        var unwrapped = _gfxWire.TryUnwrap(message, out var plain, out var note);
        Performance.Finish(RenderStage.GfxUnwrap, unwrapStarted, message.Length);
        if (!unwrapped)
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

        Emit(dirty.X, dirty.Y, dirty.Width, dirty.Height, resized, _gfx.LastFlushChanged, _gfx.CompleteImage);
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

            // Soft-Sync 之后 drdynvc 出站走 RDP-UDP 隧道:裸报文,不拆片、不带 CHANNEL_PDU_HEADER。
            // 这里和「发 Soft-Sync Response + 置 _drdynvcOnTunnel」在同一把 _sendLock 内,
            // 不会出现 Response 已发、数据却还往 TCP 写的情况。
            if (channel == _drdynvcChannel && _drdynvcOnTunnel && _tunnel is { } tunnel)
            {
                try
                {
                    tunnel.Send(payload);
                }
                catch (Exception ex)
                {
                    _log($"RDP-UDP 隧道发送失败: {ex.Message}");
                }
                return;
            }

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

    // ---- rdpsnd:声音重定向(MS-RDPEA)----

    /// <summary>
    /// 声音通道入口。服务端只在会话开了声音重定向时才往这条通道发东西;
    /// 本端没开开关或没有可用音频后端时静默丢弃,不建会话对象。
    /// </summary>
    private void HandleRdpsnd(byte[] payload)
    {
        if (!_audioEnabled)
            return;

        if (_rdpsnd is null)
        {
            if (_rdpsndChannel is not { } channel)
                return;

            var backend = PlatformServices.Audio;
            if (backend is null || !backend.IsAvailable)
                return;

            _rdpsnd = new RdpRdpsndSession(pdu => SendChannelData(channel, pdu), backend, _log);
            _log($"RDP 声音重定向启用(rdpsnd 通道 {channel})");
        }

        _rdpsnd.Handle(payload);
    }
}
