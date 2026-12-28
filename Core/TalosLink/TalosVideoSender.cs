using System.Diagnostics;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

internal sealed class TalosMotion
{
    private int _moving;
    private long _lastChange, _lastSwitch = -1000000;
    public bool Video { get; private set; }
    public bool Observe(double coverage, long microseconds, bool available)
    {
        if (coverage > 0) _lastChange = microseconds;
        _moving = coverage >= 0.1 ? _moving + 1 : 0;
        if (microseconds - _lastSwitch < 1000000) return Video;
        if (!Video && available && _moving >= 3 || Video && microseconds - _lastChange >= 300000)
        { Video = !Video; _lastSwitch = microseconds; _moving = 0; }
        return Video;
    }
    public void Reset(long microseconds) { Video = false; _moving = 0; _lastSwitch = microseconds; }
}

/// <summary>切换只发生在编码之前。每次新流从完整 BGRA 或 IDR/SPS/PPS 开始。</summary>
internal sealed class TalosVideoSender(ITalosVideoBackend? backend, bool enabled, int fps,
    TalosQuality quality = TalosQuality.Auto) : IDisposable
{
    private TalosFrames _lossless = new();
    private readonly TalosMotion _motion = new();
    private ITalosVideoEncoder? _encoder;
    private byte[] _previous = [];
    private int _width, _height, _generation = 1;
    private long _sequence;
    private TalosCodec _codec = TalosCodec.Bgra;
    private const long CooldownMicroseconds = 30_000_000; // 冷却 30 秒后可自动重试 H.264，不再整场会话永久锁死。
    private long _retryAfter = long.MinValue;
    private int _softFailures, _encoderBitrate;
    private bool _keyPending;
    private readonly TalosQualityLimits _limits = TalosQualityLimits.For(quality);
    private int _bitrate = TalosQualityLimits.For(quality).InitialBitrate, _badBudget, _goodBudget;
    public int TargetBitrate => _bitrate;
    public TalosCodec Codec => _codec;
    public string EncoderBackend { get; private set; } = "无损";
    // 先调低帧率；最低帧率仍拥塞时才降低码率。余量持续三个窗口再提高质量。只原地调参，绝不重建编码器或递增代次。
    public void ObserveWindow(double milliseconds, bool congested, int rate)
    {
        var changedRate = fps != rate; fps = rate;
        var bad = !changedRate && (congested || milliseconds > 1000d / rate) && rate <= 30;
        var good = !changedRate && !congested && milliseconds < 700d / rate;
        _badBudget = bad ? _badBudget + 1 : 0; _goodBudget = good ? _goodBudget + 1 : 0;
        var next = _bitrate;
        if (_badBudget >= 2) next = Math.Max(8000000, _bitrate * 4 / 5);
        else if (_goodBudget >= 3) next = Math.Min(_limits.MaximumBitrate, _bitrate + 2000000);
        if (next != _bitrate) { _bitrate = next; _badBudget = _goodBudget = 0; }
    }
    public string FallbackReason { get; private set; } = "";
    public TalosVideoFrame? Encode(TalosCapture capture, long timestamp, bool force, bool fallback)
    {
        var resized = _width != capture.Width || _height != capture.Height;
        var coverage = Coverage(capture);
        var useVideo = _motion.Observe(coverage, timestamp, enabled && timestamp >= _retryAfter && ((capture.Width | capture.Height) & 1) == 0);
        if (fallback)
        {
            // 只给当前 H.264 或新一轮失败计一次冷却；回退 Bgra 后迟到的旧世代 stage 4 不重复延长冷却。
            if (_codec == TalosCodec.H264 || timestamp >= _retryAfter) { _retryAfter = timestamp + CooldownMicroseconds; _softFailures = 0; }
            _motion.Reset(timestamp); useVideo = false; FallbackReason = "远端解码失败";
        }
        if (resized || fallback) force = true;
        if (useVideo && (resized || _encoder is null))
        {
            _encoder?.Dispose();
            var note = "编码器不可用";
            _encoder = null;
            try { _encoder = backend?.TryCreateEncoder(capture.Width, capture.Height, fps, _bitrate, out note); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Runtime.InteropServices.COMException)
            { note = ex.Message; _encoder = null; }
            if (_encoder is null)
            {
                useVideo = false; _retryAfter = timestamp + CooldownMicroseconds; FallbackReason = note; _motion.Reset(timestamp);
            }
            else { EncoderBackend = note; _encoderBitrate = _bitrate; }
        }
        var next = useVideo ? TalosCodec.H264 : TalosCodec.Bgra;
        // generation 只在 Bgra↔H264 切换或分辨率变化时递增；码率/帧率微调保持原世代。
        var switched = next != _codec || resized && _sequence > 0;
        if (switched)
        {
            _generation++; force = true; _codec = next; _lossless = new(); _keyPending = false;
            if (!useVideo) { _encoder?.Dispose(); _encoder = null; }
        }
        byte[]? payload; var key = force || _sequence == 0 || _keyPending;
        if (_codec == TalosCodec.H264)
        {
            if (_encoder is ITalosDynamicBitrate dynamic && _encoderBitrate != _bitrate)
            {
                dynamic.SetTargetBitrate(_bitrate); _encoderBitrate = _bitrate;
            }
            if (coverage == 0 && !key) return null;
            TalosVideoPacket? packet = null; Exception? error = null;
            var start = Stopwatch.GetTimestamp();
            try { packet = _encoder!.Encode(capture.Bgra, timestamp, key); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or InvalidDataException or System.Runtime.InteropServices.COMException)
            { error = ex; }
            // 200ms 超时/暂未输出是单帧软瞬态，先跳过本帧并要求下一帧发 IDR；连续 3 次才判定编码器异常并冷却回退。
            if (error is null && (packet is null || Stopwatch.GetElapsedTime(start).TotalMilliseconds > 200))
            {
                if (++_softFailures < 3) { _keyPending = true; return null; }
                error = new InvalidOperationException("H.264 编码连续未及时输出完整访问单元");
            }
            if (error is null && key && (!packet!.KeyFrame || !TalosVideoFrame.HasIdrAndParameters(packet.AnnexB)))
                error = new InvalidOperationException("H.264 关键帧缺少 IDR/SPS/PPS");
            if (error is not null)
            {
                FallbackReason = error.Message; _retryAfter = timestamp + CooldownMicroseconds; _softFailures = 0; _motion.Reset(timestamp);
                _encoder?.Dispose(); _encoder = null;
                // 尚未发送的新世代可以直接改为完整无损；不能制造空的中间世代。
                if (!switched) _generation++;
                _codec = TalosCodec.Bgra; _lossless = new(); key = true;
                payload = _lossless.Encode(capture, true);
            }
            else { payload = packet!.AnnexB; key = packet.KeyFrame; _softFailures = 0; _keyPending = false; }
        }
        else payload = _lossless.Encode(capture, key);
        if (payload is null) return null;
        return new(_codec, _generation, ++_sequence, timestamp, capture.Width, capture.Height, key, payload);
    }
    private double Coverage(TalosCapture capture)
    {
        var pixels = capture.Bgra;
        if (_width != capture.Width || _height != capture.Height)
        { _previous = new byte[pixels.Length]; _width = capture.Width; _height = capture.Height; pixels.CopyTo(_previous, 0); return 1; }
        long dirty = 0;
        for (var y = 0; y < _height; y += 64)
            for (var x = 0; x < _width; x += 64)
            {
                var w = Math.Min(64, _width - x); var h = Math.Min(64, _height - y); var changed = false;
                for (var row = 0; row < h && !changed; row++)
                {
                    var at = ((y + row) * _width + x) * 4;
                    changed = !pixels.AsSpan(at, w * 4).SequenceEqual(_previous.AsSpan(at, w * 4));
                }
                if (!changed) continue;
                dirty += w * h;
                // 只更新变化瓦片，静态桌面不再复制整幅基线。
                for (var row = 0; row < h; row++)
                {
                    var at = ((y + row) * _width + x) * 4;
                    pixels.AsSpan(at, w * 4).CopyTo(_previous.AsSpan(at, w * 4));
                }
            }
        return dirty / (double)(_width * _height);
    }
    public void Dispose() { _encoder?.Dispose(); _encoder = null; _previous = []; }
}
