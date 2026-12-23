using System.Runtime.InteropServices;
using TalosDesk.Platform;
using TalosDesk.Rdp;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// Linux 的 H.264 解码后端:运行时动态加载 FFmpeg 的 libavcodec / libavutil 做软解。
///
/// 【为什么动态加载】各发行版自带 FFmpeg 的主版本不同(libavcodec.so.58~62),
/// 不把某个版本写死成编译期依赖;机器上没装 FFmpeg 时 <see cref="IsAvailable"/> 为 false,
/// 协议层据此关闭 AVC 能力、退回非 H264 渲染路径。
///
/// 【两种调用形态与 NV12 布局】
///  · <see cref="IH264Decoder.TryDecodeAnnexB"/>:AVC420 一次性解码,输出
///    alignedWidth×alignedHeight 的紧凑 NV12(不足处填 0),调用方自行按对齐画幅裁剪;
///  · <see cref="IH264Session"/>:AVC444 常驻会话,输出解码器裁剪后的紧凑 NV12,
///    并把可见宽高如实报给 DecodedWidth/DecodedHeight,两者自洽。
/// </summary>
internal sealed class LinuxH264Backend : IH264Decoder
{
    private static readonly Lazy<(FfmpegApi? Api, string Note)> Loaded = new(Load, isThreadSafe: true);

    private readonly FfmpegApi? _api;
    private readonly string _note;

    public LinuxH264Backend()
    {
        var (api, note) = Loaded.Value;
        _api = api;
        _note = note;
    }

    public bool IsAvailable => _api is not null;

    public bool TryDecodeAnnexB(byte[] annexB, int alignedWidth, int alignedHeight, out byte[] nv12, out string note)
    {
        nv12 = [];
        if (_api is null)
        {
            note = _note;
            return false;
        }

        if (annexB.Length == 0)
        {
            note = "码流为空";
            return false;
        }

        var outW = alignedWidth > 0 ? alignedWidth & ~1 : 0;
        var outH = alignedHeight > 0 ? alignedHeight & ~1 : 0;

        DecoderCore? core = null;
        try
        {
            core = new DecoderCore(_api);
            byte[]? last = null;
            foreach (var au in SplitAccessUnitsByAud(annexB))
                last = core.Feed(au, outW, outH) ?? last;

            // 一帧可能还压在解码器的重排缓冲里:喂空包冲出来。
            last = core.Flush(outW, outH) ?? last;

            if (last is null || last.Length == 0)
            {
                note = "FFmpeg 没有解出画面";
                return false;
            }

            nv12 = last;
            note = "";
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OverflowException or OutOfMemoryException)
        {
            note = ex.Message;
            return false;
        }
        finally
        {
            core?.Dispose();
        }
    }

    public IH264Session? TryOpenSession(out string note)
    {
        if (_api is null)
        {
            note = _note;
            return null;
        }

        try
        {
            var session = new LinuxH264Session(_api);
            note = "";
            return session;
        }
        catch (Exception ex) when (ex is InvalidOperationException or OutOfMemoryException)
        {
            note = ex.Message;
            return null;
        }
    }

    private static (FfmpegApi? Api, string Note) Load()
    {
        var api = FfmpegApi.TryLoad(out var error);
        return api is null ? (null, "FFmpeg 不可用:" + error) : (api, "");
    }

    /// <summary>
    /// 按 AUD(NAL type 9)把码流切成访问单元;没有 AUD 的码流退回按 VCL 切。
    /// 与 Windows 版 MediaFoundationH264.SplitAccessUnitsByAud 口径一致。
    /// </summary>
    internal static List<byte[]> SplitAccessUnitsByAud(byte[] data)
    {
        var nals = H264Bitstream.SplitAnnexB(data);
        if (!nals.Any(n => n.Type == 9))
            return H264Bitstream.SplitAccessUnits(data);

        var result = new List<byte[]>();
        var current = new List<byte>();
        var seenAud = false;

        foreach (var nal in nals)
        {
            if (nal.Type == 9)
            {
                if (seenAud && current.Count > 0)
                {
                    result.Add(current.ToArray());
                    current.Clear();
                }

                current.AddRange(nal.Data);
                seenAud = true;
                continue;
            }

            current.AddRange(nal.Data);
        }

        if (current.Count > 0)
            result.Add(current.ToArray());

        return result;
    }

