using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>-L 把远端服务拉到本地监听;-R 让服务端监听后再回连本机。</summary>
public enum ForwardDirection
{
    Local,
    Remote,
}

/// <summary>
/// 一条端口转发规则。只描述"要什么",不持有连接 —— 连接在 <see cref="ForwardRunner"/> 里,
/// 进程退出就断,不需要也不应该持久化。
/// </summary>
public sealed class ForwardRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    /// <summary>绑在哪台设备上。取它的地址/端口/账号/密钥,换个设备就等于换条隧道。</summary>
    public string DeviceId { get; set; } = "";

    public string Name { get; set; } = "";

    public ForwardDirection Direction { get; set; } = ForwardDirection.Local;

    /// <summary>-L 时是本机监听地址,-R 时是服务端监听地址。</summary>
    public string BindHost { get; set; } = "127.0.0.1";

    /// <summary>监听端口。0 = 让系统/服务端分配,实际端口启动后回填。</summary>
    public int ListenPort { get; set; }

    /// <summary>-L 时是服务端视角的目标地址,-R 时是本机视角的目标地址。</summary>
    public string TargetHost { get; set; } = "127.0.0.1";

    public int TargetPort { get; set; }

    public string Note { get; set; } = "";

    [JsonIgnore]
    public string DirectionLabel => Direction == ForwardDirection.Local ? Loc.T("-L 本地") : Loc.T("-R 远端");

    [JsonIgnore]
    public string RouteText =>
        $"{BindHost}:{(ListenPort == 0 ? Loc.T("自动") : ListenPort.ToString())} → {TargetHost}:{TargetPort}";
}

/// <summary>规则清单,落在 %APPDATA%\TalosDesk\forwards.json。不含任何凭据。</summary>
public sealed class ForwardStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<ForwardRule> _rules = new();

    public static ForwardStore Instance { get; } = new();

    public IReadOnlyList<ForwardRule> Rules => _rules;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "forwards.json");

    public void Load()
    {
        _rules.Clear();
        try
        {
            if (!File.Exists(FilePath))
                return;

            var list = JsonSerializer.Deserialize<List<ForwardRule>>(File.ReadAllText(FilePath), JsonOptions);
            if (list is not null)
                _rules.AddRange(list);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取转发规则失败: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_rules, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存转发规则失败: {ex.Message}");
        }
    }

    public void Upsert(ForwardRule rule)
    {
        var index = _rules.FindIndex(r => r.Id == rule.Id);
        if (index >= 0)
            _rules[index] = rule;
        else
            _rules.Add(rule);
        Save();
    }

    public void Remove(ForwardRule rule)
    {
        _rules.RemoveAll(r => r.Id == rule.Id);
        Save();
    }

    /// <summary>设备被删掉后,它的规则留着但启动不了 —— 页面要把这件事说清楚,而不是假装没规则。</summary>
    public DeviceRecord? FindDevice(ForwardRule rule) =>
        DeviceStore.Instance.Devices.FirstOrDefault(d => d.Id == rule.DeviceId);
}

public enum ForwardState
{
    Stopped,
    Starting,
    Running,

    /// <summary>链路断了,正在按退避节奏重连。卡片上要如实显示,不能还写"运行中"。</summary>
    Reconnecting,
    Failed,
}

/// <summary>页面读的一小块状态:跑没跑、实际端口是多少、上次为什么失败。</summary>
public sealed record ForwardStatus(ForwardState State, string Detail, string? Error)
{
    public static readonly ForwardStatus Stopped = new(ForwardState.Stopped, "", null);
}

/// <summary>
/// 转发连接的生命周期。一条规则 = 一条独立的 SSH 连接(不与终端会话复用),
/// 这样转发断了不会影响正在敲命令的终端,反之亦然。
///
/// Start 会阻塞到认证完成,调用方放后台线程跑;状态变化通过 <see cref="Changed"/> 通知,
/// 回调可能在后台线程,订阅方自己切回 UI 线程。
/// </summary>
public sealed class ForwardRunner
{
    private sealed class Running
    {
        public ForwardState State { get; init; }
        public string Detail { get; init; } = "";
        public string? Error { get; init; }
        public SshPortForwarder? Forwarder { get; init; }
        public IDisposable? Handle { get; init; }

