using System.Diagnostics;
using System.Runtime.InteropServices;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using Windows.Win32;
using Windows.Win32.Media.MediaFoundation;

namespace TalosDesk.PlatformSupport;

internal sealed class WindowsTalosVideo : ITalosVideoBackend
{
    /// <summary>解码器属性里的低延迟开关(CODECAPI_AVLowLatencyMode,VT_UI4)。</summary>
    private static readonly Guid CodecApiAvLowLatencyMode = new("9C27891A-ED7A-40E1-88E8-B22727A024EE");

    // TalosLink 独立初始化与持有 MF 会话,不复用 RDP 的 MediaFoundationH264 工厂、引用计数或静态状态;
    // MF 是进程级运行时,进程存活期间不调用 MFShutdown,避免卸载影响其它协议。
    private static readonly Lazy<bool> Started = new(() =>
    {
        if (!NativeLibrary.TryLoad("mfplat.dll", out var handle)) return false;
        try { if (!NativeLibrary.TryGetExport(handle, "MFStartup", out _)) return false; }
        finally { NativeLibrary.Free(handle); }
        return PInvoke.MFStartup(0x20070, 1).Succeeded;
    });
    public ITalosVideoEncoder? TryCreateEncoder(int width, int height, int framesPerSecond, int bitrate, out string note)
    {
        note = "";
        try
        {
            if (!Started.Value) { note = "Media Foundation 不可用"; return null; }
            return MfTalosEncoder.TryCreate(width, height, framesPerSecond, bitrate, out note);
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException or ArgumentException)
        { note = ex.Message; return null; }
    }
    public ITalosVideoDecoder? TryCreateDecoder(int width, int height, out string note)
    {
        note = "";
        try
        {
            if (!Started.Value) { note = "Media Foundation 不可用"; return null; }
            var transform = CreateDecoderTransform(out note);
            if (transform is null) return null;
            try { return new MfTalosDecoder(transform, width, height); }
            catch (Exception ex) when (ex is COMException or InvalidOperationException or InvalidDataException)
            { Marshal.ReleaseComObject(transform); note = ex.Message; return null; }
        }
        catch (Exception ex) when (ex is COMException or InvalidOperationException or DllNotFoundException or ArgumentException)
        { note = ex.Message; return null; }
    }

