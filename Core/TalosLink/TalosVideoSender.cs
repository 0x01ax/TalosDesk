using System.Diagnostics;
using TalosDesk.Platform;

namespace TalosDesk.TalosLink;

/// <summary>对标低延迟串流：H.264 常驻（无小面积 Brotli 往返与 300ms 切回延迟）；每次新流从 IDR/SPS/PPS 开始。</summary>
internal sealed class TalosVideoSender(ITalosVideoBackend? backend, bool enabled, int fps,
    TalosQuality quality = TalosQuality.Auto) : IDisposable
{
    private TalosFrames _lossless = new();
    private ITalosVideoEncoder? _encoder;
    private byte[] _previous = [];
    private int _width, _height, _generation = 1;
    private long _sequence;
    private TalosCodec _codec = enabled ? TalosCodec.H264 : TalosCodec.Bgra;
    private const long CooldownMicroseconds = 30_000_000; // 冷却 30 秒后可自动重试 H.264，不再整场会话永久锁死。
    private long _retryAfter = long.MinValue;
    private int _softFailures, _encoderBitrate;
    private bool _keyPending;
    private readonly TalosQualityLimits _limits = TalosQualityLimits.For(quality);
    private int _bitrate = TalosQualityLimits.For(quality).InitialBitrate, _badBudget, _goodBudget;
    private int _minimumBitrate = 12_000_000;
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
        if (_badBudget >= 2) next = ComputeCongestedBitrate(_bitrate, _minimumBitrate, _limits.MaximumBitrate);
        else if (_goodBudget >= 3) next = Math.Min(_limits.MaximumBitrate, _bitrate + 4000000);
        if (next != _bitrate) { _bitrate = next; _badBudget = _goodBudget = 0; }
    }
    // 像素清晰度下限优先于“乘 0.8”的降幅，但绝不能高于当前目标码率或质量档位上限：
    // 当像素下限高于当前目标码率（如 4K Auto 48M < 66.3552M）时，有效下限收敛为当前码率，拥塞时维持原值而绝不反向抬升。
    internal static int ComputeMinimumBitrate(int width, int height) =>
        (int)Math.Clamp((long)width * height * 8, 12_000_000L, 100_000_000L);
    internal static int ComputeCongestedBitrate(int currentBitrate, int minimumBitrate, int maximumBitrate)
    {
        var effectiveMinimum = Math.Min(minimumBitrate, Math.Min(currentBitrate, maximumBitrate));
        return Math.Min(maximumBitrate, Math.Max(effectiveMinimum, currentBitrate * 4 / 5));
    }
    public string FallbackReason { get; private set; } = "";
    public TalosVideoFrame? Encode(TalosCapture capture, long timestamp, bool force, bool fallback, bool checkCoverage = true)
    {
        var resized = _width != capture.Width || _height != capture.Height;
        var coverage = checkCoverage ? Coverage(capture) : 1;
        // v3 跳过 Coverage 瓦片扫描也必须记录当前画幅，否则 _width 恒为 0 会把每帧误判为分辨率变化并重建编码器/世代。
        _width = capture.Width; _height = capture.Height;
        // 最低码率按像素密度保障（1080p 约 16.6Mbps、4K 约 66Mbps）：低码率下文字边缘发虚，远高于 2Mbps 的旧下限。
        _minimumBitrate = ComputeMinimumBitrate(capture.Width, capture.Height);
        // H.264 常驻：鼠标移动、小区域文字更新同样直接走硬编，不再等小面积阈值切 Brotli 或静止 300ms 切回。
        var useVideo = enabled && timestamp >= _retryAfter && ((capture.Width | capture.Height) & 1) == 0;
        if (fallback)
        {
            // 只给当前 H.264 或新一轮失败计一次冷却；回退 Bgra 后迟到的旧世代 stage 4 不重复延长冷却。
            if (_codec == TalosCodec.H264 || timestamp >= _retryAfter) { _retryAfter = timestamp + CooldownMicroseconds; _softFailures = 0; }
            useVideo = false; FallbackReason = "远端解码失败";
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
                useVideo = false; _retryAfter = timestamp + CooldownMicroseconds; FallbackReason = note;
            }
            else { EncoderBackend = note; _encoderBitrate = _bitrate; }
        }
        var next = useVideo ? TalosCodec.H264 : TalosCodec.Bgra;
        // generation 只在 Bgra↔H264 切换或分辨率变化时递增；首帧永远是首个世代（Generation=1），码率/帧率微调不改世代。
        var switched = _sequence > 0 && (next != _codec || resized);
        if (switched)
        {
            _generation++; force = true; _lossless = new(); _keyPending = false;
        }
        _codec = next;
        if (!useVideo) { _encoder?.Dispose(); _encoder = null; }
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
                FallbackReason = error.Message; _retryAfter = timestamp + CooldownMicroseconds; _softFailures = 0;
                _encoder?.Dispose(); _encoder = null;
                // 尚未发送的新世代可以直接改为完整无损；不能制造空的中间世代。
                if (!switched && _sequence > 0) _generation++;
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
        if (_previous.Length != pixels.Length || _width != capture.Width || _height != capture.Height)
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