        /// <summary>重连协程的取消源。用户点停止 / 删规则时立刻取消,别让它醒来又连上。</summary>
        public CancellationTokenSource? Cancel { get; init; }

        /// <summary>
        /// 服务端实际分配的远端端口(-R 且规则里填 0 时才有)。
        /// 重连必须沿用它 —— 换一个端口,外面配好客户端的地方就全找不到入口了。
        /// </summary>
        public int BoundPort { get; init; }

        /// <summary>Dispose 顺序:先撤转发(可能要给服务端发 cancel),再断连接。</summary>
        public void TearDown()
        {
            Cancel?.Cancel();

            try
            {
                Handle?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"停止转发失败: {ex.Message}");
            }

            try
            {
                Forwarder?.Dispose();
            }
            catch (Exception ex)
            {
                AppLog.Write($"断开转发连接失败: {ex.Message}");
            }
        }
    }

    private readonly object _sync = new();
    private readonly Dictionary<string, Running> _running = new();

    public static ForwardRunner Instance { get; } = new();

    /// <summary>任何状态变化都会触发;在后台线程发出。</summary>
    public event Action? Changed;

    public ForwardStatus Status(string ruleId)
    {
        lock (_sync)
        {
            if (!_running.TryGetValue(ruleId, out var running))
                return ForwardStatus.Stopped;
            return new ForwardStatus(running.State, running.Detail, running.Error);
        }
    }

    /// <summary>已经在跑就别重复建连;失败态、重连态的允许重新开始。</summary>
    public void Start(ForwardRule rule, DeviceRecord device, string password, string? keyPassphrase = null,
        Func<HostKeyVerification, bool>? hostKeyAcceptor = null)
    {
        lock (_sync)
        {
            if (_running.TryGetValue(rule.Id, out var existing)
                && existing.State is ForwardState.Starting or ForwardState.Running or ForwardState.Reconnecting)
                return;
            _running[rule.Id] = new Running { State = ForwardState.Starting };
        }

        Notify();

        Running running;
        try
        {
            running = Open(rule, device, password, keyPassphrase, hostKeyAcceptor, rule.ListenPort, null);
        }
        catch (Exception ex)
        {
            // 失败要把原因留在卡片上:端口被占、认证被拒、设备不通,处置完全不同。
            AppLog.Write($"转发规则「{rule.Name}」启动失败: {ex.Message}");
            Replace(rule.Id, new Running { State = ForwardState.Failed, Error = ex.Message });
            Notify();
            return;
        }

        // 先订阅再接进表里:万一连接在这一瞬间就断了,也得有人接住这条死讯。
        running.Forwarder!.Disconnected += reason => OnDisconnected(rule, password, keyPassphrase, hostKeyAcceptor, running.Forwarder, reason);

        if (!Replace(rule.Id, running))
        {
            // 建连期间用户点了停止:别把刚建好的连接漏在后台。
            running.TearDown();
            return;
        }

        SyncRuleBoundPort(rule, running.BoundPort);
        Notify();
    }

    /// <summary>
    /// 服务端实际分配的端口和规则里存的不一样就回写到规则并落盘。
    /// 只动 -R:本地监听端口由本机系统分配,重连沿用旧端口本来就稳定;
    /// 服务端回收旧监听后可能换一个端口,外面配好的客户端得跟着新端口走。
    /// </summary>
    internal static bool SyncBoundPort(ForwardRule rule, int bound)
    {
        if (rule.Direction != ForwardDirection.Remote || bound <= 0 || rule.ListenPort == bound)
            return false;
        rule.ListenPort = bound;
        return true;
    }

    private static void SyncRuleBoundPort(ForwardRule rule, int bound)
    {
        if (!SyncBoundPort(rule, bound))
            return;
        ForwardStore.Instance.Save();
        AppLog.Write($"转发规则「{rule.Name}」实际监听端口同步为 {rule.ListenPort}");
    }

    /// <summary>
    /// 建连接 + 建转发。首次启动和重连走同一条路 —— 重连必须建全新连接,
    /// 旧传输层上残留的通道状态没人能保证干净,复用比重建更容易出怪事。
    /// </summary>
    /// <param name="port">
    /// 要监听的端口。重连时传实际用过的那个(而不是规则里的 0),否则每断一次端口就换一个,
    /// 外面配好客户端的地方就全找不到入口了。
    /// </param>
    private static Running Open(ForwardRule rule, DeviceRecord device, string password, string? keyPassphrase,
        Func<HostKeyVerification, bool>? hostKeyAcceptor, int port, CancellationTokenSource? cancel)
    {
        var options = new SshConnectOptions
        {
            Host = device.Host,
            Port = device.Port,
            User = device.User,
            Password = password,
            KeyPath = string.IsNullOrWhiteSpace(device.KeyPath) ? null : device.KeyPath,
            KeyPassphrase = keyPassphrase,
            VerifyHostKey = device.VerifyHostKey,
            KnownFingerprint = KnownHosts.Get(device.Host, device.Port),
            HostKeyAcceptor = hostKeyAcceptor,
            Proxy = ProxyStore.Instance.Find(device.ProxyId),
        };

        var forwarder = SshPortForwarder.Open(options, AppLog.Write, token: cancel?.Token ?? default);
        try
        {
            IDisposable handle;
            string detail;
            int bound;

            if (rule.Direction == ForwardDirection.Local)
            {
                var forward = forwarder.AddLocalForward(rule.BindHost, port, rule.TargetHost, rule.TargetPort);
                handle = forward;
                detail = $"本机 {forward.ListenHost}:{forward.ListenPort} → {forward.TargetHost}:{forward.TargetPort}";
                bound = forward.ListenPort;
            }
            else
            {
                var forward = TryAddRemoteForward(forwarder, rule, port);
                handle = forward;
                detail = $"服务端 {forward.ListenHost}:{forward.ListenPort} → {forward.TargetHost}:{forward.TargetPort}";
                bound = forward.ListenPort;
            }

            return new Running
            {
                State = ForwardState.Running,
                Detail = detail,
                Forwarder = forwarder,
                Handle = handle,
                BoundPort = bound,
                Cancel = cancel,
            };
        }
        catch
        {
            // 建不起来就把半成品收掉:只抛异常会把整条已认证的连接连同读线程漏在后台。
            forwarder.Dispose();
            throw;
        }
    }

    /// <summary>
    /// -R 固定端口失败时退回"让服务端分配"。
    /// 断线重连最容易撞的就是这个:服务端回收旧监听要几秒,这段时间里同一个端口还占着,
    /// 端口变了总比整条规则起不来强。
    /// </summary>
    private static SshPortForwarder.RemoteForward TryAddRemoteForward(SshPortForwarder forwarder, ForwardRule rule,
        int port)
    {
        try
        {
            return forwarder.AddRemoteForward(rule.BindHost, port, rule.TargetHost, rule.TargetPort);
        }
        catch (SshException) when (port != 0)
        {
            AppLog.Write($"转发规则「{rule.Name}」服务端端口 {port} 暂不可用,改由服务端重新分配");
            return forwarder.AddRemoteForward(rule.BindHost, 0, rule.TargetHost, rule.TargetPort);
        }
    }

    /// <summary>
    /// 链路意外断了:心跳超时、被中间设备清掉、服务端重启都走这里。
    /// 卡片立刻改成"重连中",而不是继续显示运行中 —— 用户得知道现在连不通。
    /// </summary>
    private void OnDisconnected(ForwardRule rule, string password, string? keyPassphrase,
        Func<HostKeyVerification, bool>? hostKeyAcceptor, SshPortForwarder source, string reason)
    {
        var cancel = new CancellationTokenSource();
        int bound;

        lock (_sync)
        {
            // 只认当前这条连接的死讯:用户可能已经停了又重启,旧连接的事件不该打扰新连接。
            if (!_running.TryGetValue(rule.Id, out var entry) || !ReferenceEquals(entry.Forwarder, source))
            {
                cancel.Dispose();
                return;
            }

            bound = entry.BoundPort;
            _running[rule.Id] = new Running
            {
                State = ForwardState.Reconnecting,
                Detail = $"第 1 次重连,{ForwardBackoff.Delay(1, ForwardBackoff.ConfiguredCeiling()).TotalSeconds:F0} 秒后重试",
                Error = reason,
                Cancel = cancel,
                BoundPort = bound,
            };
        }

        AppLog.Write($"转发规则「{rule.Name}」断开:{reason}");
        Notify();
        _ = Task.Run(() => ReconnectLoop(rule, password, keyPassphrase, hostKeyAcceptor, bound, cancel));
    }

    private async Task ReconnectLoop(ForwardRule rule, string password, string? keyPassphrase,
        Func<HostKeyVerification, bool>? hostKeyAcceptor, int bound, CancellationTokenSource cancel)
    {
        var token = cancel.Token;
        var maxAttempts = ForwardBackoff.ConfiguredMaxAttempts();
        var ceiling = ForwardBackoff.ConfiguredCeiling();

        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            var delay = ForwardBackoff.Delay(attempt, ceiling);
            SetReconnecting(rule.Id, attempt, delay);

            try
            {
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            AppLog.Write($"转发规则「{rule.Name}」第 {attempt} 次重连");

            Running running;
            DeviceRecord? current = null;
            try
            {
                // 设备可能在这期间被改过(换地址、换端口),用最新的那份;被删了就没得连。
                current = ForwardStore.Instance.FindDevice(rule);
                if (current is null)
                    throw new InvalidOperationException("设备已从主机清单删除");

                running = Open(rule, current, password, keyPassphrase, hostKeyAcceptor, bound > 0 ? bound : rule.ListenPort, null);
            }
            catch (Exception ex)
            {
                AppLog.Write($"转发规则「{rule.Name}」第 {attempt} 次重连失败: {ex.Message}");
                if (!Replace(rule.Id, new Running
                    {
                        State = ForwardState.Reconnecting,
                        Detail = $"第 {attempt} 次重连失败,{ForwardBackoff.Delay(attempt + 1, ceiling).TotalSeconds:F0} 秒后再试",
                        Error = ex.Message,
                        Cancel = cancel,
                        BoundPort = bound,
                    }))
                    return;
                Notify();
                continue;
            }

            running.Forwarder!.Disconnected +=
                reason => OnDisconnected(rule, password, keyPassphrase, hostKeyAcceptor, running.Forwarder, reason);

            // 连上了,但要确认用户没在这期间点停止 / 删规则。
            if (!Replace(rule.Id, running))
            {
                running.TearDown();
                return;
            }

            SyncRuleBoundPort(rule, running.BoundPort);
            if (running.BoundPort > 0)
                bound = running.BoundPort;
            AppLog.Write($"转发规则「{rule.Name}」重连成功,{running.Detail}");
            Notify();
            return;
        }

        // 试满次数还不行就停下来,把决定权交回给人(卡片上有「重试」)。
        Replace(rule.Id, new Running
        {
            State = ForwardState.Failed,
            Error = $"连续 {maxAttempts} 次重连都失败,已停止重试",
        });
        AppLog.Write($"转发规则「{rule.Name}」连续 {maxAttempts} 次重连失败,已停止重试");
        Notify();
    }

    /// <summary>把"第几次、还有几秒"写到卡片上。倒计时不逐秒刷新 —— 一句话够看懂了。</summary>
    private void SetReconnecting(string ruleId, int attempt, TimeSpan delay)
    {
        lock (_sync)
        {
            if (!_running.TryGetValue(ruleId, out var entry) || entry.State != ForwardState.Reconnecting)
                return;

            _running[ruleId] = new Running
            {
                State = ForwardState.Reconnecting,
                Detail = $"第 {attempt} 次重连,{delay.TotalSeconds:F0} 秒后重试",
                Error = entry.Error,
                Cancel = entry.Cancel,
                BoundPort = entry.BoundPort,
            };
        }

        Notify();
    }

    /// <summary>只在条目还在时写回:用户中途点了停止,就不该被这条迟到的结果复活。</summary>
    private bool Replace(string ruleId, Running entry)
    {
        lock (_sync)
        {
            if (!_running.ContainsKey(ruleId))
                return false;

            _running[ruleId] = entry;
            return true;
        }
    }

    public void Stop(string ruleId)
    {
        Running? running;
        lock (_sync)
        {
            if (!_running.Remove(ruleId, out running))
                return;
        }

        running.TearDown();
        Notify();
    }

    /// <summary>退出时调用:服务端的 -R 监听会随连接断开被回收。</summary>
    public void StopAll()
    {
        List<Running> all;
        lock (_sync)
        {
            all = _running.Values.ToList();
            _running.Clear();
        }

        foreach (var running in all)
            running.TearDown();
    }

    private void Notify()
    {
        try
        {
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            AppLog.Write($"刷新转发状态失败: {ex.Message}");
        }
    }
}
