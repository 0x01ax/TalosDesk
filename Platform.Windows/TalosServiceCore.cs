using System.ComponentModel;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using TalosDesk.Platform;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>
/// TalosLink 系统服务核心：持有设备身份、验证码、共享配置与网络监听（TalosServer），
/// 经本机管道响应界面操作；捕获/编码/输入由交互会话内的工作进程完成，会话管理由 TalosSessionManager 负责。
/// </summary>
internal sealed class TalosServiceCore
{
    private readonly object _sync = new();
    private readonly SemaphoreSlim _opGate = new(1, 1);
    private readonly TalosSessionManager _sessions = new();
    private string _dataDir = "";
    private TalosServiceConfig _config = new();
    private TalosIdentity? _identity;
    private long _identityRetryAt;
    private int _identityLoading;
    private TalosServer? _server;
    private TalosSessionWorkerConnection? _connection;
    private TalosDiscovery? _discovery;
    private string _shortCode = TalosVerifyCode.Generate();
    private string _longTermCode = "";
    private bool _longTerm;
    private string _statusText = "";
    private TalosServiceIpcServer? _ipc;

    /// <summary>服务主循环：初始化平台/存储/管道，按已保存配置自动开启协助，直到 token 取消。</summary>
    public async Task RunAsync(CancellationToken token)
    {
        WindowsPlatform.RegisterCoreServices();
        // 服务数据位于 ProgramData 且使用机器作用域 DPAPI：与当前用户界面的 AppData 身份/验证码完全隔离。
        PlatformServices.Secrets = new DpapiSecretProtector(machineScope: true);
        PlatformServices.Paths = new TalosServicePaths();
        _dataDir = PlatformServices.Paths.DataDirectory;
        try { Directory.CreateDirectory(_dataDir); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        AppLog.Redirect(Path.Combine(_dataDir, "service.log"));
        try
        {
            AppLog.Write($"TalosLink 服务启动：进程 {Environment.ProcessId}，会话 {System.Diagnostics.Process.GetCurrentProcess().SessionId}");
            _config = TalosServiceConfig.Load(_dataDir);
            var (longTerm, code) = TalosVerifyStore.Load();
            _longTerm = longTerm;
            _longTermCode = TalosVerifyCode.IsValid(code) ? TalosVerifyCode.Normalize(code) : "";
            if (_longTerm && _longTermCode.Length == 0)
            {
                _longTermCode = TalosVerifyCode.Generate();
                SaveVerify(true, _longTermCode);
            }
            _shortCode = TalosVerifyCode.Generate();
            _statusText = "协助已停止";
            TryLoadIdentity();
            var ipc = new TalosServiceIpcServer(this);
            _ipc = ipc;
            ipc.Start(token);
            try
            {
                if (_config.Enabled)
                {
                    var reply = await HandleAsync(new TalosServiceRequest
                    {
                        Op = TalosServiceClient.Ops.Start,
                        Value = "",
                        Flag = _config.AllowPublic,
                        Flag2 = _longTerm ? "keep" : "rotate",
                        Relay = _config.Relay,
                    }, token).ConfigureAwait(false);
                    if (!reply.Ok) AppLog.Write("TalosLink 服务自动开启协助失败：" + reply.Error);
                }
                try { await Task.Delay(Timeout.Infinite, token).ConfigureAwait(false); }
                catch (OperationCanceledException) { }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        }
        finally
        {
            AppLog.Write("TalosLink 服务停止中");
            try { await StopSharingAsync(false).ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write("TalosLink 服务停止共享失败：" + ex.Message); }
            _sessions.Detach(null);
            if (_ipc is { } ipc) await ipc.DisposeAsync().ConfigureAwait(false);
            _sessions.Dispose();
            lock (_sync) { _identity?.Dispose(); _identity = null; }
            AppLog.Write("TalosLink 服务已停止");
            AppLog.Shutdown();
        }
    }

    /// <summary>SCM 会话变化回调：只入队，绝不阻塞服务控制处理器。</summary>
    public void OnSessionChange(int eventType, int sessionId)
    {
        _ = Task.Run(() => _sessions.OnSessionChanged(eventType, sessionId));
    }

    public async Task<TalosServiceReply> HandleAsync(TalosServiceRequest request, CancellationToken token)
    {
        var op = (request.Op ?? "").Trim().ToLowerInvariant();
        if (op == TalosServiceClient.Ops.Status) return new TalosServiceReply { Ok = true, Status = Snapshot() };
        await _opGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            string? error;
            switch (op)
            {
                case TalosServiceClient.Ops.Start: error = StartSharing(request); break;
                case TalosServiceClient.Ops.Stop: error = await StopSharingAsync(true).ConfigureAwait(false); break;
                case TalosServiceClient.Ops.VerifyCode: error = SetVerifyCode(request.Value); break;
                case TalosServiceClient.Ops.VerifyMode: error = SetVerifyMode(request.Flag, request.Value); break;
                case TalosServiceClient.Ops.AllowPublic: error = SetAllowPublic(request.Flag); break;
                case TalosServiceClient.Ops.Relay: error = SetRelay(request.Relay); break;
                case TalosServiceClient.Ops.Clipboard: error = SetClipboard(request.Flag); break;
                case TalosServiceClient.Ops.Downgrade:
                    error = WithServer(server => { server.Downgrade(); return null; });
                    break;
                case TalosServiceClient.Ops.Disconnect:
                    error = WithServer(server => { server.Disconnect(); return null; });
                    break;
                default: error = "未知操作"; break;
            }
            return new TalosServiceReply { Ok = error is null, Error = error ?? "", Status = Snapshot() };
        }
        finally { _opGate.Release(); }
    }

    private string? WithServer(Func<TalosServer, string?> action)
    {
        TalosServer? server;
        lock (_sync) server = _server;
        return server is null ? "协助未开启" : action(server);
    }

    private string? StartSharing(TalosServiceRequest request)
    {
        string shortCode, longTermCode; bool longTerm;
        lock (_sync)
        {
            if (_server is not null) return null;
            shortCode = _shortCode; longTermCode = _longTermCode; longTerm = _longTerm;
        }
        var code = longTerm ? longTermCode : shortCode;
        var requested = TalosVerifyCode.Normalize(request.Value);
        if (TalosVerifyCode.IsValid(requested)) code = requested;
        if (!TalosVerifyCode.IsValid(code)) code = TalosVerifyCode.Generate();
        var rotate = request.Flag2.Equals("keep", StringComparison.OrdinalIgnoreCase) ? false
            : request.Flag2.Equals("rotate", StringComparison.OrdinalIgnoreCase) ? true : !longTerm;
        if (!TryLoadIdentity()) return "设备身份读取失败，请检查服务权限后重试";
        TalosIdentity identity;
        TalosRelaySettings? relay;
        lock (_sync)
        {
            identity = _identity!;
            relay = request.Relay ?? _config.Relay;
        }
        if (relay is { Valid: false }) return "中继设置不完整";
        var connection = new TalosSessionWorkerConnection();
        TalosServer server;
        try
        {
            server = new TalosServer(identity, connection, port: TalosServer.DefaultPort, bind: null, quality: TalosQuality.Auto,
                allowPublic: request.Flag, verifyCode: code, rotateVerifyOnUse: rotate, relay: relay);
        }
        catch (Exception ex) when (ex is SocketException or IOException or InvalidOperationException or ArgumentException
            or CryptographicException or System.Security.Authentication.AuthenticationException)
        {
            AppLog.Write($"TalosLink 服务开启协助失败：{ex.GetType().Name} {ex.Message}");
            return ex is SocketException { SocketErrorCode: SocketError.AddressAlreadyInUse }
                ? "端口 36971 已被占用，请关闭占用程序后重试" : "开启协助失败，请重试";
        }
        server.Status += text => OnServerStatus(server, text);
        server.VerifyCodeChanged += next => OnVerifyCodeChanged(server, next);
        IPAddress advertise;
        try { advertise = PickAdvertiseAddress(); }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException or SocketException) { advertise = IPAddress.Loopback; }
        TalosDiscovery? discovery = null;
        try { discovery = new TalosDiscovery(server.Port, Environment.MachineName, server.AssistCode, advertise); }
        catch (SocketException ex) { AppLog.Write("TalosLink 服务局域网发现启动失败：" + ex.Message); }
        lock (_sync)
        {
            _server = server; _connection = connection; _discovery = discovery;
            if (longTerm) _longTermCode = server.VerifyCode; else _shortCode = server.VerifyCode;
            _config = _config with { Enabled = true, AllowPublic = request.Flag, Relay = relay };
            _statusText = "协助已开启";
        }
        if (longTerm && !string.Equals(server.VerifyCode, longTermCode, StringComparison.Ordinal)) SaveVerify(true, server.VerifyCode);
        SaveConfig();
        _sessions.Attach(connection);
        _sessions.StartReconcile();
        AppLog.Write($"TalosLink 服务开始协助：端口 {server.Port}，允许外网 {server.AllowPublic}，长期验证码 {longTerm}，出口 {advertise}");
        return null;
    }

