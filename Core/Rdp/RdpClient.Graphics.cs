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

// 位图/FastPath/GFX/指针更新与上屏(由 RdpClient.cs 拆出)。
public sealed partial class RdpClient : IRemoteSession
{
    // ---- 收帧 ----

    private void HandleFrame(RdpFrame frame)
    {
        if (frame.IsFastPath)
        {
            var rawUpdates = RdpFastPath.ParseUpdates(frame.Payload);
            FastPathUpdates?.Invoke(rawUpdates);

            // 诊断钩子看的是原始分片;真正送给解码层的是拼好的完整更新(压缩/残片已过滤)。
            var updates = _fastPathReassembler.Push(rawUpdates);
            LogFastPathDrops();

            foreach (var update in updates)
            {
                if (update.UpdateCode == RdpFastPath.UpdateTypeBitmap)
                {
                    ApplyBitmap(update.Data);
                    continue;
                }

                if (update.UpdateCode == RdpFastPath.UpdateTypePalette)
                {
                    ApplyPalette(update.Data);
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

        // Server Initiate Multitransport Request 也走 I/O 通道、不自带会话 PDU 头,
        // 不先认就会落到下面被当成「无法识别的帧」丢掉。
        if (RdpMultitransport.TryParseInitiateRequest(rdp, out var multitransportRequest))
        {
            HandleMultitransportRequest(multitransportRequest);
            return;
        }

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
            offset + RdpSharePdus.ShareDataHeaderLength + 2 <= rdp.Length)
        {
            // 慢路径更新:共享控制头 6 + 共享数据头 12 之后是 updateType(2) + 更新体。
            var updateStart = offset + RdpSharePdus.ShareDataHeaderLength;
            var updateType = rdp[updateStart] | (rdp[updateStart + 1] << 8);
            if (updateType == RdpBitmapUpdate.UpdateTypeBitmap)
                ApplyBitmap(rdp[updateStart..]);
            else if (updateType == RdpPaletteUpdate.UpdateTypePalette)
                ApplyPalette(rdp[updateStart..]);
            else
                NoteUpdate(updateType, rdp.Length - updateStart);
            return;
        }

        if (pduType == RdpSharePdus.PduTypeData && pduType2 == RdpSharePdus.PduType2SetErrorInfo)
        {
            if (RdpSharePdus.TryReadErrorInfo(rdp, out var errorInfo))
            {
                CloseErrorInfo = errorInfo;
                var reason = $"服务端断开:{RdpErrorInfo.Describe(errorInfo)}(0x{errorInfo:X8})";
                _log($"RDP 服务端发来 Set Error Info: {reason}");
                throw new RdpException(reason);
            }

            _log("RDP 服务端发来 Set Error Info,但载荷不够 4 字节,读不出错误码");
            return;
        }

        if (pduType == RdpSharePdus.PduTypeData &&
            pduType2 is RdpSharePdus.PduType2ShutdownRequest or RdpSharePdus.PduType2ShutdownDenied)
        {
            if (pduType2 == RdpSharePdus.PduType2ShutdownRequest)
            {
                _log("RDP 服务端发来 Shutdown Request(服务端要关机或重启)");
                // Shutdown Request 本身没有错误码字段;记成 ERRINFO 关机码,遮罩才能显示原因,
                // 自动重连也会据此停手(服务端要关机,立刻重连只会白撞)。
                CloseErrorInfo = RdpErrorInfo.ServerShutdown;
                throw new RdpException("服务端正在关机或重启,会话已断开");
            }

            _log("RDP 服务端发来 Shutdown Denied");
            return;
        }

        _log($"RDP 慢路径 pduType=0x{pduType:X4}" +
            (pduType == RdpSharePdus.PduTypeData ? $" pduType2=0x{pduType2:X2}" : ""));
    }

    /// <summary>
    /// FastPath 分片/压缩丢弃只在计数变化时记一行:坏流可能一次冲上万条,
    /// 逐条打日志会把 AppLog 刷爆。
    /// </summary>
    private void LogFastPathDrops()
    {
        var compressed = _fastPathReassembler.DroppedCompressed;
        var fragments = _fastPathReassembler.DroppedFragments;
        if (compressed != _loggedFpDroppedCompressed)
        {
            _loggedFpDroppedCompressed = compressed;
            _log($"RDP 丢弃 FastPath 压缩更新(累计 {compressed} 条):本端未协商压缩");
        }
        if (fragments != _loggedFpDroppedFragments)
        {
            _loggedFpDroppedFragments = fragments;
            _log($"RDP 丢弃不完整 FastPath 分片(累计 {fragments} 片)");
        }
    }

    /// <summary>
    /// 把一条位图更新贴进帧缓冲,再把「这条 PDU 里所有矩形的外包框」合成一帧推给窗格。
    /// 不分框推送是有意的:窗格攒 64 帧就丢光并要全量重绘,一个 PDU 拆成几十个
    /// Invoke 只会让它更快走到那条兜底路径。
    /// </summary>
    private void ApplyBitmap(byte[] data)
    {
        BeginRequestedFirstImageRefresh();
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
                _frame.Apply(rect, _palette);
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

        var elapsedTicks = Stopwatch.GetTimestamp() - startedAt;
        Performance.Record(RenderStage.BitmapDecode, elapsedTicks, data.Length);
        CountDecode(rects, elapsedTicks);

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

    /// <summary>
    /// 调色板更新(FastPath Palette 与慢路径 updateType=0x0002 载荷布局相同)。
    /// 当前会话按 32bpp 协商,服务端一般不发 8bpp 位图;收到就记下,
    /// 之后若有 8bpp 索引位图到达就按它查色。同一种更新只记一次日志。
    /// </summary>
    private void ApplyPalette(byte[] data)
    {
        byte[] palette;
        try
        {
            palette = RdpPaletteUpdate.Parse(data);
        }
        catch (RdpException ex)
        {
            _log($"RDP 调色板更新解析失败: {ex.Message}");
            return;
        }

        _palette = palette;
        if (_notedUpdates.Add(RdpFastPath.UpdateTypePalette))
            _log($"RDP 收到调色板更新({palette.Length / RdpPaletteUpdate.BytesPerEntry} 色)");
    }

    private void NoteUpdate(int updateCode, int size)
    {
        // 其它非位图更新先不渲染,但第一次见到要留个记号:排查「为什么没有鼠标」时用得上。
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

    private RdpFramebuffer? _publishedFramebuffer;
    private bool _publishedCompleteImage;
    private void BeginRequestedFirstImageRefresh()
    {
        // UI 线程只投递标记；覆盖图和 GFX surface 始终由接收线程修改。
        // 旧分辨率的请求不能解锁新画布，发送失败也不会产生标记。
        RdpFramebuffer? target;
        // 与发送共用锁，防止重绘响应快于 UI 线程投递标记而丢失这一轮确认。
        lock (_sendLock) target = Interlocked.Exchange(ref _firstImageRefreshTarget, null);
        if (target is null || !ReferenceEquals(target, _frame)) return;
        target.BeginFirstImageRefresh();
        _gfx?.BeginFirstImageRefresh();
    }
    private void Emit(int x, int y, int width, int height, bool resized = false, bool changed = true, bool? completeImage = null)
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
        var complete = completeImage ?? frame.CommitImage();
        var becameComplete = complete && (!ReferenceEquals(_publishedFramebuffer, frame) || !_publishedCompleteImage);
        _publishedFramebuffer = frame; _publishedCompleteImage = complete;

        // 【自愈节拍只跟真正的画面更新走】Pump 每读一条 RDP 报文(含输入事件确认、
        // 指针位置、通道数据)都算一帧的话,打字也会被误当成「画面在动」;
        // 只有这里真的要推像素上屏了,才把这块脏区记进自愈判定。
        //
        // changed=false:重绘出来的像素与画布一模一样(刷新回包把同一张桌面重发一遍)。
        // 不算新活动 —— 否则慢 H.264 下回包要跨秒到齐,冷却一到又补刷新,打开文件夹
        // 时就变成周期性的全屏重编码,持续卡顿。
        _idleHeal.OnFrame(Environment.TickCount64, x, y, width, height, changed);

        var first = Interlocked.Exchange(ref _firstFrame, 1) == 0;
        if (first)
        {
            _log($"RDP 首帧已到({screenWidth}x{screenHeight})");
            Status?.Invoke($"已连上 {screenWidth}x{screenHeight}");
        }

        // 像素没变、也不是换尺寸/首帧:窗格那边看到的还是同一张画面,不必再推一次。
        var requested = Interlocked.Exchange(ref _fullUpdateRequested, 0) != 0;
        if (!changed && !resized && !first && !becameComplete && !requested)
            return;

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
            CompleteImage = complete,
        });
    }

}
