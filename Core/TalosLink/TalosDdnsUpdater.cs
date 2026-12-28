using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;

namespace TalosDesk.TalosLink;

public enum TalosDdnsState
{
    /// <summary>没有可用的域名配置。</summary>
    NotConfigured,
    /// <summary>正在检测公网 IP 或提交更新。</summary>
    Updating,
    /// <summary>记录已指向当前公网 IP,解析校验一致。</summary>
    Updated,
    /// <summary>更新请求已提交,但本地 DNS 尚未解析到新 IP,等待生效。</summary>
    WaitingDns,
    /// <summary>检测或更新失败,或手动域名解析不匹配。</summary>
    Failed,
}

public sealed record TalosDdnsStatus(
    TalosDdnsState State,
    string PublicIp = "",
    bool? DnsMatched = null,
    string Message = "",
    DateTimeOffset? CheckedAt = null,
    DateTimeOffset? UpdatedAt = null)
{
    public static TalosDdnsStatus NotConfigured { get; } = new(TalosDdnsState.NotConfigured);
}

/// <summary>
/// DDNS 更新器:检测公网 IP → 查/改/建 A 记录 → 本地 DNS 解析校验,并把结果铺成状态。
///
/// 【状态机】未配置 / 正在更新 / 已更新 / 等待 DNS 生效 / 失败;失败只在卡片与弹窗里体现,
/// 绝不影响局域网发现、联机认证与已建立的会话。
/// 【不重复提交】公网 IP 未变化且解析一致时不向服务商发任何请求。
/// 【失败分级】鉴权/参数错误不重试;网络/5xx 按退避重试最多两次;DNS 未生效标「等待生效」并延后复查。
/// 【单任务互斥】同一时间只跑一个更新任务,换配置或 Dispose 会取消旧任务(靠代数号丢弃过期结果)。
/// 【触发时机】保存配置后、网络地址变化、打开配置弹窗、开启协助前,以及外网开启时每 10 分钟巡检。
/// </summary>
public sealed class TalosDdnsUpdater : IDisposable
{
    public static readonly TimeSpan DefaultWatchInterval = TimeSpan.FromMinutes(10);
    public static readonly IReadOnlyList<TimeSpan> DefaultRetryDelays = new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(15) };
    public static readonly IReadOnlyList<TimeSpan> DefaultDnsRecheckDelays = new[] { TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60) };

    private static readonly TimeSpan NetworkRefreshThrottle = TimeSpan.FromSeconds(1.5);

    private readonly object _gate = new();
    private readonly HttpClient _http;
    private readonly TalosDdnsIpDetector _ipDetector;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly IReadOnlyList<TimeSpan> _retryDelays;
    private readonly IReadOnlyList<TimeSpan> _dnsRecheckDelays;
    private readonly TimeSpan _watchInterval;
    private readonly bool _ownsHttp;

    private TalosDdnsConfig _config = new();
    private TalosDdnsStatus _status = TalosDdnsStatus.NotConfigured;
    private CancellationTokenSource? _runCts;
    private int _generation;
    private CancellationTokenSource? _watchCts;
    private Task? _watchTask;
    private bool _networkHooked;
    private bool _disposed;
    private long _lastNetworkRefreshTicks;

    public TalosDdnsUpdater(
        HttpClient? http = null,
        TalosDdnsIpDetector? ipDetector = null,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null,
        IReadOnlyList<TimeSpan>? retryDelays = null,
        IReadOnlyList<TimeSpan>? dnsRecheckDelays = null,
        TimeSpan? watchInterval = null)
    {
        _ownsHttp = http is null;
        _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _ipDetector = ipDetector ?? new TalosDdnsIpDetector(_http);
        _resolve = resolve ?? ((host, ct) => Dns.GetHostAddressesAsync(host, ct));
        _retryDelays = retryDelays ?? DefaultRetryDelays;
        _dnsRecheckDelays = dnsRecheckDelays ?? DefaultDnsRecheckDelays;
        _watchInterval = watchInterval is { } value && value > TimeSpan.Zero ? value : DefaultWatchInterval;
    }

    /// <summary>状态变化。可能在后台线程触发,界面侧需自行切回 UI 线程。</summary>
    public event Action<TalosDdnsStatus>? StatusChanged;

    public TalosDdnsConfig Config
    {
        get { lock (_gate) return _config; }
    }

    public TalosDdnsStatus Status
    {
        get { lock (_gate) return _status; }
    }

    /// <summary>换一份配置并取消正在跑的旧任务。域名被清空时状态回到「未配置」。</summary>
    public void UpdateConfig(TalosDdnsConfig config)
    {
        var clean = TalosDdnsStore.Sanitize(config);
        TalosDdnsStatus? notify = null;
        lock (_gate)
        {
            if (_disposed)
                return;
            _config = clean;
            CancelRunLocked();
            if (!clean.Configured)
            {
                _status = TalosDdnsStatus.NotConfigured;
                notify = _status;
            }
        }

        if (notify is not null)
            StatusChanged?.Invoke(notify);
    }

    /// <summary>跑一次完整检测/更新流程。同一时间只保留最近一次调用,旧任务会被取消。</summary>
    public async Task<TalosDdnsStatus> RefreshAsync(CancellationToken token = default)
    {
        TalosDdnsConfig config;
        CancellationTokenSource? runCts;
        int generation;
        lock (_gate)
        {
            if (_disposed)
                return _status;
            config = _config;
            CancelRunLocked();
            generation = _generation;
            if (config.Configured)
            {
                runCts = CancellationTokenSource.CreateLinkedTokenSource(token);
                _runCts = runCts;
            }
            else
            {
                runCts = null;
                _status = TalosDdnsStatus.NotConfigured;
            }
        }

        if (runCts is null)
        {
            StatusChanged?.Invoke(TalosDdnsStatus.NotConfigured);
            return TalosDdnsStatus.NotConfigured;
        }

        try
        {
            return await RunAsync(config, generation, runCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return Status;
        }
        catch (Exception ex)
        {
            AppLog.Write("TalosLink DDNS 更新失败: " + ex.Message);
            return Publish(new TalosDdnsStatus(
                TalosDdnsState.Failed, "", null, Loc.T($"更新过程出错：{ex.Message}"),
                DateTimeOffset.Now, config.LastUpdatedAt), generation);
        }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_runCts, runCts))
                    _runCts = null;
            }

            runCts.Dispose();
        }
    }

    /// <summary>开启后台巡检:外网开启时每 10 分钟刷新一次,并监听网络地址变化。</summary>
    public void StartWatch()
    {
        lock (_gate)
        {
            if (_disposed || _watchTask is not null)
                return;
            var cts = new CancellationTokenSource();
            _watchCts = cts;
            _watchTask = Task.Run(() => WatchLoopAsync(cts.Token));
            if (!_networkHooked)
            {
                NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
                _networkHooked = true;
            }
        }
    }

    public void Dispose()
    {
        CancellationTokenSource? watchCts;
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
            CancelRunLocked();
            watchCts = _watchCts;
            _watchCts = null;
            _watchTask = null;
            if (_networkHooked)
            {
                NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
                _networkHooked = false;
            }
        }

        if (watchCts is not null)
        {
            try { watchCts.Cancel(); } catch (ObjectDisposedException) { }
            watchCts.Dispose();
        }

        if (_ownsHttp)
            _http.Dispose();
    }

    private async Task<TalosDdnsStatus> RunAsync(TalosDdnsConfig config, int generation, CancellationToken token)
    {
        var hostname = TalosDdnsConfig.NormalizeHostname(config.Hostname);
        Publish(new TalosDdnsStatus(TalosDdnsState.Updating, config.LastPublicIp, null, "", DateTimeOffset.Now, config.LastUpdatedAt), generation);
        token.ThrowIfCancellationRequested();

        var ipResult = await _ipDetector.DetectAsync(token).ConfigureAwait(false);
        if (!ipResult.Ok)
        {
            return Publish(new TalosDdnsStatus(
                TalosDdnsState.Failed, ipResult.Ip, null, ipResult.Message,
                DateTimeOffset.Now, config.LastUpdatedAt), generation);
        }

        var ip = ipResult.Ip;
        var provider = TalosDdnsProviders.Get(config.ProviderId);
        var manual = !provider.AutoUpdate;
        var unchanged = string.Equals(config.LastPublicIp, ip, StringComparison.Ordinal) && config.LastUpdatedAt is not null;

        var submitted = false;
        if (!manual)
        {
            // 公网 IP 没变且解析仍指向它:不向服务商提交任何更新请求。
            if (unchanged && await DnsMatchesAsync(hostname, ip, token).ConfigureAwait(false))
                return PublishUpdated(ip, submitted: false, manual: false, config, generation);

            var result = await UpdateWithRetryAsync(provider, hostname, ip, config, token).ConfigureAwait(false);
            if (!result.Ok)
            {
                return Publish(new TalosDdnsStatus(
                    TalosDdnsState.Failed, ip, null, result.Message,
                    DateTimeOffset.Now, config.LastUpdatedAt), generation);
            }

            submitted = true;
        }

        // 本地 DNS 解析校验是否已经指向新 IP;没指向就标「等待生效」并延后复查。
        if (await DnsMatchesAsync(hostname, ip, token).ConfigureAwait(false))
            return PublishUpdated(ip, submitted, manual, config, generation);

        Publish(new TalosDdnsStatus(TalosDdnsState.WaitingDns, ip, false, Loc.T("等待 DNS 生效"), DateTimeOffset.Now, config.LastUpdatedAt), generation);
        foreach (var delay in _dnsRecheckDelays)
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
            if (await DnsMatchesAsync(hostname, ip, token).ConfigureAwait(false))
                return PublishUpdated(ip, submitted, manual, config, generation);
        }

        if (manual)
        {
            return Publish(new TalosDdnsStatus(
                TalosDdnsState.Failed, ip, false, Loc.T("域名解析未指向当前公网 IP"),
                DateTimeOffset.Now, config.LastUpdatedAt), generation);
        }

        return Publish(new TalosDdnsStatus(
            TalosDdnsState.WaitingDns, ip, false, Loc.T("等待 DNS 生效（解析尚未指向当前公网 IP）"),
            DateTimeOffset.Now, config.LastUpdatedAt), generation);
    }

    private async Task<TalosDdnsProviderResult> UpdateWithRetryAsync(
        IDdnsProvider provider,
        string hostname,
        string ip,
        TalosDdnsConfig config,
        CancellationToken token)
    {
        var request = new TalosDdnsUpdateRequest(hostname, ip, config.Credentials, _http);
        var result = await provider.UpdateAsync(request, token).ConfigureAwait(false);
        for (var i = 0; i < _retryDelays.Count && !result.Ok && result.Failure == TalosDdnsFailure.Transient; i++)
        {
            await Task.Delay(_retryDelays[i], token).ConfigureAwait(false);
            result = await provider.UpdateAsync(request, token).ConfigureAwait(false);
        }

        return result;
    }

    private async Task<bool> DnsMatchesAsync(string hostname, string ip, CancellationToken token)
    {
        try
        {
            var addresses = await _resolve(hostname, token).ConfigureAwait(false);
            foreach (var address in addresses)
            {
                if (address.AddressFamily == AddressFamily.InterNetwork && address.ToString() == ip)
                    return true;
            }

            return false;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or InvalidOperationException or IOException)
        {
            return false;
        }
    }

    private async Task WatchLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(_watchInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                var config = Config;
                if (!config.Enabled || !config.Configured)
                    continue;
                await RefreshSafeAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // 正常停止巡检
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _lastNetworkRefreshTicks);
        if (now - last < (long)NetworkRefreshThrottle.TotalMilliseconds)
            return;
        if (Interlocked.CompareExchange(ref _lastNetworkRefreshTicks, now, last) != last)
            return;

        TalosDdnsConfig config;
        lock (_gate)
        {
            if (_disposed || !_networkHooked)
                return;
            config = _config;
        }

        if (config.Enabled && config.Configured)
            _ = RefreshSafeAsync();
    }

    private async Task RefreshSafeAsync(CancellationToken token = default)
    {
        try
        {
            await RefreshAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("TalosLink DDNS 更新失败: " + ex.Message);
        }
    }

    private TalosDdnsStatus PublishUpdated(string ip, bool submitted, bool manual, TalosDdnsConfig config, int generation)
    {
        var now = DateTimeOffset.Now;
        // 「已更新」时间:真的提交过或手动域名校验通过,刷新为当前时间;否则保留上次成功的时间。
        var updatedAt = submitted || manual ? now : (config.LastUpdatedAt ?? now);
        return Publish(new TalosDdnsStatus(TalosDdnsState.Updated, ip, true, "", now, updatedAt), generation);
    }

    private TalosDdnsStatus Publish(TalosDdnsStatus status, int generation)
    {
        TalosDdnsStatus published;
        lock (_gate)
        {
            if (_disposed || generation != _generation)
                return _status;
            _status = status;
            if (status.State == TalosDdnsState.Updated)
                _config = _config with { LastPublicIp = status.PublicIp, LastUpdatedAt = status.UpdatedAt };
            published = _status;
        }

        StatusChanged?.Invoke(published);
        return published;
    }

    private void CancelRunLocked()
    {
        _generation++;
        var cts = _runCts;
        _runCts = null;
        if (cts is null)
            return;
        try { cts.Cancel(); } catch (ObjectDisposedException) { }
    }
}