    private static unsafe IMFTransform? CreateDecoderTransform(out string note)
    {
        note = "";
        var inputType = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_H264 };
        var lastNote = "";
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var flags = attempt == 0
                ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER
                : MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER;
            var hr = PInvoke.MFTEnumEx(PInvoke.MFT_CATEGORY_VIDEO_DECODER, flags, inputType, null, out var activates, out var count);
            if (hr.Failed || count == 0 || activates == null) continue;
            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IMFTransform? transform = null;
                    try
                    {
                        var raw = activates[i]->ActivateObject(typeof(IMFTransform).GUID);
                        if (raw == null) continue;
                        try { transform = (IMFTransform)Marshal.GetObjectForIUnknown((nint)raw); }
                        finally { Marshal.Release((nint)raw); }
                        if (PrepareDecoder(transform)) return transform;
                        lastNote = "H.264 解码器类型配置失败";
                    }
                    catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException)
                    { lastNote = ex.Message; }
                    // 仅释放未选中的候选:返回给调用方的 RCW 不能 ReleaseComObject,否则句柄分离。
                    if (transform is not null) { Marshal.ReleaseComObject(transform); transform = null; }
                }
            }
            finally { for (uint i = 0; i < count; i++) activates[i]->Release(); Marshal.FreeCoTaskMem((nint)activates); }
        }
        note = lastNote.Length > 0 ? lastNote : "没有可用的低延迟 H.264 解码 MFT";
        return null;
    }

    private static bool PrepareDecoder(IMFTransform transform)
    {
        try
        {
            transform.GetAttributes(out var attrs);
            try
            {
                try { attrs.GetUINT32(PInvoke.MF_TRANSFORM_ASYNC, out var async); if (async != 0) attrs.SetUINT32(PInvoke.MF_TRANSFORM_ASYNC_UNLOCK, 1); } catch (COMException) { }
                attrs.SetUINT32(PInvoke.MF_LOW_LATENCY, 1);
                try { attrs.SetUINT32(CodecApiAvLowLatencyMode, 1); } catch (COMException) { }
            }
            finally { Marshal.ReleaseComObject(attrs); }
            PInvoke.MFCreateMediaType(out var input).ThrowOnFailure();
            try
            {
                input.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video);
                input.SetGUID(PInvoke.MF_MT_SUBTYPE, PInvoke.MFVideoFormat_H264);
                transform.SetInputType(0, input, 0);
            }
            finally { Marshal.ReleaseComObject(input); }
            return TrySetOutputType(transform, out _);
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return false; }
    }

    /// <summary>优先选择 NV12(解码端按 NV12 平面拆色度),其次退回 MFT 首个可设输出类型;流变化时同样走这里。</summary>
    internal static bool TrySetOutputType(IMFTransform transform, out string note)
    {
        note = "";
        for (var pass = 0; pass < 2; pass++)
        {
            for (uint i = 0; i < 32; i++)
            {
                IMFMediaType? type = null;
                try { transform.GetOutputAvailableType(0, i, out type); }
                catch (COMException) { break; }
                if (type is null) break;
                try
                {
                    type.GetGUID(PInvoke.MF_MT_SUBTYPE, out var subtype);
                    if (pass == 0 && subtype != PInvoke.MFVideoFormat_NV12) continue;
                    transform.SetOutputType(0, type, 0);
                    return true;
                }
                catch (COMException) { }
                finally { Marshal.ReleaseComObject(type); }
            }
        }
        note = "解码器没有可用的输出类型";
        return false;
    }

    /// <summary>TalosLink 自有 Annex B NAL 切分(返回片段含起始码,供参数集拼接);不引用 RDP 的 H264Bitstream。</summary>
    private static List<(int Type, byte[] Data)> SplitNals(byte[] data)
    {
        var starts = new List<(int Offset, int Header)>();
        for (var i = 0; i + 3 <= data.Length; i++)
        {
            if (data[i] != 0 || data[i + 1] != 0) continue;
            if (data[i + 2] == 1) { starts.Add((i, 3)); i += 2; }
            else if (i + 4 <= data.Length && data[i + 2] == 0 && data[i + 3] == 1) { starts.Add((i, 4)); i += 3; }
        }
        var result = new List<(int Type, byte[] Data)>(starts.Count);
        for (var k = 0; k < starts.Count; k++)
        {
            var (offset, header) = starts[k];
            var end = k + 1 < starts.Count ? starts[k + 1].Offset : data.Length;
            if (end <= offset) continue;
            var slice = data[offset..end];
            result.Add((slice.Length > header ? slice[header] & 0x1F : 0, slice));
        }
        return result;
    }

    // 供 MfTalosEncoder 提取参数集与关键帧标识,统一走 SplitNals。
    internal static List<(int Type, byte[] Data)> SplitAnnexBNals(byte[] data) => SplitNals(data);

    internal static bool MediaFoundationAvailable => Started.Value;
}

