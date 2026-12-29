using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using TalosDesk.Platform;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>独立于 RDP 的常驻 FFmpeg 会话。软件编码只选择 libopenh264；不加载 libx264。</summary>
internal sealed class LinuxTalosVideo : ITalosVideoBackend
{
    private static readonly Lazy<TalosFfmpeg?> Loaded = new(TalosFfmpeg.Load);
    public ITalosVideoEncoder? TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note)
    {
        note = "FFmpeg/libopenh264 不可用";
        try
        {
            if (Loaded.Value is not { } api) return null;
            var codec = api.FindEncoder("libopenh264");
            if (codec == 0) return null;
            var encoder = new LinuxTalosEncoder(api, codec, width, height, framesPerSecond, bitrate);
            note = "libopenh264"; return encoder;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OverflowException)
        { note = ex.Message; return null; }
    }
    public ITalosVideoDecoder? TryCreateDecoder(int width, int height, out string note)
    {
        note = "FFmpeg H.264 解码不可用";
        try
        {
            if (Loaded.Value is not { } api) return null;
            var codec = api.FindDecoder(27);
            if (codec == 0) return null;
            var decoder = new LinuxTalosDecoder(api, codec, width, height);
            note = "FFmpeg H.264"; return decoder;
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or OverflowException)
        { note = ex.Message; return null; }
    }
}

/// <summary>只访问 FFmpeg 56–60 的 x64 公共结构前缀；不猜测 AVCodecContext 布局，配置全走 AVOptions。</summary>
internal sealed class TalosFfmpeg
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint FindName([MarshalAs(UnmanagedType.LPUTF8Str)] string name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint FindId(int id);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint Allocate(nint codec);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate nint New();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Free(ref nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate void Unref(nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Pair(nint context, nint value);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int WithInt(nint value, int number);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Open(nint context, nint codec, ref nint options);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate int Option(nint context, [MarshalAs(UnmanagedType.LPUTF8Str)] string name, [MarshalAs(UnmanagedType.LPUTF8Str)] string value, int flags);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] internal delegate uint Version();
    internal readonly FindName FindEncoder;
    internal readonly FindId FindDecoder;
    internal readonly Allocate AllocateContext;
    internal readonly Free FreeContext, FreeFrame, FreePacket;
    internal readonly New NewFrame, NewPacket;
    internal readonly Unref UnrefFrame, UnrefPacket;
    internal readonly Pair SendFrame, ReceivePacket, SendPacket, ReceiveFrame;
    internal readonly WithInt FrameBuffer, PacketBuffer;
    internal readonly Func<nint, int> Writable;
    internal readonly Open OpenCodec;
    internal readonly Option SetOption;
    internal readonly int PictureOffset;
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int WritableFn(nint frame);
    private TalosFfmpeg(nint codec, nint util, int utilMajor)
    {
        static T Get<T>(nint handle, string name) where T : Delegate => Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(handle, name));
        FindEncoder = Get<FindName>(codec, "avcodec_find_encoder_by_name"); FindDecoder = Get<FindId>(codec, "avcodec_find_decoder");
        AllocateContext = Get<Allocate>(codec, "avcodec_alloc_context3"); FreeContext = Get<Free>(codec, "avcodec_free_context");
        OpenCodec = Get<Open>(codec, "avcodec_open2"); SetOption = Get<Option>(util, "av_opt_set");
        NewFrame = Get<New>(util, "av_frame_alloc"); FreeFrame = Get<Free>(util, "av_frame_free"); UnrefFrame = Get<Unref>(util, "av_frame_unref");
        NewPacket = Get<New>(codec, "av_packet_alloc"); FreePacket = Get<Free>(codec, "av_packet_free"); UnrefPacket = Get<Unref>(codec, "av_packet_unref");
        SendFrame = Get<Pair>(codec, "avcodec_send_frame"); ReceivePacket = Get<Pair>(codec, "avcodec_receive_packet");
        SendPacket = Get<Pair>(codec, "avcodec_send_packet"); ReceiveFrame = Get<Pair>(codec, "avcodec_receive_frame");
        FrameBuffer = Get<WithInt>(util, "av_frame_get_buffer"); PacketBuffer = Get<WithInt>(codec, "av_new_packet");
        var writable = Get<WritableFn>(util, "av_frame_make_writable"); Writable = frame => writable(frame);
        PictureOffset = utilMajor >= 60 ? 120 : 124;
    }
    internal static TalosFfmpeg? Load()
    {
        if (!OperatingSystem.IsLinux() || !Environment.Is64BitProcess || !BitConverter.IsLittleEndian) return null;
        for (var major = 62; major >= 58; major--)
        {
            nint codec = 0, util = 0; var retained = false;
            try
            {
                if (!NativeLibrary.TryLoad($"libavcodec.so.{major}", out codec)
                    || !NativeLibrary.TryLoad($"libavutil.so.{major - 2}", out util)) continue;
                var codecVersion = Marshal.GetDelegateForFunctionPointer<Version>(NativeLibrary.GetExport(codec, "avcodec_version"))() >> 16;
                var utilVersion = Marshal.GetDelegateForFunctionPointer<Version>(NativeLibrary.GetExport(util, "avutil_version"))() >> 16;
                if (codecVersion != major || utilVersion != major - 2) continue;
                var api = new TalosFfmpeg(codec, util, (int)utilVersion); retained = true;
                return api; // 成功的动态库与静态函数表同寿命，进程退出前不卸载。
            }
            catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException or ArgumentException) { }
            finally
            {
                if (!retained) { if (util != 0) NativeLibrary.Free(util); if (codec != 0) NativeLibrary.Free(codec); }
            }
        }
        return null;
    }
    internal static void Check(int result, string stage)
    { if (result < 0) throw new InvalidOperationException($"FFmpeg {stage} 失败：{result}"); }
}