    /// <summary>
    /// 一个 libavcodec 解码器上下文的薄封装:一次一帧地喂访问单元、取 NV12。
    /// 所有调用都发生在持有它的线程上。
    /// </summary>
    internal sealed class DecoderCore : IDisposable
    {
        private readonly FfmpegApi _api;
        private IntPtr _ctx;
        private IntPtr _frame;
        private IntPtr _packet;
        private bool _disposed;

        /// <summary>最近一帧解码输出的可见宽(FFmpeg 报的裁剪后尺寸)。</summary>
        public int FrameWidth { get; private set; }

        /// <summary>最近一帧解码输出的可见高。</summary>
        public int FrameHeight { get; private set; }

        public DecoderCore(FfmpegApi api)
        {
            _api = api;

            var codec = api.FindDecoder(FfmpegApi.CodecIdH264);
            if (codec == IntPtr.Zero)
                throw new InvalidOperationException("FFmpeg 未内置 H.264 解码器");

            _ctx = api.AllocContext3(codec);
            if (_ctx == IntPtr.Zero)
                throw new InvalidOperationException("avcodec_alloc_context3 失败");

            var options = IntPtr.Zero;
            try
            {
                // 单线程:帧线程会把画面攒在内部缓冲里延迟输出,桌面流要的是低延迟。
                api.DictSet(ref options, "threads", "1", 0);
                var rc = api.Open2(_ctx, codec, ref options);
                if (rc < 0)
                    throw new InvalidOperationException($"avcodec_open2 失败:{api.ErrorText(rc)}");
            }
            catch
            {
                api.FreeContext(ref _ctx);
                throw;
            }
            finally
            {
                if (options != IntPtr.Zero)
                    api.DictFree(ref options);
            }

            _frame = api.FrameAlloc();
            _packet = api.PacketAlloc();
            if (_frame == IntPtr.Zero || _packet == IntPtr.Zero)
            {
                Dispose();
                throw new InvalidOperationException("FFmpeg 帧/包缓冲分配失败");
            }
        }

        /// <summary>
        /// 喂一个访问单元并取出它解出的最后一帧。
        /// 没有新画面(需要更多数据)返回 null —— 这不是错误。
        /// </summary>
        public byte[]? Feed(byte[] data, int outW, int outH)
        {
            if (_disposed || _ctx == IntPtr.Zero || data.Length == 0)
                return null;

            byte[]? last = null;
            var rc = SendPayload(data);
            if (rc == FfmpegApi.Again)
            {
                // 上一包还没取完:先取帧再重送。
                DrainFrames(outW, outH, ref last);
                rc = SendPayload(data);
            }

            if (rc < 0)
                return last;

            DrainFrames(outW, outH, ref last);
            return last;
        }

        /// <summary>喂空包冲刷解码器内部缓冲,把剩余帧全部取出来。</summary>
        public byte[]? Flush(int outW, int outH)
        {
            if (_disposed || _ctx == IntPtr.Zero)
                return null;

            byte[]? last = null;
            _api.SendPacket(_ctx, IntPtr.Zero);
            DrainFrames(outW, outH, ref last);
            return last;
        }

        private int SendPayload(byte[] data)
        {
            var rc = _api.NewPacket(_packet, data.Length);
            if (rc < 0)
                return rc;

            // AVPacket.data 在 x64 布局的偏移 24。
            var ptr = Marshal.ReadIntPtr(_packet, 24);
            if (ptr == IntPtr.Zero)
            {
                _api.PacketUnref(_packet);
                return -12; // ENOMEM
            }

            Marshal.Copy(data, 0, ptr, data.Length);
            rc = _api.SendPacket(_ctx, _packet);
            _api.PacketUnref(_packet);
            return rc;
        }

        private void DrainFrames(int outW, int outH, ref byte[]? last)
        {
            while (true)
            {
                var rc = _api.ReceiveFrame(_ctx, _frame);
                if (rc < 0)
                    break; // EAGAIN 或 EOF

                // AVFrame.width / height / format 在 x64 布局的偏移 104 / 108 / 116。
                var frameW = Marshal.ReadInt32(_frame, 104);
                var frameH = Marshal.ReadInt32(_frame, 108);
                var w = outW > 0 ? outW : frameW;
                var h = outH > 0 ? outH : frameH;
                var converted = ConvertFrame(_frame, frameW, frameH, w, h);
                if (converted is not null)
                {
                    last = converted;
                    FrameWidth = frameW;
                    FrameHeight = frameH;
                }

                _api.FrameUnref(_frame);
            }
        }

