namespace TalosDesk.PlatformSupport;

/// <summary>
/// 服务侧会话管理：监听系统会话变化并核对 WTS 会话，只对本次共享明确选定的已授权断开会话执行受控恢复（tscon 切回控制台并验证），
/// 活动会话一律不动；无法恢复时由工作进程上报明确桌面状态，保持连接等待。
/// </summary>
internal sealed class TalosSessionManager : IDisposable
{
    internal const int WtsActive = 0;
    internal const int WtsConnected = 1;
    internal const int WtsDisconnected = 4;

    // SERVICE_CONTROL_SESSIONCHANGE 的 WTS 事件码（wtsapi32.h）。
    internal const int WtsConsoleConnect = 0x1;
    internal const int WtsConsoleDisconnect = 0x2;
    internal const int WtsRemoteConnect = 0x3;
    internal const int WtsRemoteDisconnect = 0x4;
    internal const int WtsSessionLogon = 0x5;
    internal const int WtsSessionLogoff = 0x6;
    internal const int WtsSessionLock = 0x7;
    internal const int WtsSessionUnlock = 0x8;
    internal const int WtsSessionRemoteControl = 0x9;
    internal const int WtsSessionCreate = 0x0A;
    internal const int WtsSessionTerminate = 0x0B;

    private const int RecoverCooldownMs = 3000;
    // RDP 接管控制台会话时先发 CONSOLE_DISCONNECT，实测约 0.3~0.8 秒后才发 REMOTE_CONNECT；
    // 复核等待过短会把接管中的瞬时断开态误判为会话断开并抢先 tscon，打断正在建立的 RDP 连接。
    internal const int ConsoleDisconnectSettleMs = 2000;
    // 远程断开无接管后续，短等待只为尽快归还控制台并验证（不必等控制台断开的 2 秒）。
    // 远程断开后由服务（LocalSystem）执行 tscon 切回物理控制台；部分系统切回后直接回到 Default 桌面，
    // 若系统策略要求重新登录则由工作进程如实上报 SignInRequired，由对端在授权模式下完成解锁。
    internal const int RemoteDisconnectSettleMs = 600;
    private const int RecoverAttempts = 2;

    private readonly object _gate = new();
    private readonly CancellationTokenSource _stop = new();
    private TalosSessionWorkerConnection? _connection;
    private int _recovering;
    private long _lastRecoverTick = -60_000;

    public void Attach(TalosSessionWorkerConnection connection)
    {
        lock (_gate) _connection = connection;
    }

    public void Detach(TalosSessionWorkerConnection? connection)
    {
        lock (_gate) { if (connection is null || ReferenceEquals(_connection, connection)) _connection = null; }
    }

    private TalosSessionWorkerConnection? Connection()
    {
        lock (_gate) return _connection;
    }

    /// <summary>
    /// 纯决策函数：已登录的物理控制台活动会话优先，其次最小号活动会话，最后已断开会话兜底；
    /// 只接受非 0 且已有登录用户的交互会话。远协助面向本机交互桌面，不以 RDP 会话或服务端为前提（Win10 家庭版同样适用）。
    /// </summary>
    internal static (int SessionId, string UserName, int State)? SelectTarget(IEnumerable<(int SessionId, int State, string? UserName)> sessions, int consoleSessionId = 0)
    {
        (int SessionId, string UserName, int State)? consoleActive = null, active = null, disconnected = null;
        foreach (var (id, state, user) in sessions)
        {
            if (id <= 0 || string.IsNullOrWhiteSpace(user)) continue;
            if (state == WtsActive)
            {
                if (id == consoleSessionId) consoleActive = (id, user!, state);
                else if (active is null || id < active.Value.SessionId) active = (id, user!, state);
            }
            else if (state == WtsDisconnected)
            {
                if (disconnected is null || id < disconnected.Value.SessionId) disconnected = (id, user!, state);
            }
        }
        return consoleActive ?? active ?? disconnected;
    }