internal abstract class LinuxTalosSession : IDisposable
{
    protected readonly TalosFfmpeg Api;
    protected nint Context, Frame, Packet;
    protected readonly int Width, Height;
    private bool _disposed;
    protected LinuxTalosSession(TalosFfmpeg api, nint codec, int width, int height)
    {
        TalosFrames.ValidateSize(width, height);
        if (((width | height) & 1) != 0) throw new InvalidDataException("H.264 画幅必须为偶数");
        Api = api; Width = width; Height = height;
        Context = api.AllocateContext(codec); Frame = api.NewFrame(); Packet = api.NewPacket();
        if (Context == 0 || Frame == 0 || Packet == 0) { Dispose(); throw new InvalidOperationException("FFmpeg 会话分配失败"); }
    }
    protected void Set(string name, string value) => TalosFfmpeg.Check(Api.SetOption(Context, name, value, 1), name);
    protected void Open(nint codec)
    {
        nint options = 0; TalosFfmpeg.Check(Api.OpenCodec(Context, codec, ref options), "open");
    }
    protected void CheckAlive() => ObjectDisposedException.ThrowIf(_disposed, this);
    /// <summary>把交错 UV 行拆到 U/V 平面；SSE2 每轮 32 字节（16 对），尾列标量。</summary>
    protected static unsafe void SplitUv(byte* uv, byte* u, int uStride, byte* v, int vStride, int width, int rows)
    {
        var pairs = width / 2;
        var vector = Sse2.IsSupported ? pairs & ~15 : 0;
        var lowByte = Vector128.Create((ushort)0x00FF);
        for (var y = 0; y < rows; y++)
        {
            var source = uv + (long)y * width;
            var up = u + (long)y * uStride; var vp = v + (long)y * vStride;
            for (var x = 0; x < vector; x += 16)
            {
                var a = Vector128.Load(source + x * 2); var b = Vector128.Load(source + x * 2 + 16);
                var ua = Sse2.And(a.AsUInt16(), lowByte); var ub = Sse2.And(b.AsUInt16(), lowByte);
                Sse2.PackUnsignedSaturate(ua.AsInt16(), ub.AsInt16()).Store(up + x);
                var va = Sse2.ShiftRightLogical(a.AsUInt16(), 8); var vb = Sse2.ShiftRightLogical(b.AsUInt16(), 8);
                Sse2.PackUnsignedSaturate(va.AsInt16(), vb.AsInt16()).Store(vp + x);
            }
            for (var x = vector; x < pairs; x++) { up[x] = source[x * 2]; vp[x] = source[x * 2 + 1]; }
        }
    }
    /// <summary>把 U/V 两个平面交错成 NV12 的 UV 行；SSE2 每轮 16 对，尾列标量。</summary>
    protected static unsafe void InterleaveUv(byte* u, int uStride, byte* v, int vStride, byte* uv, int width, int rows)
    {
        var pairs = width / 2;
        var vector = Sse2.IsSupported ? pairs & ~15 : 0;
        for (var y = 0; y < rows; y++)
        {
            var up = u + (long)y * uStride; var vp = v + (long)y * vStride;
            var target = uv + (long)y * width;
            for (var x = 0; x < vector; x += 16)
            {
                var ua = Vector128.Load(up + x); var va = Vector128.Load(vp + x);
                Sse2.UnpackLow(ua, va).Store(target + x * 2);
                Sse2.UnpackHigh(ua, va).Store(target + x * 2 + 16);
            }
            for (var x = vector; x < pairs; x++) { target[x * 2] = up[x]; target[x * 2 + 1] = vp[x]; }
        }
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        if (Packet != 0) Api.FreePacket(ref Packet);
        if (Frame != 0) Api.FreeFrame(ref Frame);
        if (Context != 0) Api.FreeContext(ref Context);
    }
}