        /// <summary>
        /// 把一帧 FFmpeg 输出整理成紧凑 NV12 [Y outW×outH][UV 交错 outW×outH/2]。
        /// 支持 yuv420p / yuvj420p / nv12 / nv21;其余像素格式返回 null。
        ///
        /// 【逐行拷】linesize 可能大于可见宽度(解码器常按 16/32 对齐),
        /// 按可见宽逐行拷,多出来的边不读。
        /// 【不足补 0】outW/outH 大于可见尺寸时(一次性 AVC420 按对齐画幅输出),
        /// 新缓冲本身是 0,只填可见区域。
        /// </summary>
        private static unsafe byte[]? ConvertFrame(IntPtr frame, int frameW, int frameH, int outW, int outH)
        {
            if (frameW <= 0 || frameH <= 0)
                return null;

            outW &= ~1;
            outH &= ~1;
            if (outW <= 0 || outH <= 0)
                return null;

            var format = Marshal.ReadInt32(frame, 116);
            if (format is not (0 or 12 or 23 or 24))
                return null;

            var data0 = Marshal.ReadIntPtr(frame, 0);
            var data1 = Marshal.ReadIntPtr(frame, 8);
            var data2 = Marshal.ReadIntPtr(frame, 16);
            if (data0 == IntPtr.Zero)
                return null;

            var strideY = Math.Abs(Marshal.ReadInt32(frame, 64));
            var strideU = Math.Abs(Marshal.ReadInt32(frame, 68));
            var strideV = Math.Abs(Marshal.ReadInt32(frame, 72));
            if (strideY < frameW)
                return null;

            var dst = new byte[(long)outW * outH * 3 / 2 <= int.MaxValue
                ? outW * outH * 3 / 2
                : 0];
            if (dst.Length == 0)
                return null;

            var copyW = Math.Min(frameW, outW);
            var copyH = Math.Min(frameH, outH);

            fixed (byte* p = dst)
            {
                for (var y = 0; y < copyH; y++)
                {
                    var src = (byte*)data0 + (long)y * strideY;
                    var dstRow = p + (long)y * outW;
                    Buffer.MemoryCopy(src, dstRow, copyW, copyW);
                }

                var chromaW = copyW / 2;
                var chromaH = copyH / 2;
                if (chromaW <= 0 || chromaH <= 0)
                    return dst;

                var uvOffset = (long)outW * outH;
                switch (format)
                {
                    case 23: // NV12:UV 已是交错的一行
                    {
                        if (data1 == IntPtr.Zero || strideU < chromaW * 2)
                            return dst;
                        var rowBytes = chromaW * 2;
                        for (var y = 0; y < chromaH; y++)
                        {
                            var src = (byte*)data1 + (long)y * strideU;
                            var dstRow = p + uvOffset + (long)y * outW;
                            Buffer.MemoryCopy(src, dstRow, rowBytes, rowBytes);
                        }

                        break;
                    }
                    case 24: // NV21:VU 交错,交换成 UV
                    {
                        if (data1 == IntPtr.Zero || strideU < chromaW * 2)
                            return dst;
                        for (var y = 0; y < chromaH; y++)
                        {
                            var src = (byte*)data1 + (long)y * strideU;
                            var dstRow = p + uvOffset + (long)y * outW;
                            for (var x = 0; x < chromaW; x++)
                            {
                                dstRow[x * 2] = src[x * 2 + 1];
                                dstRow[x * 2 + 1] = src[x * 2];
                            }
                        }

                        break;
                    }
                    default: // 0 = yuv420p,12 = yuvj420p:U/V 两个独立平面
                    {
                        if (data1 == IntPtr.Zero || data2 == IntPtr.Zero
                            || strideU < chromaW || strideV < chromaW)
                            return dst;
                        for (var y = 0; y < chromaH; y++)
                        {
                            var u = (byte*)data1 + (long)y * strideU;
                            var v = (byte*)data2 + (long)y * strideV;
                            var dstRow = p + uvOffset + (long)y * outW;
                            for (var x = 0; x < chromaW; x++)
                            {
                                dstRow[x * 2] = u[x];
                                dstRow[x * 2 + 1] = v[x];
                            }
                        }

                        break;
                    }
                }
            }

            return dst;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            if (_packet != IntPtr.Zero)
            {
                _api.PacketFree(ref _packet);
                _packet = IntPtr.Zero;
            }

            if (_frame != IntPtr.Zero)
            {
                _api.FrameFree(ref _frame);
                _frame = IntPtr.Zero;
            }

            if (_ctx != IntPtr.Zero)
            {
                _api.FreeContext(ref _ctx);
                _ctx = IntPtr.Zero;
            }
        }
    }

