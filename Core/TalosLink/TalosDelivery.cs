namespace TalosDesk.TalosLink;

/// <summary>由 UDP 发送锁保护。只承认实际发出的完整帧，Hello 和重复 ACK 都不推进交付进度。</summary>
internal sealed class TalosDelivery
{
    private readonly (long Sequence, long Sent, bool Delivered, bool Counted)[] _window = new (long, long, bool, bool)[512];
    private long _latest, _confirmed, _pendingSince, _lastRefresh;
    private int _samples, _lost;
    private int _staleRefreshes;
    public bool Failed { get; private set; }

    public void Sent(long sequence, long now)
    {
        if (_latest == _confirmed) _pendingSince = now;
        _latest = sequence;
        ref var slot = ref _window[sequence % _window.Length];
        Count(ref slot);
        slot = (sequence, now, false, false);
    }

    public bool Confirm(long sequence, long now)
    {
        if (sequence <= 0 || sequence > _latest || Failed) return false;
        ref var slot = ref _window[sequence % _window.Length];
        if (slot.Sequence != sequence || slot.Delivered) return false;
        slot.Delivered = true;
        if (sequence > _confirmed)
        {
            _confirmed = sequence;
            _pendingSince = now;
            _staleRefreshes = 0;
        }
        return true;
    }

    /// <summary>最新帧 1.5s 未确认时仅请求一次限频关键帧刷新;单帧 ACK 丢失绝不判死 UDP。</summary>
    public bool TakeStaleRefresh(long now)
    {
        if (Failed || _latest <= _confirmed || now - _pendingSince < 1500 || now - _lastRefresh < 1500) return false;
        _lastRefresh = now;
        _staleRefreshes++;
        return true;
    }

    public bool VideoTimedOut(long now) => !Failed && _latest > _confirmed
        && _staleRefreshes >= 3 && now - _pendingSince >= 6000;

    public bool Fail()
    {
        if (Failed) return false;
        Failed = true;
        return true;
    }

    private void Count(ref (long Sequence, long Sent, bool Delivered, bool Counted) slot)
    {
        if (slot.Sequence == 0 || slot.Counted) return;
        _samples++;
        if (!slot.Delivered) _lost++;
        slot.Counted = true;
    }

    // 留出乱序窗口。静态桌面没有足够样本时不判健康，最后一帧丢失由超时检测兜底。
    public bool? TakeWindow(long now)
    {
        foreach (ref var slot in _window.AsSpan())
            if (now - slot.Sent >= 500) Count(ref slot);
        bool? congested = _samples < 5 ? null : _lost * 10 >= _samples;
        _samples = _lost = 0;
        return congested;
    }
}