// 码率 b 只在 Open 前写入 AVOptions；libopenh264 未确认 Open 后改 b 能生效，故刻意不实现 ITalosDynamicBitrate，
// 由 TalosVideoSender 如实标记 Unsupported，而不是把设置值当作编码器已采纳。
internal sealed class LinuxTalosEncoder : LinuxTalosSession, ITalosVideoEncoder
{
    private readonly byte[] _nv12;
    private readonly int _fps;
    private long _count, _lastPts = -1;
    public LinuxTalosEncoder(TalosFfmpeg api, nint codec, int width, int height, int fps, int bitrate) : base(api, codec, width, height)
    {
        try
        {
            if (fps is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(fps));
            _fps = fps; _nv12 = new byte[width * height * 3 / 2];
            Set("video_size", $"{width}x{height}"); Set("pixel_format", "yuv420p"); Set("time_base", $"1/{fps}");
            Set("b", Math.Clamp(bitrate, 4000000, 240000000).ToString(System.Globalization.CultureInfo.InvariantCulture));
            Set("g", Math.Max(60, fps * 10).ToString(System.Globalization.CultureInfo.InvariantCulture)); Set("bf", "0"); Set("threads", "1");
            Set("color_range", "tv"); Set("colorspace", "bt709"); Set("color_primaries", "bt709"); Set("color_trc", "bt709");
            Open(codec);
            // libopenh264 默认不跳帧；不能用重复画面填补编码器未输出的访问单元。
            Marshal.WriteInt32(Frame, 104, width); Marshal.WriteInt32(Frame, 108, height); Marshal.WriteInt32(Frame, 116, 0);
            TalosFfmpeg.Check(api.FrameBuffer(Frame, 32), "frame buffer");
        }
        catch { Dispose(); throw; }
    }
    public unsafe TalosVideoPacket? Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame)
    {
        CheckAlive(); TalosYuv.ToNv12(bgra, _nv12, Width, Height);
        TalosFfmpeg.Check(Api.Writable(Frame), "writable");
        var yPlane = (byte*)Marshal.ReadIntPtr(Frame, 0); var uPlane = (byte*)Marshal.ReadIntPtr(Frame, 8); var vPlane = (byte*)Marshal.ReadIntPtr(Frame, 16);
        var yStride = Marshal.ReadInt32(Frame, 64); var uStride = Marshal.ReadInt32(Frame, 68); var vStride = Marshal.ReadInt32(Frame, 72);
        if (yPlane == null || uPlane == null || vPlane == null || yStride < Width || uStride < Width / 2 || vStride < Width / 2)
            throw new InvalidDataException("FFmpeg 输入平面非法");
        for (var y = 0; y < Height; y++) _nv12.AsSpan(y * Width, Width).CopyTo(new Span<byte>(yPlane + y * yStride, Width));
        fixed (byte* nv = _nv12) SplitUv(nv + Width * Height, uPlane, uStride, vPlane, vStride, Width, Height / 2);
        var pts = Math.Max(_lastPts + 1, checked(timestampMicroseconds * _fps / 1000000)); _lastPts = pts;
        Marshal.WriteInt64(Frame, 136, pts);
        Marshal.WriteInt32(Frame, Api.PictureOffset, requestKeyFrame || _count % (Math.Max(10, _fps) * 10L) == 0 ? 1 : 0);
        var sent = Api.SendFrame(Context, Frame);
        if (sent == -11)
        {
            // 输入队列满（反压）：先取出一个编码包暂存，再重送一次，不能把反压当编码器损坏。
            if (!TryDrain()) return _ready.Count > 0 ? _ready.Dequeue() : null;
            sent = Api.SendFrame(Context, Frame);
            if (sent == -11) return _ready.Count > 0 ? _ready.Dequeue() : null;
        }
        TalosFfmpeg.Check(sent, "send frame");
        var result = Api.ReceivePacket(Context, Packet);
        if (result == -11) return _ready.Count > 0 ? _ready.Dequeue() : null;
        TalosFfmpeg.Check(result, "receive packet");
        TalosVideoPacket current;
        try { current = ReadPacket(); }
        finally { Api.UnrefPacket(Packet); }
        // 有先前暂存的包时严格按编码器产出顺序出队。
        if (_ready.Count > 0) { _ready.Enqueue(current); return _ready.Dequeue(); }
        return current;
    }
    private readonly Queue<TalosVideoPacket> _ready = new();
    private bool TryDrain()
    {
        var result = Api.ReceivePacket(Context, Packet);
        if (result == -11 || result == -541478725) return false; // EAGAIN 或 EOF
        TalosFfmpeg.Check(result, "receive packet");
        try { _ready.Enqueue(ReadPacket()); return true; }
        finally { Api.UnrefPacket(Packet); }
    }
    private TalosVideoPacket ReadPacket()
    {
        var length = Marshal.ReadInt32(Packet, 32); var data = Marshal.ReadIntPtr(Packet, 24);
        if (length < 1 || length > TalosWire.MaxPayload - TalosVideoFrame.HeaderLength || data == 0) throw new InvalidDataException("FFmpeg 编码包长度非法");
        var bytes = new byte[length]; Marshal.Copy(data, bytes, 0, length); _count++;
        return new(bytes, (Marshal.ReadInt32(Packet, 40) & 1) != 0);
    }
}