    /// <summary>
    /// FFmpeg 导出函数的 P/Invoke 表:按「codec 与 util 同一主版本成对」尝试加载,
    /// 两边都拿得出全部所需导出才认为可用。
    /// </summary>
    internal sealed class FfmpegApi
    {
        public const int CodecIdH264 = 27;
        public const int Again = -11;

        private static readonly string[] AvCodecNames =
        {
            "libavcodec.so.62", "libavcodec.so.61", "libavcodec.so.60",
            "libavcodec.so.59", "libavcodec.so.58", "libavcodec.so",
        };

        private static readonly string[] AvUtilNames =
        {
            "libavutil.so.60", "libavutil.so.59", "libavutil.so.58",
            "libavutil.so.57", "libavutil.so.56", "libavutil.so",
        };

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr FindDecoderFn(int codecId);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr AllocContext3Fn(IntPtr codec);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int Open2Fn(IntPtr context, IntPtr codec, ref IntPtr options);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void FreeContextFn(ref IntPtr context);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int SendPacketFn(IntPtr context, IntPtr packet);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int ReceiveFrameFn(IntPtr context, IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr FrameAllocFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void FrameFreeFn(ref IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void FrameUnrefFn(IntPtr frame);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate IntPtr PacketAllocFn();

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void PacketFreeFn(ref IntPtr packet);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void PacketUnrefFn(IntPtr packet);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int NewPacketFn(IntPtr packet, int size);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int DictSetFn(
            ref IntPtr dict,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string key,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string value,
            int flags);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate void DictFreeFn(ref IntPtr dict);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        internal delegate int StrErrorFn(int error, byte[] buffer, UIntPtr size);

        public required FindDecoderFn FindDecoder { get; init; }
        public required AllocContext3Fn AllocContext3 { get; init; }
        public required Open2Fn Open2 { get; init; }
        public required FreeContextFn FreeContext { get; init; }
        public required SendPacketFn SendPacket { get; init; }
        public required ReceiveFrameFn ReceiveFrame { get; init; }
        public required FrameAllocFn FrameAlloc { get; init; }
        public required FrameFreeFn FrameFree { get; init; }
        public required FrameUnrefFn FrameUnref { get; init; }
        public required PacketAllocFn PacketAlloc { get; init; }
        public required PacketFreeFn PacketFree { get; init; }
        public required PacketUnrefFn PacketUnref { get; init; }
        public required NewPacketFn NewPacket { get; init; }
        public required DictSetFn DictSet { get; init; }
        public required DictFreeFn DictFree { get; init; }
        public required StrErrorFn StrError { get; init; }

        public string ErrorText(int code)
        {
            try
            {
                var buffer = new byte[256];
                if (StrError(code, buffer, (UIntPtr)buffer.Length) == 0)
                {
                    var length = Array.IndexOf(buffer, (byte)0);
                    if (length < 0)
                        length = buffer.Length;
                    if (length > 0)
                        return System.Text.Encoding.UTF8.GetString(buffer, 0, length);
                }
            }
            catch
            {
                // 错误码翻译失败不影响主流程。
            }

            return $"错误码 {code}";
        }

        public static FfmpegApi? TryLoad(out string error)
        {
            error = "";
            var lastError = "未找到 libavcodec / libavutil";

            for (var i = 0; i < AvCodecNames.Length; i++)
            {
                if (!NativeLibrary.TryLoad(AvCodecNames[i], out var codecHandle))
                    continue;

                if (!NativeLibrary.TryLoad(AvUtilNames[i], out var utilHandle))
                {
                    NativeLibrary.Free(codecHandle);
                    lastError = $"缺少与 {AvCodecNames[i]} 配套的 {AvUtilNames[i]}";
                    continue;
                }

                var missing = new List<string>();
                T Export<T>(IntPtr handle, string name) where T : Delegate
                {
                    if (NativeLibrary.TryGetExport(handle, name, out var address))
                        return Marshal.GetDelegateForFunctionPointer<T>(address);

                    missing.Add(name);
                    return null!;
                }

                var api = new FfmpegApi
                {
                    FindDecoder = Export<FindDecoderFn>(codecHandle, "avcodec_find_decoder"),
                    AllocContext3 = Export<AllocContext3Fn>(codecHandle, "avcodec_alloc_context3"),
                    Open2 = Export<Open2Fn>(codecHandle, "avcodec_open2"),
                    FreeContext = Export<FreeContextFn>(codecHandle, "avcodec_free_context"),
                    SendPacket = Export<SendPacketFn>(codecHandle, "avcodec_send_packet"),
                    ReceiveFrame = Export<ReceiveFrameFn>(codecHandle, "avcodec_receive_frame"),
                    FrameAlloc = Export<FrameAllocFn>(utilHandle, "av_frame_alloc"),
                    FrameFree = Export<FrameFreeFn>(utilHandle, "av_frame_free"),
                    FrameUnref = Export<FrameUnrefFn>(utilHandle, "av_frame_unref"),
                    PacketAlloc = Export<PacketAllocFn>(utilHandle, "av_packet_alloc"),
                    PacketFree = Export<PacketFreeFn>(utilHandle, "av_packet_free"),
                    PacketUnref = Export<PacketUnrefFn>(utilHandle, "av_packet_unref"),
                    NewPacket = Export<NewPacketFn>(utilHandle, "av_new_packet"),
                    DictSet = Export<DictSetFn>(utilHandle, "av_dict_set"),
                    DictFree = Export<DictFreeFn>(utilHandle, "av_dict_free"),
                    StrError = Export<StrErrorFn>(utilHandle, "av_strerror"),
                };

                if (missing.Count == 0)
                    return api;

                lastError = $"{AvCodecNames[i]} 缺少导出:{string.Join(", ", missing)}";
                NativeLibrary.Free(utilHandle);
                NativeLibrary.Free(codecHandle);
            }

            error = lastError;
            return null;
        }
    }
}

/// <summary>
/// AVC444 的常驻解码会话:解码器跨块存活(P 帧要引用 DPB 里的参考帧)。
/// 输出紧凑 NV12,尺寸取 FFmpeg 报的裁剪后可见画幅,与 DecodedWidth/DecodedHeight 自洽。
/// </summary>
internal sealed class LinuxH264Session : IH264Session
{
    private readonly object _gate = new();
    private readonly LinuxH264Backend.DecoderCore _core;
    private byte[]? _last;
    private bool _hasNewFrame;
    private int _width;
    private int _height;
    private int _decodedWidth;
    private int _decodedHeight;
    private bool _disposed;

