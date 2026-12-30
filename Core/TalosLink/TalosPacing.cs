using System.Diagnostics;

namespace TalosDesk.TalosLink;

/// <summary>分数截止时间；落后时跳过旧节拍，不补发历史帧，不改变系统计时器。</summary>
internal sealed class TalosPacer(long frequency, long now, int fps = 120)
{
    private long _origin = now, _index = 1;
    public int FramesPerSecond { get; private set; } = fps;
    public long Deadline => _origin + _index * frequency / FramesPerSecond;
    public void Advance(long timestamp)
    {
        _index++;
        if (Deadline <= timestamp) _index = (timestamp - _origin) * FramesPerSecond / frequency + 1;
        while (Deadline <= timestamp) _index++;
    }
    public void SetRate(int rate, long timestamp)
    {
        if (rate is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(rate));
        if (FramesPerSecond == rate) return;
        FramesPerSecond = rate; _origin = timestamp; _index = 1;
    }
    public static async Task Wait(long deadline, CancellationToken token)
    {
        while (true)
        {
            token.ThrowIfCancellationRequested();
            var remaining = (deadline - Stopwatch.GetTimestamp()) * 1000d / Stopwatch.Frequency;
            if (remaining <= 0) return;
            // 先粗睡剩余预算减 2ms，再用短自旋收尾；避免 Task.Delay 在多睡 1~3ms 把 120/144Hz 节拍拖垮。
            if (remaining > 2.5)
                await Task.Delay(TimeSpan.FromMilliseconds(remaining - 2), token).ConfigureAwait(false);
            else
                Thread.SpinWait(Math.Min(20000, (int)(remaining * 2000)));
        }
    }
}

/// <summary>渲染回调可能高于 120Hz；按分数截止点限速（最高 240Hz），空闲后不追补旧提交。</summary>
internal sealed class TalosPresentationClock(long frequency)
{
    private TalosPacer? _pacer;
    public bool TryPresent(long timestamp)
    {
        if (_pacer is null) { _pacer = new(frequency, timestamp, 240); return true; }
        if (timestamp < _pacer.Deadline) return false;
        _pacer.Advance(timestamp); return true;
    }
    public void Reset() => _pacer = null;
}

/// <summary>共享方选择的本地质量上限，不改变 v1/v2 报文或观看方权限。</summary>
public enum TalosQuality { Auto, Responsive, Detail }

internal sealed record TalosQualityLimits(int FramesPerSecond, int InitialBitrate, int MaximumBitrate)
{
    public static TalosQualityLimits For(TalosQuality quality, TalosRoute route = TalosRoute.Lan) => quality switch
    {
        TalosQuality.Auto when route == TalosRoute.Relay => new(60, 12_000_000, 24_000_000),
        TalosQuality.Auto when route == TalosRoute.Wan => new(120, 20_000_000, 60_000_000),
        TalosQuality.Auto => new(240, 48000000, 200000000),
        TalosQuality.Responsive => new(120, 20000000, 60000000),
        TalosQuality.Detail => new(120, 60000000, 240000000),
        _ => throw new ArgumentOutOfRangeException(nameof(quality))
    };
}

internal sealed class TalosRateController
{
    private readonly int[] _rates;
    private int _rate, _bad, _good;
    public TalosRateController(int maximum = 120)
    {
        if (maximum is < 1 or > 240) throw new ArgumentOutOfRangeException(nameof(maximum));
        _rates = new[] { maximum, 144, 120, 90, 60, 30 }.Where(r => r <= maximum).Distinct().ToArray();
        _rate = maximum;
    }
    public int Rate => Volatile.Read(ref _rate);
    public void ResetWindow() => _bad = _good = 0;
    public void Observe(double processingMilliseconds, bool congested)
    {
        var budget = 1000d / Rate;
        var bad = congested || processingMilliseconds > budget;
        var good = !congested && processingMilliseconds < budget * 0.7;
        _bad = bad ? _bad + 1 : 0; _good = good ? _good + 1 : 0;
        var index = Array.IndexOf(_rates, Rate);
        if (_bad >= 2 && index < _rates.Length - 1) { Volatile.Write(ref _rate, _rates[index + 1]); _bad = _good = 0; }
        else if (_good >= 3 && index > 0) { Volatile.Write(ref _rate, _rates[index - 1]); _bad = _good = 0; }
    }
}