    private async Task<string?> StopSharingAsync(bool persistDisabled)
    {
        TalosServer? server; TalosSessionWorkerConnection? connection; TalosDiscovery? discovery;
        lock (_sync)
        {
            server = _server; connection = _connection; discovery = _discovery;
            _server = null; _connection = null; _discovery = null;
            _statusText = "协助已停止";
            if (persistDisabled) _config = _config with { Enabled = false };
            if (!_longTerm) _shortCode = TalosVerifyCode.Generate();
        }
        if (connection is not null) _sessions.Detach(connection);
        if (discovery is not null)
        {
            try { await discovery.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write("TalosLink 服务停止局域网发现失败：" + ex.Message); }
        }
        if (server is not null)
        {
            AppLog.Write("TalosLink 服务停止协助");
            try { await server.DisposeAsync().ConfigureAwait(false); }
            catch (Exception ex) when (ex is not OutOfMemoryException) { AppLog.Write("TalosLink 服务停止协助失败：" + ex.Message); }
        }
        if (persistDisabled) SaveConfig();
        return null;
    }

    private void OnServerStatus(TalosServer server, string text)
    {
        lock (_sync) { if (ReferenceEquals(_server, server)) _statusText = text; }
    }

    private void OnVerifyCodeChanged(TalosServer server, string code)
    {
        var normalized = TalosVerifyCode.Normalize(code);
        if (!TalosVerifyCode.IsValid(normalized)) return;
        lock (_sync)
        {
            if (!ReferenceEquals(_server, server)) return;
            if (_longTerm) _longTermCode = normalized; else _shortCode = normalized;
        }
    }