/// <summary>单访问单元低延迟 MFT。输入在对应输出完成后才复用，不逐帧 drain 或重建 transform。</summary>
internal sealed class MfTalosSession : IDisposable
{
    internal IMFTransform Transform { get; }
    private IMFSample? _input, _output;
    private IMFMediaBuffer? _inputBuffer, _outputBuffer;
    private readonly int _inputCapacity;
    private readonly bool _providesSamples, _async;
    private IMFMediaEventGenerator? _events;
    private readonly MFT_OUTPUT_DATA_BUFFER[] _outputs = new MFT_OUTPUT_DATA_BUFFER[1];
    private bool _needInput, _haveOutput;
    private bool _disposed;
    /// <summary>把等待输出时的 1ms 轮询落到真正的 1ms：默认 15.6ms 时钟粒度会让每帧白等十几毫秒。</summary>
    static MfTalosSession()
    {
        try { TimeBeginPeriod(1); } catch (DllNotFoundException) { }
    }
    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")] private static extern uint TimeBeginPeriod(uint milliseconds);
    public unsafe MfTalosSession(IMFTransform transform, int inputCapacity, int outputCapacity)
    {
        Transform = transform; _inputCapacity = inputCapacity;
        try
        {
            transform.GetAttributes(out var attrs);
            try
            {
                try { attrs.GetUINT32(PInvoke.MF_TRANSFORM_ASYNC, out var value); _async = value != 0; } catch (COMException) { }
                if (_async) attrs.SetUINT32(PInvoke.MF_TRANSFORM_ASYNC_UNLOCK, 1);
                attrs.SetUINT32(PInvoke.MF_LOW_LATENCY, 1);
            }
            finally { Marshal.ReleaseComObject(attrs); }
            if (_async) _events = (IMFMediaEventGenerator)transform;
            var info = new MFT_OUTPUT_STREAM_INFO(); transform.GetOutputStreamInfo(0, &info);
            _providesSamples = ((uint)info.dwFlags & 0x100) != 0;
            PInvoke.MFCreateSample(out _input).ThrowOnFailure();
            PInvoke.MFCreateMemoryBuffer((uint)inputCapacity, out _inputBuffer).ThrowOnFailure();
            _input.AddBuffer(_inputBuffer);
            if (!_providesSamples)
            {
                PInvoke.MFCreateSample(out _output).ThrowOnFailure();
                PInvoke.MFCreateMemoryBuffer((uint)Math.Max(outputCapacity, info.cbSize), out _outputBuffer).ThrowOnFailure();
                _output.AddBuffer(_outputBuffer);
            }
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
            transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
        }
        catch { ReleaseBuffers(); throw; }
    }
    private void PollEvents()
    {
        if (!_async) return;
        for (var i = 0; i < 16; i++)
        {
            IMFMediaEvent ev;
            try { _events!.GetEvent((MEDIA_EVENT_GENERATOR_GET_EVENT_FLAGS)1, out ev); }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xc00d3e80)) { return; }
            try
            {
                ev.GetType(out var type);
                if (type == 601) _needInput = true;
                else if (type == 602) _haveOutput = true;
                ev.GetStatus(out var status); status.ThrowOnFailure();
            }
            finally { Marshal.ReleaseComObject(ev); }
        }
    }
    public unsafe void Push(ReadOnlySpan<byte> data, long microseconds, int fps)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (data.Length < 1 || data.Length > _inputCapacity) throw new InvalidDataException("MFT 输入长度非法");
        WaitForInput();
        _inputBuffer!.Lock(out var pointer, out var capacity, out _);
        try
        {
            if (pointer == null || capacity < data.Length) throw new InvalidOperationException("MFT 输入缓冲不足");
            data.CopyTo(new Span<byte>(pointer, data.Length));
        }
        finally { _inputBuffer!.Unlock(); }
        SubmitInput(data.Length, microseconds, fps);
    }
    /// <summary>直接写入 MFT 持久输入缓冲，省去每帧紧凑 NV12 的中转复制；仍是 CPU 转换，不是 GPU 零拷贝。</summary>
    public unsafe void PushBgra(ReadOnlySpan<byte> bgra, int width, int height, long microseconds, int fps)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        TalosFrames.ValidateSize(width, height);
        var length = checked(width * height * 3 / 2);
        if (((width | height) & 1) != 0 || bgra.Length != checked(width * height * 4) || length > _inputCapacity)
            throw new InvalidDataException("MFT BGRA 输入长度非法");
        WaitForInput();
        _inputBuffer!.Lock(out var pointer, out var capacity, out _);
        try
        {
            if (pointer == null || capacity < length) throw new InvalidOperationException("MFT 输入缓冲不足");
            TalosYuv.ToNv12(bgra, new Span<byte>(pointer, length), width, height);
        }
        finally { _inputBuffer!.Unlock(); }
        SubmitInput(length, microseconds, fps);
    }
    private void WaitForInput()
    {
        var start = Stopwatch.GetTimestamp();
        if (_async)
            while (!_needInput)
            { PollEvents(); if (Stopwatch.GetElapsedTime(start).TotalMilliseconds > 200) throw new InvalidOperationException("MFT 等待输入超时"); if (!_needInput) Thread.Sleep(1); }
    }
    private void SubmitInput(int length, long microseconds, int fps)
    {
        _inputBuffer!.SetCurrentLength((uint)length);
        _input!.SetSampleTime(checked(microseconds * 10)); _input.SetSampleDuration(10000000L / fps);
        Transform.ProcessInput(0, _input, 0); _needInput = false;
    }
    public unsafe bool TryTake(Span<byte> destination, out int length)
    {
        length = 0; PollEvents();
        if (_async && !_haveOutput) return false;
        _outputBuffer?.SetCurrentLength(0);
        _outputs[0] = new MFT_OUTPUT_DATA_BUFFER { dwStreamID = 0, pSample = _output! };
        // 无论 ProcessOutput 成功还是抛流变化/需更多输入,本次事件额度都已消费,不能残留 _haveOutput。
        _haveOutput = false;
        try
        {
            Transform.ProcessOutput(0, 1, _outputs, out _);
            var sample = _outputs[0].pSample;
            if (sample is null) return false;
            sample.ConvertToContiguousBuffer(out var buffer);
            try
            {
                buffer.Lock(out var pointer, out _, out var current);
                try
                {
                    if (current > destination.Length || pointer == null) throw new InvalidDataException("MFT 输出长度非法");
                    length = (int)current; new ReadOnlySpan<byte>(pointer, length).CopyTo(destination);
                }
                finally { buffer.Unlock(); }
            }
            finally { Marshal.ReleaseComObject(buffer); }
            return length > 0;
        }
        catch (COMException ex) when (ex.HResult == unchecked((int)0xc00d6d72)) { return false; }
        finally
        {
            if (_outputs[0].pEvents is not null) Marshal.ReleaseComObject(_outputs[0].pEvents);
            if (_providesSamples && _outputs[0].pSample is not null) Marshal.ReleaseComObject(_outputs[0].pSample);
            _outputs[0] = default;
        }
    }
    private void ReleaseBuffers()
    {
        foreach (var value in new object?[] { _input, _output, _inputBuffer, _outputBuffer }) if (value is not null) Marshal.ReleaseComObject(value);
        _input = _output = null; _inputBuffer = _outputBuffer = null;
    }
    public void Dispose()
    {
        if (_disposed) return; _disposed = true;
        try { Transform.ProcessMessage(MFT_MESSAGE_TYPE.MFT_MESSAGE_COMMAND_FLUSH, 0); } catch (COMException) { }
        ReleaseBuffers(); Marshal.ReleaseComObject(Transform); _events = null;
    }
}