/// <summary>最多两幅已编码未确认画面。解码确认支持累计释放信用，呈现确认单独计数。</summary>
internal sealed class TalosFrameWindow : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots = new(2, 2);
    private readonly Dictionary<long, int> _pending = [];
    private readonly Dictionary<long, int> _history = [];
    private readonly HashSet<long> _submitted = [];
    private readonly Dictionary<long, long> _sentAt = [];
    private readonly List<long> _release = [];
    private double _ackMs = 100;
    private long _last;
    public int Pending { get { lock (_gate) return _pending.Count; } }
    /// <summary>最近一次 Acknowledge 实际释放的信用数（呈现确认计 1）。</summary>
    public int Released { get; private set; }
    public async Task<Reservation> Acquire(CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(8));
        await _slots.WaitAsync(timeout.Token).ConfigureAwait(false);
        return new(this);
    }
    public async Task<Reservation> AcquireResponsive(Action lost, CancellationToken token)
    {
        while (true)
        {
            if (Expire(Environment.TickCount64)) lost();
            if (await _slots.WaitAsync(25, token).ConfigureAwait(false)) return new(this);
        }
    }
    internal bool Expire(long now)
    {
        lock (_gate)
        {
            var expired = _sentAt.Where(p => now - p.Value >= Math.Clamp(_ackMs * 4 + 50, 250, 2000)).Select(p => p.Key).ToArray();
            foreach (var seq in expired)
            {
                _sentAt.Remove(seq);
                if (_pending.Remove(seq)) _slots.Release();
            }
            return expired.Length != 0;
        }
    }
    private void Commit(int generation, long sequence)
    {
        lock (_gate)
        {
            if (sequence != _last + 1 || generation < 1) throw new InvalidOperationException("发送帧序号非法");
            _pending.Add(sequence, generation); _history.Add(sequence, generation); _last = sequence;
            _sentAt[sequence] = Environment.TickCount64;
            if (_history.Count > 64)
            { var oldest = _history.Keys.Min(); _history.Remove(oldest); _submitted.Remove(oldest); }
        }
    }
    public bool Acknowledge(TalosAck ack)
    {
        lock (_gate)
        {
            Released = 0;
            if (ack.Sequence > _last) throw new InvalidDataException("ACK 指向未发送帧");
            if (!_history.TryGetValue(ack.Sequence, out var generation)) return false;
            if (generation != ack.Generation) throw new InvalidDataException("ACK 世代不符");
            if (ack.Stage == 2)
            {
                if (!_submitted.Add(ack.Sequence)) return false;
                Released = 1;
                return true;
            }
            if (!_pending.ContainsKey(ack.Sequence)) return false;
            _release.Clear();
            // 客户端可把连续解码确认合并为最新序号：同世代不晚于该序号的待确认画面一并归还信用。
            foreach (var (sequence, pendingGeneration) in _pending)
                if (pendingGeneration == ack.Generation && sequence <= ack.Sequence) _release.Add(sequence);
            var now = Environment.TickCount64;
            long newest = 0, sent = 0;
            foreach (var sequence in _release)
            {
                _pending.Remove(sequence);
                if (_sentAt.Remove(sequence, out var at) && sequence >= newest) { newest = sequence; sent = at; }
                _slots.Release();
                Released++;
            }
            if (sent != 0) _ackMs = _ackMs * 0.8 + Math.Max(0, now - sent) * 0.2;
            return Released > 0;
        }
    }
    public sealed class Reservation(TalosFrameWindow owner) : IDisposable
    {
        private bool _committed, _disposed;
        public void Commit(int generation, long sequence) { owner.Commit(generation, sequence); _committed = true; }
        public void Dispose() { if (!_disposed && !_committed) owner._slots.Release(); _disposed = true; }
    }
    public void Dispose() => _slots.Dispose();
}