    private string? SetVerifyCode(string value)
    {
        var code = TalosVerifyCode.Normalize(value);
        if (!TalosVerifyCode.IsValid(code)) return "验证码需要是 6 位字母或数字";
        TalosServer? server; bool longTerm;
        lock (_sync)
        {
            if (_longTerm) _longTermCode = code; else _shortCode = code;
            longTerm = _longTerm; server = _server;
        }
        if (longTerm) SaveVerify(true, code);
        if (server is not null)
        {
            try { server.SetVerifyCode(code); }
            catch (ArgumentException ex) { return ex.Message; }
        }
        return null;
    }

    private string? SetVerifyMode(bool longTerm, string value)
    {
        TalosServer? server; string code;
        if (longTerm)
        {
            var requested = TalosVerifyCode.Normalize(value);
            lock (_sync)
            {
                code = TalosVerifyCode.IsValid(requested) ? requested : _longTermCode;
                if (!TalosVerifyCode.IsValid(code)) code = TalosVerifyCode.Generate();
                _longTerm = true; _longTermCode = code; server = _server;
            }
            SaveVerify(true, code);
            if (server is not null)
            {
                // 共享中切换模式：长期用保存的码并关闭一次作废（已连会话不受影响）。
                server.RotateVerifyOnUse = false;
                try { server.SetVerifyCode(code); } catch (ArgumentException) { }
            }
            return null;
        }
        var requestedShort = TalosVerifyCode.Normalize(value);
        lock (_sync)
        {
            _longTerm = false;
            // 界面切回短期模式会同时给出新码；未给出时沿用已有短期码或新生成。
            _shortCode = TalosVerifyCode.IsValid(requestedShort) ? requestedShort
                : TalosVerifyCode.IsValid(_shortCode) ? _shortCode : TalosVerifyCode.Generate();
            code = _shortCode; server = _server;
        }
        // 与界面保存语义一致：关闭长期模式时仅把模式标记落盘，长期码保留供再次启用。
        SaveVerify(false, _longTermCode);
        if (server is not null)
        {
            try { server.SetVerifyCode(code); } catch (ArgumentException) { }
            server.RotateVerifyOnUse = true;
        }
        return null;
    }