    /// <summary>当前物理控制台会话号；非交互终端或系统查询失败返回 0（不影响其它活动会话选择）。</summary>
    internal static int ActiveConsoleSessionId()
    {
        try { return unchecked((int)WTSGetActiveConsoleSessionId()); }
        catch (EntryPointNotFoundException) { return 0; }
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern uint WTSGetActiveConsoleSessionId();

    /// <summary>异步触发一次启动对账（不阻塞调用方，开启共享流程用）。</summary>
    public void StartReconcile() => _ = ReconcileSafeAsync();

    /// <summary>开启共享后的启动对账：选定交互会话；若用户会话仍停在断开状态则执行一次受控切回。</summary>
    public async Task ReconcileAsync()
    {
        if (_stop.IsCancellationRequested) return;
        var connection = Connection();
        if (connection is null) return;
        List<(int SessionId, int State, string? UserName)> sessions;
        try { sessions = TalosSessionReattach.EnumerateSessions(); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 会话对账枚举失败：{ex.GetType().Name} {ex.Message}");
            return;
        }
        var target = SelectTarget(sessions, ActiveConsoleSessionId());
        if (target is null)
        {
            AppLog.Write("TalosLink 会话对账：当前没有已登录的交互会话");
            return;
        }
        AppLog.Write($"TalosLink 会话对账：选定会话 {target.Value.SessionId}（{target.Value.UserName}，状态 {target.Value.State}）");
        if (target.Value.State == WtsDisconnected)
            await RecoverAsync(target.Value.SessionId, target.Value.UserName, "启动对账", ConsoleDisconnectSettleMs).ConfigureAwait(false);
        else
            connection.Nudge();
    }

    /// <summary>SCM 会话事件入口（由服务控制处理器排队到线程池调用，不能阻塞）。</summary>
    public void OnSessionChanged(int eventType, int sessionId)
    {
        if (_stop.IsCancellationRequested) return;
        try
        {
            AppLog.Write($"TalosLink 会话事件 {eventType}（会话 {sessionId}）");
            switch (eventType)
            {
                case WtsSessionLogoff:
                case WtsSessionTerminate:
                    {
                        var connection = Connection();
                        if (connection is null) return;
                        if (connection.SessionId == sessionId)
                        {
                            AppLog.Write($"TalosLink 会话 {sessionId} 已注销或终止，等待新的交互会话");
                            connection.OnSessionEnded(sessionId);
                        }
                        break;
                    }
                case WtsConsoleDisconnect:
                case WtsRemoteDisconnect:
                    {
                        // 控制台断开可能是 RDP 接管的第一步（随后 REMOTE_CONNECT 重回活动），
                        // 由 RecoverAsync 等待 ConsoleDisconnectSettleMs 后复核：状态已回活动则豁免，仍断开才受控切回；
                        // 远程断开无接管后续，用 RemoteDisconnectSettleMs 尽快切回并验证（锁屏态由工作进程上报 SignInRequired）。
                        var connection = Connection();
                        if (connection is null) return;
                        AppLog.Write($"TalosLink 收到会话 {sessionId} 断开事件（事件 {eventType}）");
                        var target = connection.SessionId;
                        if (target == 0)
                        {
                            _ = ReconcileSafeAsync();
                            break;
                        }
                        if (target != sessionId) break; // 非本次共享目标会话，不触碰
                        var user = connection.UserName;
                        if (user.Length == 0)
                        {
                            _ = ReconcileSafeAsync();
                            break;
                        }
                        _ = RecoverAsync(sessionId, user, eventType == WtsRemoteDisconnect ? "远程会话断开" : "控制台会话断开",
                            SettleMsFor(eventType));
                        break;
                    }
                case WtsConsoleConnect:
                case WtsRemoteConnect:
                case WtsSessionLogon:
                case WtsSessionUnlock:
                case WtsSessionRemoteControl:
                    {
                        var connection = Connection();
                        if (connection is null) return;
                        AppLog.Write("TalosLink 刷新工作进程目标");
                        connection.Nudge();
                        if (connection.SessionId == 0
                            || (connection.SessionId != sessionId && eventType is WtsSessionLogon or WtsConsoleConnect or WtsRemoteConnect))
                            _ = ReconcileSafeAsync();
                        break;
                    }
                case WtsSessionLock:
                    // 锁屏不改会话状态，工作进程自身会上报 SignInRequired；解锁前不做任何恢复或输入动作。
                    break;
                case WtsSessionCreate:
                    {
                        var connection = Connection();
                        if (connection is null) return;
                        connection.Nudge();
                        if (connection.SessionId == 0) _ = ReconcileSafeAsync();
                        break;
                    }
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 会话事件处理失败（{eventType}/{sessionId}）：{ex.GetType().Name} {ex.Message}");
        }
    }

    private async Task ReconcileSafeAsync()
    {
        try { await ReconcileAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        { AppLog.Write($"TalosLink 会话对账失败：{ex.GetType().Name} {ex.Message}"); }
    }

    /// <summary>纯决策函数：远程断开（无接管后续）短等待尽快切回，控制台断开需长等待排除 RDP 接管。</summary>
    internal static int SettleMsFor(int eventType) => eventType == WtsRemoteDisconnect ? RemoteDisconnectSettleMs : ConsoleDisconnectSettleMs;

    /// <summary>
    /// 受控恢复到控制台：单飞 + 冷却；执行前复核会话仍为已断开且用户一致，tscon 后轮询验证状态变化，最多尝试两次。
    /// </summary>
    private async Task RecoverAsync(int sessionId, string user, string reason, int settleMs)
    {
        if (_stop.IsCancellationRequested || sessionId <= 0) return;
        if (Interlocked.CompareExchange(ref _recovering, 1, 0) != 0) return;
        try
        {
            var now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastRecoverTick) < RecoverCooldownMs) return;
            Interlocked.Exchange(ref _lastRecoverTick, now);
            // 断开事件可能早于 WTS 状态落定：稍候再枚举复核。
            try { await Task.Delay(settleMs, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            var connection = Connection();
            if (connection is null) return;
            if (!IsStillDisconnected(sessionId, user, out var currentState, out var exists))
            {
                if (!exists) AppLog.Write($"TalosLink 会话 {sessionId} 已不存在，跳过切回（{reason}）");
                else if (currentState != WtsDisconnected) AppLog.Write($"TalosLink 会话 {sessionId} 当前状态 {currentState}，无需切回（{reason}）");
                return;
            }
            AppLog.Write($"TalosLink 会话 {sessionId}（{user}）因{reason}处于断开状态，执行受控切回控制台");
            for (var attempt = 1; attempt <= RecoverAttempts && !_stop.IsCancellationRequested; attempt++)
            {
                var ok = TalosSessionReattach.RunTscon(sessionId, out var exitCode);
                AppLog.Write($"TalosLink 受控切回 tscon 会话 {sessionId} 第 {attempt} 次：exit={exitCode} ok={ok}");
                var (recovered, state, gone) = await VerifyRecoveredAsync(sessionId).ConfigureAwait(false);
                if (recovered)
                {
                    AppLog.Write($"TalosLink 受控切回已验证：会话 {sessionId} 状态 {state}");
                    connection.Nudge();
                    return;
                }
                if (gone)
                {
                    AppLog.Write($"TalosLink 受控切回后会话 {sessionId} 已不存在");
                    return;
                }
                AppLog.Write($"TalosLink 受控切回未生效：会话 {sessionId} 仍处于状态 {state}");
            }
            connection.Nudge();
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            AppLog.Write($"TalosLink 受控切回失败（会话 {sessionId}）：{ex.GetType().Name} {ex.Message}");
        }
        finally { Interlocked.Exchange(ref _recovering, 0); }
    }

    private static bool IsStillDisconnected(int sessionId, string user, out int state, out bool exists)
    {
        state = -1; exists = false;
        foreach (var s in TalosSessionReattach.EnumerateSessions())
        {
            if (s.SessionId != sessionId) continue;
            exists = true; state = s.State;
            if (s.State != WtsDisconnected) return false;
            if (!string.Equals(s.UserName, user, StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }
        return false;
    }

    private async Task<(bool Recovered, int State, bool Gone)> VerifyRecoveredAsync(int sessionId)
    {
        var state = -1;
        var gone = false;
        var deadline = Environment.TickCount64 + 3000;
        while (!_stop.IsCancellationRequested)
        {
            var found = false;
            foreach (var s in TalosSessionReattach.EnumerateSessions())
            {
                if (s.SessionId != sessionId) continue;
                found = true; state = s.State;
                if (s.State is WtsActive or WtsConnected) return (true, state, false);
                if (s.State != WtsDisconnected) return (true, state, false); // 已转为其他状态，交由工作进程与客户端呈现
                break;
            }
            if (!found) { gone = true; return (false, state, gone); }
            if (Environment.TickCount64 >= deadline) return (false, state, gone);
            try { await Task.Delay(250, _stop.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return (false, state, gone); }
        }
        return (false, state, gone);
    }

    public void Dispose()
    {
        try { _stop.Cancel(); } catch (ObjectDisposedException) { }
        _stop.Dispose();
    }
}