internal sealed class MfTalosEncoder : ITalosVideoEncoder, ITalosDynamicBitrate
{
    private readonly MfTalosSession _session;
    private readonly int _width, _height, _fps;
    private readonly byte[] _output = new byte[TalosWire.MaxPayload];
    private long _frames;
    private byte[] _parameters = [];
    private MfTalosEncoder(IMFTransform transform, int width, int height, int fps)
    { _width = width; _height = height; _fps = fps; _session = new(transform, checked(width * height * 3 / 2), TalosWire.MaxPayload); }
    public static unsafe MfTalosEncoder? TryCreate(int width, int height, int fps, int bitrate, out string note)
    {
        TalosFrames.ValidateSize(width, height); note = "";
        if (((width | height) & 1) != 0 || fps is < 1 or > 120 || !WindowsTalosVideo.MediaFoundationAvailable) return null;
        var output = new MFT_REGISTER_TYPE_INFO { guidMajorType = PInvoke.MFMediaType_Video, guidSubtype = PInvoke.MFVideoFormat_H264 };
        for (var hardware = 1; hardware >= 0; hardware--)
        {
            var flags = MFT_ENUM_FLAG.MFT_ENUM_FLAG_SORTANDFILTER | (hardware == 1 ? MFT_ENUM_FLAG.MFT_ENUM_FLAG_HARDWARE : MFT_ENUM_FLAG.MFT_ENUM_FLAG_SYNCMFT);
            var hr = PInvoke.MFTEnumEx(PInvoke.MFT_CATEGORY_VIDEO_ENCODER, flags, null, output, out var activates, out var count);
            if (hr.Failed || activates == null) continue;
            try
            {
                for (uint i = 0; i < count; i++)
                {
                    IMFTransform? transform = null;
                    try
                    {
                        var activateName = FriendlyName(activates[i]);
                        var raw = activates[i]->ActivateObject(typeof(IMFTransform).GUID);
                        if (raw == null) continue;
                        try { transform = (IMFTransform)Marshal.GetObjectForIUnknown((nint)raw); } finally { Marshal.Release((nint)raw); }
                        Configure(transform, width, height, fps, bitrate);
                        var result = new MfTalosEncoder(transform, width, height, fps);
                        try { result.Verify(); } catch { result.Dispose(); transform = null; throw; }
                        transform = null;
                        var label = hardware == 1 ? "Media Foundation 硬件 MFT" : "Media Foundation 系统软件 MFT";
                        if (activateName.Length == 0) activateName = FriendlyName(result._session.Transform);
                        note = activateName.Length > 0 ? $"{label} · {activateName}" : label;
                        return result;
                    }
                    catch (Exception ex) when (ex is COMException or InvalidCastException or InvalidOperationException or ArgumentException) { note = ex.Message; }
                    finally { if (transform is not null) Marshal.ReleaseComObject(transform); }
                }
            }
            finally { for (uint i = 0; i < count; i++) activates[i]->Release(); Marshal.FreeCoTaskMem((nint)activates); }
        }
        if (note.Length == 0) note = "没有可用的低延迟 H.264 MFT";
        return null;
    }
    private static unsafe string FriendlyName(IMFTransform transform)
    {
        try { transform.GetAttributes(out var attrs); try { return FriendlyName(attrs); } finally { Marshal.ReleaseComObject(attrs); } }
        catch (COMException) { return ""; }
    }
    private static unsafe string FriendlyName(IMFActivate_unmanaged* activate)
    {
        try
        {
            var attrs = (IMFAttributes)Marshal.GetObjectForIUnknown((nint)activate);
            try { return FriendlyName(attrs); } finally { Marshal.ReleaseComObject(attrs); }
        }
        catch (Exception ex) when (ex is COMException or InvalidCastException) { return ""; }
    }
    private static unsafe string FriendlyName(IMFAttributes attrs)
    {
        var key = new Guid("314FFBAE-5B41-4C95-9C75-6E9A5F7A2B28");
        var buffer = stackalloc char[128];
        attrs.GetString(&key, buffer, 128, null);
        return new string(buffer).TrimEnd('\0');
    }
    private static void Configure(IMFTransform transform, int width, int height, int fps, int bitrate)
    {
        transform.GetAttributes(out var attrs);
        try
        {
            try { attrs.GetUINT32(PInvoke.MF_TRANSFORM_ASYNC, out var async); if (async != 0) attrs.SetUINT32(PInvoke.MF_TRANSFORM_ASYNC_UNLOCK, 1); } catch (COMException) { }
            attrs.SetUINT32(PInvoke.MF_LOW_LATENCY, 1);
        }
        finally { Marshal.ReleaseComObject(attrs); }
        var codec = (ICodecAPI)transform;
        codec.SetValue(typeof(CODECAPI_AVLowLatencyMode).GUID, true);
        // baseline 本身禁止 B 帧；系统软件 MFT 不暴露此可选属性。
        try { codec.SetValue(typeof(CODECAPI_AVEncMPVDefaultBPictureCount).GUID, (uint)0); }
        catch (Exception ex) when (ex is COMException or ArgumentException) { }
        codec.SetValue(typeof(CODECAPI_AVEncMPVGOPSize).GUID, (uint)fps);
        PInvoke.MFCreateMediaType(out var output).ThrowOnFailure();
        PInvoke.MFCreateMediaType(out var input).ThrowOnFailure();
        try
        {
            SetType(output, PInvoke.MFVideoFormat_H264, width, height, fps);
            output.SetUINT32(PInvoke.MF_MT_AVG_BITRATE, (uint)Math.Clamp(bitrate, 8000000, 80000000));
            output.SetUINT32(PInvoke.MF_MT_MPEG2_PROFILE, 66); // baseline，无 B 帧。
            transform.SetOutputType(0, output, 0);
            SetType(input, PInvoke.MFVideoFormat_NV12, width, height, fps);
            transform.SetInputType(0, input, 0);
        }
        finally { Marshal.ReleaseComObject(input); Marshal.ReleaseComObject(output); }
    }
    private static void SetType(IMFMediaType type, Guid subtype, int width, int height, int fps)
    {
        type.SetGUID(PInvoke.MF_MT_MAJOR_TYPE, PInvoke.MFMediaType_Video); type.SetGUID(PInvoke.MF_MT_SUBTYPE, subtype);
        type.SetUINT64(PInvoke.MF_MT_FRAME_SIZE, ((ulong)width << 32) | (uint)height);
        type.SetUINT64(PInvoke.MF_MT_FRAME_RATE, ((ulong)fps << 32) | 1);
        type.SetUINT64(PInvoke.MF_MT_PIXEL_ASPECT_RATIO, 1UL << 32 | 1);
        type.SetUINT32(PInvoke.MF_MT_INTERLACE_MODE, 2);
        type.SetUINT32(PInvoke.MF_MT_YUV_MATRIX, 1); type.SetUINT32(PInvoke.MF_MT_VIDEO_NOMINAL_RANGE, 2);
    }
    // 立即试编码一帧静态画面，确认这个 MFT 真能出访问单元；虚机上的硬件 MFT 往往要第一帧才报流变化，
    // 不试的话连接探测时它看着可用，第一帧编码失败就得整段回退无损。
    private void Verify()
    {
        var nv12 = new byte[_width * _height * 3 / 2];
        Array.Fill(nv12, (byte)16, 0, _width * _height);
        Array.Fill(nv12, (byte)128, _width * _height, nv12.Length - _width * _height);
        _session.Push(nv12, 0, _fps);
        var started = Stopwatch.GetTimestamp(); int length;
        while (true)
        {
            try { if (_session.TryTake(_output, out length)) break; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xc00d6d61))
            { if (!WindowsTalosVideo.TrySetOutputType(_session.Transform, out var typeNote)) throw new InvalidOperationException(typeNote); }
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 200) throw new InvalidOperationException("H.264 编码器试编码超时");
            Thread.Sleep(1);
        }
        if (length < 1) throw new InvalidOperationException("H.264 编码器试编码无输出");
    }
    public TalosVideoPacket? Encode(ReadOnlySpan<byte> bgra, long timestampMicroseconds, bool requestKeyFrame)
    {
        if (requestKeyFrame || _frames % _fps == 0) ((ICodecAPI)_session.Transform).SetValue(typeof(CODECAPI_AVEncVideoForceKeyFrame).GUID, (uint)1);
        _session.PushBgra(bgra, _width, _height, timestampMicroseconds, _fps);
        var started = Stopwatch.GetTimestamp(); int length;
        while (true)
        {
            try { if (_session.TryTake(_output, out length)) break; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xc00d6d61))
            { if (!WindowsTalosVideo.TrySetOutputType(_session.Transform, out var typeNote)) throw new InvalidOperationException(typeNote); }
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 200) return null;
            Thread.Sleep(1);
        }
        _frames++;
        var bytes = AnnexB(_output.AsSpan(0, length));
        var nals = WindowsTalosVideo.SplitAnnexBNals(bytes);
        var parameters = nals.Where(n => n.Type is 7 or 8).SelectMany(n => n.Data).ToArray();
        if (parameters.Length > 0) _parameters = parameters;
        var key = nals.Any(n => n.Type == 5);
        if (key && !TalosVideoFrame.HasIdrAndParameters(bytes) && _parameters.Length > 0) bytes = [.. _parameters, .. bytes];
        return new(bytes, key);
    }
    public void SetTargetBitrate(int bitrate)
    {
        try { ((ICodecAPI)_session.Transform).SetValue(typeof(CODECAPI_AVEncCommonMeanBitRate).GUID, (uint)Math.Clamp(bitrate, 8000000, 80000000)); }
        catch (Exception ex) when (ex is COMException or ArgumentException) { } // 不支持动态码率的 MFT 保持建流码率，不重建编码器。
    }
    private static byte[] AnnexB(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 4 && data[0] == 0 && data[1] == 0 && (data[2] == 1 || data[2] == 0 && data[3] == 1)) return data.ToArray();
        using var stream = new MemoryStream(); var at = 0;
        while (at + 4 <= data.Length)
        {
            var length = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(data.Slice(at, 4)); at += 4;
            if (length < 1 || length > data.Length - at) throw new InvalidDataException("MFT H.264 NAL 长度非法");
            stream.Write([0, 0, 0, 1]); stream.Write(data.Slice(at, length)); at += length;
        }
        if (at != data.Length) throw new InvalidDataException("MFT H.264 输出不完整");
        return stream.ToArray();
    }
    public void Dispose() => _session.Dispose();
}