    private string? SetAllowPublic(bool allow)
    {
        TalosServer? server;
        lock (_sync)
        {
            _config = _config with { AllowPublic = allow };
            server = _server;
        }
        if (server is not null) server.AllowPublic = allow;
        SaveConfig();
        return null;
    }

    private string? SetRelay(TalosRelaySettings? relay)
    {
        lock (_sync)
        {
            if (_server is not null) return "请先停止协助再修改中继设置";
        }
        if (relay is { Valid: false }) return "中继设置不完整";
        lock (_sync) _config = _config with { Relay = relay };
        SaveConfig();
        return null;
    }

    private string? SetClipboard(bool enabled)
    {
        TalosServer? server;
        lock (_sync) server = _server;
        if (server is null) return "协助未开启";
        server.SetClipboardEnabled(enabled);
        return null;
    }

    /// <summary>当前状态快照：界面轮询用，不接触监听端口之外的任何共享资源。</summary>
    public TalosServiceStatus Snapshot()
    {
        bool retryIdentity;
        lock (_sync) retryIdentity = _identity is null && Environment.TickCount64 >= _identityRetryAt;
        if (retryIdentity) TryLoadIdentity();
        TalosServer? server; TalosSessionWorkerConnection? connection; TalosIdentity? identity;
        bool longTerm, allowPublic; string shortCode, longTermCode, statusText; int workerSession;
        lock (_sync)
        {
            server = _server; connection = _connection; identity = _identity;
            longTerm = _longTerm; allowPublic = _config.AllowPublic;
            shortCode = _shortCode; longTermCode = _longTermCode; statusText = _statusText;
            workerSession = connection?.SessionId ?? 0;
        }
        var desktop = server?.DesktopStatus ?? new TalosDesktopStatus(TalosDesktopState.Recovering, 0, 0, "");
        var performance = server?.Performance;
        return new TalosServiceStatus
        {
            Installed = true,
            Running = true,
            Sharing = server is not null,
            AssistCode = identity?.AssistCode ?? "",
            Fingerprint = identity?.Fingerprint ?? "",
            VerifyCode = server?.VerifyCode ?? (longTerm ? longTermCode : shortCode),
            RotateVerifyOnUse = server?.RotateVerifyOnUse ?? !longTerm,
            LongTermVerify = longTerm,
            Port = server?.Port ?? 0,
            AllowPublic = server?.AllowPublic ?? allowPublic,
            Connected = server?.Connected ?? false,
            HasPeer = server?.HasPeer ?? false,
            RelayReady = server?.RelayReady ?? false,
            ClipboardEnabled = server?.IsClipboardEnabled ?? false,
            Mode = (int)(server?.Mode ?? TalosMode.View),
            StatusText = statusText,
            DesktopState = (int)desktop.State,
            DesktopEpoch = desktop.Epoch,
            DesktopGeneration = desktop.Generation,
            DesktopDetail = desktop.Detail,
            WorkerRunning = connection?.IsRunning ?? false,
            WorkerSessionId = workerSession,
            CodecFallbackReason = server?.CodecFallbackReason ?? "",
            ActiveCodec = (int)(server?.ActiveCodec ?? TalosCodec.Bgra),
            EncoderBackend = server?.EncoderBackend ?? "",
            TargetBitrate = server?.TargetBitrate ?? 0,
            Captured = performance?.Captured ?? 0,
            Sent = performance?.Sent ?? 0,
            Decoded = performance?.Decoded ?? 0,
            Submitted = performance?.Submitted ?? 0,
            Bytes = performance?.Bytes ?? 0,
            TargetFramesPerSecond = performance?.TargetFramesPerSecond ?? 0,
        };
    }