internal sealed class LinuxTalosDecoder : LinuxTalosSession, ITalosVideoDecoder
{
    private readonly byte[] _nv12, _bgra;
    public LinuxTalosDecoder(TalosFfmpeg api, nint codec, int width, int height) : base(api, codec, width, height)
    {
        try
        {
            _nv12 = new byte[width * height * 3 / 2]; _bgra = new byte[width * height * 4];
            Set("threads", "1"); Set("flags", "+low_delay"); Set("max_pixels", (width * height).ToString(System.Globalization.CultureInfo.InvariantCulture)); Open(codec);
        }
        catch { Dispose(); throw; }
    }
    public unsafe byte[]? Decode(ReadOnlySpan<byte> annexB, long timestampMicroseconds)
    {
        CheckAlive();
        if (annexB.Length < 1 || annexB.Length > TalosWire.MaxPayload) throw new InvalidDataException("FFmpeg 输入包长度非法");
        Api.UnrefPacket(Packet); TalosFfmpeg.Check(Api.PacketBuffer(Packet, annexB.Length), "packet buffer");
        try
        {
            var data = Marshal.ReadIntPtr(Packet, 24); annexB.CopyTo(new Span<byte>((void*)data, annexB.Length));
            Marshal.WriteInt64(Packet, 8, timestampMicroseconds); Marshal.WriteInt64(Packet, 16, timestampMicroseconds);
            var sent = Api.SendPacket(Context, Packet);
            // 解码器输入满（-11 EAGAIN）表示需要先取输出帧，走下方 ReceiveFrame 正常排水，不视为损坏。
            if (sent != -11) TalosFfmpeg.Check(sent, "send packet");
        }
        finally { Api.UnrefPacket(Packet); }
        var result = Api.ReceiveFrame(Context, Frame);
        if (result == -11) return null;
        TalosFfmpeg.Check(result, "receive frame");
        try
        {
            if (Marshal.ReadInt32(Frame, 104) != Width || Marshal.ReadInt32(Frame, 108) != Height) throw new InvalidDataException("FFmpeg 解码画幅不符");
            var format = Marshal.ReadInt32(Frame, 116);
            if (format is not (0 or 23)) throw new InvalidDataException("FFmpeg 解码像素格式不符");
            var yPlane = (byte*)Marshal.ReadIntPtr(Frame, 0); var uPlane = (byte*)Marshal.ReadIntPtr(Frame, 8); var vPlane = (byte*)Marshal.ReadIntPtr(Frame, 16);
            var yStride = Marshal.ReadInt32(Frame, 64); var uStride = Marshal.ReadInt32(Frame, 68); var vStride = Marshal.ReadInt32(Frame, 72);
            if (yPlane == null || uPlane == null || yStride < Width || uStride < (format == 23 ? Width : Width / 2)
                || format == 0 && (vPlane == null || vStride < Width / 2)) throw new InvalidDataException("FFmpeg 解码平面非法");
            for (var y = 0; y < Height; y++) new ReadOnlySpan<byte>(yPlane + y * yStride, Width).CopyTo(_nv12.AsSpan(y * Width));
            fixed (byte* nv = _nv12)
                if (format == 23) for (var y = 0; y < Height / 2; y++) new ReadOnlySpan<byte>(uPlane + y * uStride, Width).CopyTo(new Span<byte>(nv + Width * Height + y * Width, Width));
                else InterleaveUv(uPlane, uStride, vPlane, vStride, nv + Width * Height, Width, Height / 2);
            TalosYuv.ToBgra(_nv12, _bgra, Width, Height); return _bgra;
        }
        finally { Api.UnrefFrame(Frame); }
    }
}