    public LinuxH264Session(LinuxH264Backend.FfmpegApi api)
    {
        _core = new LinuxH264Backend.DecoderCore(api);
    }

    public int Width
    {
        get
        {
            lock (_gate)
                return _width;
        }
    }

    public int Height
    {
        get
        {
            lock (_gate)
                return _height;
        }
    }

    public int DecodedWidth
    {
        get
        {
            lock (_gate)
                return _decodedWidth;
        }
    }

    public int DecodedHeight
    {
        get
        {
            lock (_gate)
                return _decodedHeight;
        }
    }

    public void SetSize(int width, int height)
    {
        lock (_gate)
        {
            var nextW = width > 0 ? (width + 15) & ~15 : 0;
            var nextH = height > 0 ? (height + 15) & ~15 : 0;
            // 尺寸变了,上一帧就不是这个画幅的画面了,不能当新帧交出去。
            if (nextW != _width || nextH != _height)
                _hasNewFrame = false;
            _width = nextW;
            _height = nextH;
        }
    }

    public void Push(ReadOnlySpan<byte> annexB)
    {
        if (annexB.Length == 0)
            return;

        lock (_gate)
        {
            if (_disposed)
                return;

            var data = annexB.ToArray();
            foreach (var au in LinuxH264Backend.SplitAccessUnitsByAud(data))
            {
                var frame = _core.Feed(au, 0, 0);
                if (frame is null || frame.Length == 0)
                    continue;

                _last = frame;
                _hasNewFrame = true;
                _decodedWidth = _core.FrameWidth;
                _decodedHeight = _core.FrameHeight;
            }
        }
    }

    public bool TryTakeFrame(out byte[] nv12)
    {
        lock (_gate)
        {
            if (_disposed || !_hasNewFrame || _last is null || _last.Length == 0)
            {
                nv12 = [];
                return false;
            }

            _hasNewFrame = false;
            nv12 = _last;
            return true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;

            _disposed = true;
            _last = null;
            _hasNewFrame = false;
            _core.Dispose();
        }
    }
}