internal sealed class MfTalosDecoder : ITalosVideoDecoder
{
    private readonly MfTalosSession _session;
    private readonly int _width, _height;
    private readonly byte[] _raw, _nv12, _bgra;
    public MfTalosDecoder(IMFTransform transform, int width, int height)
    {
        TalosFrames.ValidateSize(width, height); _width = width; _height = height;
        _raw = new byte[width * height * 4]; _nv12 = new byte[width * height * 3 / 2]; _bgra = new byte[width * height * 4];
        _session = new(transform, TalosWire.MaxPayload, _raw.Length);
    }
    public byte[]? Decode(ReadOnlySpan<byte> annexB, long timestampMicroseconds)
    {
        _session.Push(annexB, timestampMicroseconds, 120);
        var started = Stopwatch.GetTimestamp(); int length;
        while (true)
        {
            try { if (_session.TryTake(_raw, out length)) break; }
            catch (COMException ex) when (ex.HResult == unchecked((int)0xc00d6d61))
            { if (!WindowsTalosVideo.TrySetOutputType(_session.Transform, out var note)) throw new InvalidOperationException(note); }
            if (Stopwatch.GetElapsedTime(started).TotalMilliseconds >= 200) return null;
            Thread.Sleep(1);
        }
        _session.Transform.GetOutputCurrentType(0, out var type);
        int stride, outWidth, outHeight;
        try
        {
            type.GetUINT64(PInvoke.MF_MT_FRAME_SIZE, out var size);
            outWidth = (int)(size >> 32); outHeight = (int)(size & 0xffffffff);
            // MFT 常输出按 16 宏块对齐的画幅(如 1920×1080 报 1920×1088):高度补齐不能判失败,裁左上可见区即可。
            if (outWidth < _width || outHeight < _height || (outHeight & 1) != 0)
                throw new InvalidDataException($"MFT 解码画幅不符（输出 {outWidth}×{outHeight}，期望至少 {_width}×{_height}）");
            try { type.GetUINT32(PInvoke.MF_MT_DEFAULT_STRIDE, out var value); stride = checked((int)value); } catch (COMException) { stride = outWidth; }
            if (stride <= 0) stride = outWidth;
        }
        finally { Marshal.ReleaseComObject(type); }
        if (stride < outWidth || (long)stride * outHeight * 3 / 2 > length) throw new InvalidDataException("MFT NV12 行跨度非法");
        // NV12 色度平面位于 stride*outHeight,必须按输出补齐高度寻址,否则会误读到亮度尾部。
        for (var y = 0; y < _height; y++) _raw.AsSpan(y * stride, _width).CopyTo(_nv12.AsSpan(y * _width));
        for (var y = 0; y < _height / 2; y++) _raw.AsSpan(stride * outHeight + y * stride, _width).CopyTo(_nv12.AsSpan(_width * _height + y * _width));
        TalosYuv.ToBgra(_nv12, _bgra, _width, _height); return _bgra;
    }
    public void Dispose() => _session.Dispose();
}