    private bool TryLoadIdentity()
    {
        lock (_sync) if (_identity is not null) return true;
        if (Interlocked.CompareExchange(ref _identityLoading, 1, 0) != 0) return false;
        try
        {
            var identity = TalosIdentity.Load();
            lock (_sync)
            {
                if (_identity is not null) { identity.Dispose(); return true; }
                _identity = identity;
                _identityRetryAt = 0;
                return true;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or CryptographicException
            or UnauthorizedAccessException or FormatException or Win32Exception or PlatformNotSupportedException)
        {
            lock (_sync) _identityRetryAt = Environment.TickCount64 + 5000;
            AppLog.Write($"TalosLink 服务设备身份读取失败：{ex.GetType().Name} {ex.Message}");
            return false;
        }
        finally { Volatile.Write(ref _identityLoading, 0); }
    }

    private static void SaveVerify(bool longTerm, string code)
    {
        if (!TalosVerifyCode.IsValid(code)) return;
        try { TalosVerifyStore.Save(longTerm, code); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or CryptographicException
            or UnauthorizedAccessException or Win32Exception)
        { AppLog.Write($"TalosLink 服务保存验证码设置失败：{ex.GetType().Name} {ex.Message}"); }
    }

    private void SaveConfig()
    {
        TalosServiceConfig config;
        lock (_sync) config = _config;
        config.Save(_dataDir);
    }

    /// <summary>局域网发现通告地址：优先有网关的 IPv4，其次首个非回环 IPv4，无网卡退回回环。</summary>
    private static IPAddress PickAdvertiseAddress()
    {
        IPAddress? candidate = null;
        foreach (var network in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (network.OperationalStatus != OperationalStatus.Up || network.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            var properties = network.GetIPProperties();
            var hasGateway = properties.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
            foreach (var unicast in properties.UnicastAddresses)
            {
                if (unicast.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(unicast.Address)) continue;
                if (hasGateway) return unicast.Address;
                candidate ??= unicast.Address;
            }
        }
        return candidate ?? IPAddress.Loopback;
    }
}

/// <summary>服务持久配置（ProgramData\TalosDesk\taloslink-service.json）：是否开机自动开启协助、允许外网与中继设置。</summary>
internal sealed record TalosServiceConfig
{
    public bool Enabled { get; init; }
    public bool AllowPublic { get; init; }
    public TalosRelaySettings? Relay { get; init; }

    private const string FileName = "taloslink-service.json";

    public static TalosServiceConfig Load(string directory)
    {
        try
        {
            var path = Path.Combine(directory, FileName);
            if (!File.Exists(path)) return new();
            return JsonSerializer.Deserialize<TalosServiceConfig>(File.ReadAllText(path), TalosServiceProtocol.Json) ?? new();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            AppLog.Write("读取 TalosLink 服务配置失败：" + ex.Message);
            return new();
        }
    }

    public void Save(string directory)
    {
        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, FileName);
            var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, TalosServiceProtocol.Json));
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write("保存 TalosLink 服务配置失败：" + ex.Message);
        }
    }
}
