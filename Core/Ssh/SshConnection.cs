using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Net;

namespace TalosDesk.Ssh;

/// <summary>建一条 SSH 会话所需的一切。</summary>
public sealed class SshConnectOptions
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 22;
    public string User { get; init; } = "";
    public string Password { get; init; } = "";

    /// <summary>连路要经过的代理设置。空就是直连。</summary>
    public ProxyRecord? Proxy { get; init; }

    /// <summary>私钥文件路径。给了就先试公钥认证;解析或口令失败不会回退账户密码。</summary>
    public string? KeyPath { get; init; }

    /// <summary>私钥本身带密码时用(PEM 加密格式),与账户密码分离。</summary>
    public string? KeyPassphrase { get; init; }

    /// <summary>兼容旧配置字段;主机密钥策略由 AutoAcceptHostKey 控制。</summary>
    public bool VerifyHostKey { get; init; } = true;

    /// <summary>
    /// 默认自动接受首次密钥并自动替换变化密钥;关闭后 KnownFingerprint/HostKeyAcceptor 走严格确认。
    /// </summary>
    public bool AutoAcceptHostKey { get; init; } = true;

    /// <summary>上次连上时记下的指纹,首次连接为空。</summary>
    public string? KnownFingerprint { get; init; }

    /// <summary>严格模式下有界面的连接用来确认未知/变化指纹;无 UI 的调用方默认不提供。</summary>
    public Func<HostKeyVerification, bool>? HostKeyAcceptor { get; init; }

    public int Cols { get; init; } = 80;
    public int Rows { get; init; } = 24;
    public TimeSpan Timeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>终端会话探活间隔;0 或负数关闭探活。</summary>
    public TimeSpan KeepAlive { get; init; } = TimeSpan.FromSeconds(30);
}

/// <summary>只用一把指定的私钥试登录的结果。</summary>
public enum SshKeyProbeOutcome
{
    /// <summary>服务端接受了这把密钥。</summary>
    Accepted,

    /// <summary>服务端提供了公钥认证,但拒绝了这把密钥。</summary>
    Rejected,

    /// <summary>服务端没有广告公钥认证。</summary>
    PublicKeyNotOffered,

    /// <summary>服务端允许免认证,无法据此判断这把密钥。</summary>
    AuthNotRequired,
}

/// <summary>试登录结果。失败只用枚举区分,展示文案留给界面本地化。</summary>
public sealed record SshKeyProbeResult(
    SshKeyProbeOutcome Outcome,
    string HostKeyFingerprint,
    string[] Methods);

/// <summary>
/// 一条已认证的 SSH 连接:一个 session 通道 + 远端 shell。
///
/// 认证只支持密码类 —— 网络设备的 AAA 基本都是密码或 keyboard-interactive,
/// 后者在华为/Cisco 上很常见(登录时先给个提示再问密码),所以密码被拒时自动降级。
/// </summary>
public sealed class SshConnection : IDisposable
{
    private const uint ChannelId = 1;
    private const uint LocalWindowSize = 2 * 1024 * 1024;
    private const uint LocalMaxPacket = 32 * 1024;

    private readonly SshTransport _transport;
    private readonly HostLink _link;
    private readonly Action<byte[]> _output;
    private readonly Action<string>? _log;
    private readonly object _windowLock = new();
    private readonly object _outQueueLock = new();
    private readonly Queue<OutboundItem> _outQueue = new();
    private readonly Thread _reader;
    private readonly Thread _writer;
    private readonly TimeSpan _keepAlive;
    private Thread? _heartbeat;
    private int _started;
    private int _finishStarted;

    /// <summary>最近一次从对端收到消息的时刻(Environment.TickCount64)。</summary>
    private long _lastReceivedTicks = Environment.TickCount64;

    /// <summary>已经发了一次探活还没回:这期间不重复发。</summary>
    private int _probePending;

    /// <summary>本地探活判定的死因;非空表示连接是被心跳超时切断的。</summary>
    private volatile string? _closeReason;

    private long _remoteWindow;
    private uint _remoteMaxPacket = 32768;
    private uint _localWindowLeft = LocalWindowSize;
    private uint _remoteChannel;

    /// <summary>
    /// 通道是否已经打开。不能用 _remoteChannel == 0 判断:对端第一个通道号就是 0,
    /// 那样 window-change 会被当成“通道还没开”全部丢掉。
    /// </summary>
    private bool _channelOpen;
    private volatile bool _closed;
    private int _resourcesClosed;
    private int _disposeStarted;
    private int _exitCode = -1;

    /// <summary>要么走普通 channel data(受窗口约束),要么走直接控制帧(如 window-change,由写线程发)。</summary>
    private sealed record OutboundItem(byte[]? Data, byte[]? ControlPayload);

    public SshHostKey? HostKey => _transport.HostKey;

    public string? HostKeyFingerprint => _transport.HostKey?.FingerprintSha256;

    /// <summary>本次握手已验证并绑定的端点身份。</summary>
    public EndpointIdentity Endpoint => _transport.Endpoint
        ?? throw new InvalidOperationException("SSH 端点尚未完成主机密钥验证");

    public string Negotiated =>
        $"kex={_transport.KexAlgorithm} hostkey={_transport.HostKeyAlgorithm} " +
        $"c2s={_transport.CipherClientToServer}/{_transport.MacClientToServer} " +
        $"s2c={_transport.CipherServerToClient}/{_transport.MacServerToClient}";

    /// <summary>远端会话结束,参数为退出码(拿不到时为 -1)。</summary>
    public event Action<int>? Closed;

    /// <summary>被本地探活判定为死链时的原因;普通断开为空。</summary>
    public string? CloseReason => _closeReason;

    private SshConnection(HostLink link, SshTransport transport, Action<byte[]> output, Action<string>? log, TimeSpan keepAlive)
    {
        _link = link;
        _transport = transport;
        _output = output;
        _log = log;
        _keepAlive = keepAlive;
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = "ssh-reader" };
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = "ssh-writer" };
    }

    /// <summary>连接 → 握手 → 认证 → 开通道起 shell。全部同步,调用方自己在后台线程跑。</summary>
    public static SshConnection Open(SshConnectOptions options, Action<byte[]> output, Action<string>? log = null,
        CancellationToken token = default)
    {
        var connection = OpenCore(options, output, log, token);
        connection.Start();
        return connection;
    }

    /// <summary>握手完成后先不启动读循环,让会话层先发布认证状态并订阅关闭事件。</summary>
    internal static SshConnection OpenDeferred(SshConnectOptions options, Action<byte[]> output, Action<string>? log,
        CancellationToken token = default) => OpenCore(options, output, log, token);

    private static SshConnection OpenCore(SshConnectOptions options, Action<byte[]> output, Action<string>? log,
        CancellationToken token)
    {
        var (link, transport) = ConnectAuthenticated(options, output, log, token);
        SshConnection? connection = null;

        try
        {
            connection = new SshConnection(link, transport, output, log, options.KeepAlive);
            using var shellBudget = CancellationTokenSource.CreateLinkedTokenSource(token);
            shellBudget.CancelAfter(options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15));
            var sw = Stopwatch.StartNew();
            connection.OpenShell(options.Cols, options.Rows, shellBudget.Token);
            log?.Invoke($"[ssh-timing] channel+pty+shell={sw.ElapsedMilliseconds}ms");
            return connection;
        }
        catch
        {
            // connection 非空时其 Dispose 会连同 _transport/_link 一起释放;为空则此处直接兜底。
            connection?.Dispose();
            if (connection is null)
            {
                transport.Dispose();
                link.Dispose();
            }
            throw;
        }
    }

    internal void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) != 0 || _closed)
            return;
        Volatile.Write(ref _lastReceivedTicks, Environment.TickCount64);
        _reader.Start();
        _writer.Start();

        if (_keepAlive > TimeSpan.Zero)
        {
            _heartbeat = new Thread(() => HeartbeatLoop(_keepAlive))
            {
                IsBackground = true,
                Name = "ssh-heartbeat",
            };
            _heartbeat.Start();
        }
    }

    /// <summary>
    /// 建 TCP、握手、认主机密钥、认证 —— 到“可以开通道”为止。
    /// SFTP 用的是另一条独立连接(一个传输层只能有一个读循环),所以这段抽出来共用。
    /// </summary>
    internal static (HostLink Link, SshTransport Transport) ConnectAuthenticated(
        SshConnectOptions options, Action<byte[]> output, Action<string>? log, CancellationToken token = default)
    {
        var attempts = KexAttempts();
        var callerToken = token;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15));
        token = budget.Token;

        // 重连不能把建连延迟变成无界量:整个"建立到可认证"的过程(含全部重试)
        // 共用一份时间预算,超了就直接把问题交回调用方。否则链路持续异常时,
        // 用户看到的是"点了连接要等很久才报错",这比直接报错更难用。
        var deadline = Stopwatch.StartNew();
        SshKexIntegrityException? previous = null;

        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return ConnectOnce(options, output, log, token, budget);
            }
            catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
            {
                var limit = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15);
                throw new SshException($"连接 {options.Host}:{options.Port} 超时({limit.TotalSeconds:0} 秒)");
            }
            catch (SshKexIntegrityException ex)
            {
                // 只对"KEX 明文被改写"重连:这类失败在中间设备上就是间歇的,立刻重连才有效,
                // 等一段时间再试只是把同一个概率重新掷一遍。
                //
                // 但重连前必须证明主机密钥没变 —— 换了就是真的被替换,重试会把它糊过去。
                if (previous is not null &&
                    !string.Equals(previous.HostKeyFingerprint, ex.HostKeyFingerprint, StringComparison.Ordinal))
                {
                    throw new SshException(
                        $"重连时主机密钥指纹发生变化({previous.HostKeyFingerprint} → {ex.HostKeyFingerprint}),已中止。" +
                        "这不像链路抖动,请核对设备身份。", ex);
                }

                var outOfAttempts = attempt >= attempts;
                var outOfTime = deadline.Elapsed >= (options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15));
                if (outOfAttempts || outOfTime)
                    throw ExplainKexFailure(ex, attempt, attempts, outOfTime, options.Host);

                previous = ex;
                log?.Invoke(
                    $"[kex] 第 {attempt} 次握手被链路改写(签名校验失败,主机密钥未变),立即重连 " +
                    $"({attempt + 1}/{attempts}) —— 与密码无关");
            }
        }
    }

    /// <summary>
    /// 只用指定的这一把私钥走握手 + 公钥认证,不开 shell、不回退账户密码、
    /// 也不探测 ssh-agent。网络、主机密钥或私钥解析错误直接抛,密钥被拒返回结果。
    /// </summary>
    public static SshKeyProbeResult ProbePublicKey(SshConnectOptions options, Action<string>? log = null,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(options.KeyPath))
            throw new SshException("没有指定私钥文件");

        var callerToken = token;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var limit = options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15);
        budget.CancelAfter(limit);
        token = budget.Token;

        HostLink? link = null;
        SshTransport? transport = null;
        try
        {
            link = ProxyConnector.Connect(options, log, token);
            transport = new SshTransport(link.Stream) { Log = log };
            transport.Handshake(token);
            var hostKey = transport.HostKey ?? throw new SshException("服务端没有提供主机密钥");
            transport.Endpoint = HostKeyVerifier.Verify(options, hostKey);
            var fingerprint = transport.Endpoint.HostKeyFingerprint;

            transport.WriteMessage(new SshWriter().Byte(5).String("ssh-userauth").ToArray(), token);
            var reply = transport.ReadMessage(token);
            if (reply.Length == 0 || reply[0] != 6)
                throw new SshException($"服务端拒绝用户认证服务(消息 {reply[0]})");

            var methods = AskMethods(transport, options.User, static _ => { }, token);
            if (methods is null)
                return new SshKeyProbeResult(SshKeyProbeOutcome.AuthNotRequired, fingerprint, []);

            if (Array.IndexOf(methods, "publickey") < 0)
                return new SshKeyProbeResult(SshKeyProbeOutcome.PublicKeyNotOffered, fingerprint, methods);

            var key = LoadKey(options, log) ?? throw new SshException("没有指定私钥文件");
            return TryPublicKey(transport, options.User, key, static _ => { }, log, token)
                ? new SshKeyProbeResult(SshKeyProbeOutcome.Accepted, fingerprint, methods)
                : new SshKeyProbeResult(SshKeyProbeOutcome.Rejected, fingerprint, methods);
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            throw new SshException($"连接 {options.Host}:{options.Port} 超时({limit.TotalSeconds:0} 秒)");
        }
        finally
        {
            transport?.Dispose();
            link?.Dispose();
        }
    }

    /// <summary>
    /// 重试用尽仍失败时,不要再抛一句"可能是中间人"了事 —— 这个现象有明确的处置动作,
    /// 直接把结论和可执行建议交给调用方。
    /// </summary>
    private static SshException ExplainKexFailure(
        SshKexIntegrityException ex, int attempts, int budgetedAttempts, bool outOfTime, string host)
    {
        var reason = outOfTime ? "超出建连时间预算" : $"已尝试 {attempts}/{budgetedAttempts} 次";

        // "关掉代理"和"代理不再接管流量"是两件事:界面退了、Core/Helper 服务还在跑的情况很常见,
        // 用户会以为已经排除。这里直接查进程,把猜测变成指认。
        var proxy = DetectLocalProxy();
        var advice = proxy is null
            ? "处置:关闭本机代理软件,或把目标 IP 加入直连规则后重试;若必须走代理,换一个不会改写 SSH 的节点。"
            : $"检测到本机代理进程 {proxy} 仍在运行 —— 关界面不等于解除接管(代理内核常驻并持有流量过滤器)," +
              $"请从托盘完全退出或结束该进程,或把 {host} 加入直连规则后再试。";

        return new SshException(
            $"SSH 握手中断:{reason}。{ex.Message}\n" +
            "主机密钥指纹在多次尝试中保持一致,说明不是设备被替换 —— 但签名不匹配只代表双方算出的交换哈希不同:" +
            "既可能是 KEX 明文段(V_C/V_S/I_C/I_S,该阶段无完整性保护)被链路中继改写,也可能是客户端 KEX 编码有误。\n" +
            "排查建议:先用系统 OpenSSH(ssh -o PreferredAuthentications=none 目标主机)同时刻连几次做对照," +
            "它能通而本客户端不通就该查客户端实现,两者都不通才是链路问题。\n" + advice, ex);
    }

    /// <summary>本机上仍在运行的常见代理内核/前端。仅用于失败时给出可操作的提示,不参与任何连接决策。</summary>
    private static string? DetectLocalProxy()
    {
        string[] hints =
        [
            "flclash", "clash", "mihomo", "v2ray", "xray", "sing-box", "netch", "shadowsocks", "trojan",
        ];

        try
        {
            foreach (var process in Process.GetProcesses())
            {
                using (process)
                {
                    foreach (var hint in hints)
                    {
                        if (process.ProcessName.Contains(hint, StringComparison.OrdinalIgnoreCase))
                            return process.ProcessName;
                    }
                }
            }
        }
        catch (Exception)
        {
            // 进程枚举失败(权限/退出竞争)不该影响建连路径,静默放弃提示。
        }

        return null;
    }

    /// <summary>
    /// KEX 完整性失败后的尝试次数(含首次)。默认 2 次:只重试一次 —— 足够覆盖间歇性改写,
    /// 又不会让建连变成连续重连的抖动源。TALOS_SSH_KEX_RETRY=0 关闭重试(严格模式,任何异常都直接暴露)。
    /// </summary>
    private static int KexAttempts() =>
        int.TryParse(Environment.GetEnvironmentVariable("TALOS_SSH_KEX_RETRY"), out var extra) && extra >= 0
            ? Math.Min(extra, 4) + 1
            : 2;

    private static (HostLink Link, SshTransport Transport) ConnectOnce(
        SshConnectOptions options, Action<byte[]> output, Action<string>? log, CancellationToken token,
        CancellationTokenSource budget)
    {
        // 建连本身交给 ProxyConnector:直连、SOCKS5、HTTP CONNECT、跳板机都是从这里拿到一条流。
        var sw = Stopwatch.StartNew();
        var link = ProxyConnector.Connect(options, log, token);
        var tcpMs = sw.ElapsedMilliseconds;
        if (link.Route != "直连")
            log?.Invoke($"[proxy] {link.Route}");

        var transport = new SshTransport(link.Stream) { Log = log };
        try
        {
            transport.Handshake(token);
            var handshakeMs = sw.ElapsedMilliseconds;

            var hostKey = transport.HostKey ?? throw new SshException("服务端没有提供主机密钥");
            var verifyStarted = Stopwatch.GetTimestamp();
            // 人工核对指纹弹窗可能停留较久:弹窗期间暂停建连倒计时,确认后重新给足认证预算。
            budget.CancelAfter(Timeout.InfiniteTimeSpan);
            try
            {
                transport.Endpoint = HostKeyVerifier.Verify(options, hostKey);
            }
            finally
            {
                budget.CancelAfter(options.Timeout > TimeSpan.Zero ? options.Timeout : TimeSpan.FromSeconds(15));
            }
            log?.Invoke($"[ssh-timing] hostkey={Stopwatch.GetElapsedTime(verifyStarted).TotalMilliseconds:F0}ms");

            var authStarted = Stopwatch.GetTimestamp();
            Authenticate(transport, options, output, log, token);
            log?.Invoke($"[ssh-timing] transport={tcpMs}ms handshake={handshakeMs - tcpMs}ms auth={Stopwatch.GetElapsedTime(authStarted).TotalMilliseconds:F0}ms");
            return (link, transport);
        }
        catch
        {
            transport.Dispose();
            link.Dispose();
            throw;
        }
    }

    // ---- 认证 ----

    internal static void Authenticate(SshTransport transport, SshConnectOptions options, Action<byte[]> output,
        Action<string>? log, CancellationToken token = default) =>
        Authenticate(transport, options, output, log, token, null);

    internal static void Authenticate(SshTransport transport, SshConnectOptions options, Action<byte[]> output,
        Action<string>? log, CancellationToken token, string? sshDirectory)
    {
        var user = options.User;
        var password = options.Password;

        transport.WriteMessage(new SshWriter().Byte(5).String("ssh-userauth").ToArray(), token);
        var reply = transport.ReadMessage(token);
        if (reply.Length == 0 || reply[0] != 6)
            throw new SshException($"服务端拒绝用户认证服务(消息 {reply[0]})");

        // 先用 none 问服务端支持哪些方式(标准客户端的做法)。
        // 老设备(Comware 等)的认证状态机可以被它不支持的 publickey 探测卡住:
        // 探测被拒之后,同一连接上再发正确密码也一律拒 —— 真机上踩过。
        // 只试服务端真正提供的方式,不支持 publickey 就碰都不碰。
        var methods = AskMethods(transport, user, output, token);
        if (methods is null)
            return; // none 直接过了(免认证设备)

        // 有私钥就先走公钥:公钥能过就不必把密码发出去。
        if (Array.IndexOf(methods, "publickey") >= 0)
        {
            var key = LoadKey(options, log);
            if (key is not null && TryPublicKey(transport, user, key, output, log, token))
                return;

            // 有密码就不顺带试 ssh-agent:WAN 链路上每把密钥的探测都是一个 RTT
            // 加服务端一次公钥核验,而用户已经给了这台设备的明确凭据,密码就是意图路径。
            // 没密码时才回落到 agent(标准客户端行为)。
            if (string.IsNullOrEmpty(password))
            {
                if (TryAgentKeys(transport, user, output, log, token))
                    return;
            }
            else
            {
                log?.Invoke("已有密码,跳过 ssh-agent 公钥探测");
            }
        }

        // password 与 keyboard-interactive 提交的是同一串密码,只是通道不同。
        // 服务端两种都提供时只走 password 一条路:被拒就是结论,不换通道重试(见下方 51 分支)。
        var triedKeyboard = false;
        var triedPassword = false;
        var triedKeyFallback = false;
        if (Array.IndexOf(methods, "password") >= 0)
        {
            triedPassword = true;
            transport.WriteMessage(new SshWriter()
                .Byte(50)
                .String(user)
                .String("ssh-connection")
                .String("password")
                .Bool(false)
                .String(password)
                .ToArray(), token);
        }
        else if (Array.IndexOf(methods, "keyboard-interactive") >= 0)
        {
            triedKeyboard = true;
            transport.WriteMessage(new SshWriter()
                .Byte(50)
                .String(user)
                .String("ssh-connection")
                .String("keyboard-interactive")
                .String("")
                .String("")
                .ToArray(), token);
        }
        else
        {
            throw new SshException(
                methods.Length == 0
                    ? "认证失败,服务端没有给出可用的认证方式"
                    : $"认证失败,服务端可接受的方式: {string.Join(", ", methods)}");
        }

        while (true)
        {
            var message = transport.ReadMessage(token);
            if (message.Length == 0)
                continue;

            switch (message[0])
            {
                case 52: // USERAUTH_SUCCESS
                    return;

                case 53: // USERAUTH_BANNER
                {
                    var reader = new SshReader(message, 1);
                    var banner = reader.Text();
                    if (banner.Length > 0)
                        output(Encoding.UTF8.GetBytes(banner.Replace("\n", "\r\n") + "\r\n"));
                    break;
                }

                case 60: // USERAUTH_INFO_REQUEST:keyboard-interactive 的追问
                    AnswerPrompts(transport, message, password, output, token);
                    break;

                case 51: // USERAUTH_FAILURE
                {
                    var failureReader = new SshReader(message, 1);
                    var next = failureReader.NameList();
                    var partialSuccess = failureReader.Bool();
                    // 密码被拒后不换通道重试。同一串密码再走 keyboard-interactive 几乎不会翻盘,
                    // 设备那边却实打实多记一次认证失败 —— 华为 USG 这类设备有失败计数与锁定策略,
                    // 一条连接双次尝试,几次重连就把账号锁死;锁定期内连正确密码也一律拒,
                    // 在客户端看来与"密码错"完全同形(真机 USG 上踩过)。
                    // 只有服务端把 password 从可用方式里撤掉、只剩交互式认证时才换。
                    if (!triedKeyboard
                        && Array.IndexOf(next, "keyboard-interactive") >= 0
                        && Array.IndexOf(next, "password") < 0)
                    {
                        triedKeyboard = true;
                        log?.Invoke("服务端只剩 keyboard-interactive,改用交互式认证");
                        transport.WriteMessage(new SshWriter()
                            .Byte(50)
                            .String(user)
                            .String("ssh-connection")
                            .String("keyboard-interactive")
                            .String("")
                            .String("")
                            .ToArray(), token);
                        break;
                    }

                    // 密码被拒后不换通道重试密码,但若服务端仍提供 publickey,在同一加密连接上补试自研公钥链
                    // (ssh-agent + 标准默认私钥文件)。公钥回退放在密码之后而非之前,是为了同时保住两件事:
                    // 1) 正常密码首登零额外往返;2) 首次密码之前不做 publickey 探测,避开 Comware 老设备状态机被毒化的坑。
                    // 公钥认证不提交密码,不会新增密码失败计数;多因素 partialSuccess 或已走过交互认证时不做此回退。
                    if (!partialSuccess && triedPassword && !triedKeyboard && !triedKeyFallback
                        && Array.IndexOf(next, "publickey") >= 0)
                    {
                        triedKeyFallback = true;
                        if (TryPublicKeyFallback(transport, user, options.KeyPath, sshDirectory, output, log, token))
                            return;
                    }

                    throw new SshException(
                        next.Length == 0
                            ? "认证失败,服务端没有给出可用的认证方式"
                            : partialSuccess
                                ? $"认证失败(前序认证因素已通过,服务端要求继续完成多因素认证),剩余可接受的方式: {string.Join(", ", next)}"
                                : $"认证失败,服务端可接受的方式: {string.Join(", ", next)}");
                }

                default:
                    log?.Invoke($"认证阶段忽略消息类型 {message[0]}");
                    break;
            }
        }
    }

    /// <summary>
    /// none 探测:拿服务端可继续的认证方式清单。回 52 表示免认证直接过(返回 null)。
    /// 路上的横幅先打出来,别吞了设备的登录公告。
    /// </summary>
    private static string[]? AskMethods(SshTransport transport, string user, Action<byte[]> output,
        CancellationToken token)
    {
        transport.WriteMessage(new SshWriter()
            .Byte(50)
            .String(user)
            .String("ssh-connection")
            .String("none")
            .ToArray(), token);

        while (true)
        {
            var message = transport.ReadMessage(token);
            if (message.Length == 0)
                continue;

            switch (message[0])
            {
                case 52:
                    return null;
                case 53:
                {
                    var banner = new SshReader(message, 1).Text();
                    if (banner.Length > 0)
                        output(Encoding.UTF8.GetBytes(banner.Replace("\n", "\r\n") + "\r\n"));
                    break;
                }
                case 51:
                    return new SshReader(message, 1).NameList();
                default:
                    throw new SshException($"认证探测收到意外消息 {message[0]}");
            }
        }
    }

    /// <summary>读私钥。解析、格式或口令失败必须显式报错,不能偷偷改用账户密码。</summary>
    private static ISshSigningKey? LoadKey(SshConnectOptions options, Action<string>? log)
    {
        if (string.IsNullOrWhiteSpace(options.KeyPath))
            return null;

        try
        {
            var key = SshPrivateKey.Load(options.KeyPath, options.KeyPassphrase ?? "");
            log?.Invoke($"使用私钥 {key.Summary} {options.KeyPath}");
            return key;
        }
        catch (SshException ex)
        {
            throw new SshException($"私钥解析失败或口令不正确: {ex.Message}", ex);
        }
    }

    /// <summary>
    /// 公钥认证:先发不带签名的探测包(RFC 4252 允许),服务端回 PK_OK 再补签名。
    /// 返回 false 表示服务端拒绝这把已正确解析的密钥,调用方可按明确凭据策略接着试密码。
    /// </summary>
    private static bool TryPublicKey(SshTransport transport, string user, ISshSigningKey key,
        Action<byte[]> output, Action<string>? log, CancellationToken token)
    {
        // RSA 公钥 blob 始终以 "ssh-rsa" 开头,签名算法名可按服务端 EXT_INFO 的 server-sig-algs 协商。
        var algName = key.Algorithm;
        if (key is SshPrivateKey { IsRsa: true } && transport.ServerSigAlgs is { Length: > 0 } sigAlgs)
        {
            var chosen = new[] { "rsa-sha2-512", "rsa-sha2-256", "ssh-rsa" }
                .FirstOrDefault(sigAlgs.Contains);
            if (chosen is null)
            {
                log?.Invoke($"服务端 RSA 签名算法({string.Join(",", sigAlgs)})与客户端不支持交集");
                return false;
            }
            algName = chosen;
        }

        transport.WriteMessage(new SshWriter()
            .Byte(50)
            .String(user)
            .String("ssh-connection")
            .String("publickey")
            .Bool(false)
            .String(algName)
            .String(key.PublicBlob)
            .ToArray(), token);

        var answer = WaitForAuthReply(transport, output, token);
        if (answer[0] == 52)
            return true;

        if (answer[0] != 60)
        {
            log?.Invoke($"公钥认证没被接受(消息 {answer[0]})");
            return false;
        }

        // PK_OK(60) 与 keyboard-interactive 的 INFO_REQUEST 同为 60,必须核对回显的算法与公钥 blob。
        string pkAlg;
        byte[] pkBlob;
        try
        {
            var pkReader = new SshReader(answer, 1);
            pkAlg = pkReader.Text();
            pkBlob = pkReader.String();
        }
        catch (InvalidDataException)
        {
            log?.Invoke("服务端返回的 PK_OK 报文不完整,已忽略");
            return false;
        }

        var blobType = new SshReader(key.PublicBlob).Text();
        if (!pkBlob.SequenceEqual(key.PublicBlob) || (pkAlg != algName && pkAlg != blobType))
        {
            log?.Invoke($"服务端 PK_OK 回显的算法或公钥与请求不符({pkAlg}),已中止本次公钥尝试");
            return false;
        }

        // PK_OK 核对通过:补齐签名再发一次。签的是「会话 ID + 这条请求本身」(签名之前的形态)。
        var signed = new SshWriter()
            .String(transport.SessionId)
            .Byte(50)
            .String(user)
            .String("ssh-connection")
            .String("publickey")
            .Bool(true)
            .String(algName)
            .String(key.PublicBlob)
            .ToArray();

        var signature = key is SshPrivateKey privateKey
            ? privateKey.SignWithAlgorithm(signed, algName)
            : key.Sign(signed);

        transport.WriteMessage(new SshWriter()
            .Byte(50)
            .String(user)
            .String("ssh-connection")
            .String("publickey")
            .Bool(true)
            .String(algName)
            .String(key.PublicBlob)
            .String(signature)
            .ToArray(), token);

        var final = WaitForAuthReply(transport, output, token);
        if (final[0] == 52)
            return true;

        log?.Invoke($"公钥认证被拒(消息 {final[0]})");
        return false;
    }

    /// <summary>
    /// 遍历 ssh-agent 里已加载的公钥逐个尝试 publickey 认证,命中(服务端已授权该公钥)即返回 true。
    /// agent 不可用、没有密钥或全部被拒则返回 false,调用方继续走密码(标准客户端行为)。
    /// </summary>
    private static bool TryAgentKeys(SshTransport transport, string user, Action<byte[]> output,
        Action<string>? log, CancellationToken token)
    {
        using var agent = SshAgentClient.TryOpen(log);
        if (agent is null)
            return false;

        List<(byte[] Blob, string Comment)> identities;
        try
        {
            identities = agent.ListIdentities();
        }
        catch (Exception ex)
        {
            log?.Invoke($"ssh-agent 列举身份失败:{ex.Message}");
            return false;
        }

        if (identities.Count == 0)
        {
            log?.Invoke("ssh-agent 里没有已加载的密钥");
            return false;
        }

        foreach (var (blob, comment) in identities)
        {
            if (!SshAgentKey.IsSupported(blob))
            {
                log?.Invoke("跳过 ssh-agent 中尚不支持的密钥类型");
                continue;
            }

            var key = new SshAgentKey(agent, blob, comment);
            try
            {
                if (TryPublicKey(transport, user, key, output, log, token))
                {
                    log?.Invoke($"通过 ssh-agent 公钥认证:{key.Summary}");
                    return true;
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"ssh-agent 密钥认证出错({key.Summary}):{ex.Message}");
            }
        }

        return false;
    }

    /// <summary>
    /// 密码被拒后的公钥回退:先试 ssh-agent 已解锁的身份,再按 OpenSSH 默认 identityfile 顺序试
    /// ~/.ssh 下的无口令私钥文件。带口令私钥没有口令时不向用户弹窗,记录原因后跳过。
    /// </summary>
    private static bool TryPublicKeyFallback(SshTransport transport, string user, string? explicitKeyPath,
        string? sshDirectory, Action<byte[]> output, Action<string>? log, CancellationToken token)
    {
        if (TryAgentKeys(transport, user, output, log, token))
            return true;

        var dir = sshDirectory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh");
        if (string.IsNullOrWhiteSpace(dir))
            return false;

        log?.Invoke("密码未被接受,尝试标准默认私钥文件做公钥回退");
        foreach (var name in new[] { "id_rsa", "id_ecdsa", "id_ed25519" })
        {
            var path = Path.Combine(dir, name);
            if (!File.Exists(path))
                continue;

            // 显式指定过的 KeyPath 若就是默认文件,前面已经试过一次,不重复消耗一次探测往返。
            if (!string.IsNullOrWhiteSpace(explicitKeyPath)
                && string.Equals(Path.GetFullPath(explicitKeyPath), path, StringComparison.OrdinalIgnoreCase))
                continue;

            SshPrivateKey key;
            try
            {
                key = SshPrivateKey.Load(path, "");
            }
            catch (Exception ex) when (ex is SshException or IOException or UnauthorizedAccessException
                or FormatException or System.Security.Cryptography.CryptographicException)
            {
                log?.Invoke($"跳过默认私钥 {name}: {ex.Message}");
                continue;
            }

            if (TryPublicKey(transport, user, key, output, log, token))
            {
                log?.Invoke($"通过默认私钥公钥认证:{name} ({key.Summary})");
                return true;
            }
        }

        return false;
    }

    /// <summary>等一条认证结论,路上遇到的服务器横幅先打出来。</summary>
    private static byte[] WaitForAuthReply(SshTransport transport, Action<byte[]> output, CancellationToken token)
    {
        while (true)
        {
            var message = transport.ReadMessage(token);
            if (message.Length == 0)
                continue;

            if (message[0] != 53)
                return message;

            var banner = new SshReader(message, 1).Text();
            if (banner.Length > 0)
                output(Encoding.UTF8.GetBytes(banner.Replace("\n", "\r\n") + "\r\n"));
        }
    }

    private static void AnswerPrompts(SshTransport transport, byte[] message, string password,
        Action<byte[]> output, CancellationToken token)
    {
        var reader = new SshReader(message, 1);
        reader.Text();                     // 名称
        var instruction = reader.Text();   // 说明文字,例如 "Password:"
        reader.Text();                     // 语言
        var count = reader.UInt32();
        if (count > 16)
            throw new SshException($"服务端一次问了 {count} 个问题,超出预期");

        if (instruction.Length > 0)
            output(Encoding.UTF8.GetBytes(instruction.Replace("\n", "\r\n") + "\r\n"));

        var prompts = new (string Prompt, bool Echo)[count];
        for (var i = 0; i < count; i++)
        {
            prompts[i] = (reader.Text(), reader.Bool());
        }

        var writer = new SshWriter().Byte(61).UInt32(count);
        foreach (var (prompt, echo) in prompts)
        {
            var isPasswordPrompt = !echo
                || prompt.Contains("password", StringComparison.OrdinalIgnoreCase)
                || prompt.Contains("passphrase", StringComparison.OrdinalIgnoreCase)
                || prompt.Contains("密码");
            if (!isPasswordPrompt && prompt.Trim().Length > 0)
                throw new SshException($"服务端要求交互式回答({prompt.Trim()}),当前自动模式仅支持填写密码(不支持 OTP/二次确认提示)");

            writer.String(password);
        }
        transport.WriteMessage(writer.ToArray(), token);
    }

    // ---- 通道 ----

    private void OpenShell(int cols, int rows, CancellationToken token)
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(90)
            .String("session")
            .UInt32(ChannelId)
            .UInt32(LocalWindowSize)
            .UInt32(LocalMaxPacket)
            .ToArray(), token);

        while (true)
        {
            var message = _transport.ReadMessage(token);
            switch (message[0])
            {
                case 91: // OPEN_CONFIRMATION
                {
                    var reader = new SshReader(message, 1);
                    if (reader.UInt32() != ChannelId)
                        break;
                    _remoteChannel = reader.UInt32();
                    _remoteWindow = reader.UInt32();
                    var maxPacket = reader.UInt32();
                    _remoteMaxPacket = maxPacket is > 0 and <= 1024 * 1024 ? maxPacket : 32768;
                    _localWindowLeft = LocalWindowSize;
                    _channelOpen = true;
                    RequestPty(cols, rows, token);
                    RequestShell(token);
                    // pty-req 与 shell 连着发、再一起等两条回复:服务端按序处理通道请求,
                    // 回复也按序回来。比"等 pty 成功再发 shell"省一个 RTT(OpenSSH 同样做法)。
                    WaitRequestReply("pty-req", token);
                    WaitRequestReply("shell", token);
                    return;
                }

                case 92: // OPEN_FAILURE
                {
                    var reader = new SshReader(message, 1);
                    reader.UInt32();
                    var reason = reader.UInt32();
                    var description = reader.Text();
                    throw new SshException($"服务端拒绝打开会话通道: {description}(原因码 {reason})");
                }

                default:
                    HandleSessionMessage(message);
                    break;
            }
        }
    }

    private void RequestPty(int cols, int rows, CancellationToken token)
    {
        // modes 只放一个 TTY_OP_END —— 老设备对多余的 opcode 并不宽容。
        _transport.WriteMessage(new SshWriter()
            .Byte(98)
            .UInt32(_remoteChannel)
            .String("pty-req")
            .Bool(true)
            .String("xterm-256color")
            .UInt32((uint)Math.Clamp(cols, 1, 1000))
            .UInt32((uint)Math.Clamp(rows, 1, 1000))
            .UInt32(0)
            .UInt32(0)
            .String(new byte[] { 0 })
            .ToArray(), token);
    }

    private void RequestShell(CancellationToken token)
    {
        _transport.WriteMessage(new SshWriter()
            .Byte(98)
            .UInt32(_remoteChannel)
            .String("shell")
            .Bool(true)
            .ToArray(), token);
    }

    private void WaitRequestReply(string what, CancellationToken token)
    {
        while (true)
        {
            var message = _transport.ReadMessage(token);
            switch (message[0])
            {
                case 99: // CHANNEL_SUCCESS
                    return;
                case 100: // CHANNEL_FAILURE
                    throw new SshException($"服务端拒绝了 {what} 请求");
                case 94:
                case 95:
                case 93:
                case 96:
                case 97:
                case 98:
                    HandleSessionMessage(message);
                    if (message[0] == 97)
                        throw new SshException($"服务端在 {what} 阶段关闭了通道");
                    break;
                default:
                    break;
            }
        }
    }

    // ---- 收发 ----

    /// <summary>
    /// 把要发的东西排进队列就返回。真正的写由写线程做 —— 对端窗口一时不够时要在那里等,
    /// 绝不能把 UI 线程卡住,更不能把用户敲的字丢掉(丢了就找不回来)。
    /// </summary>
    public void Send(byte[] data)
    {
        if (data.Length == 0 || _closed)
            return;

        lock (_outQueueLock)
        {
            if (_closed)
                return;
            _outQueue.Enqueue(new OutboundItem(data, null));
            Monitor.Pulse(_outQueueLock);
        }
    }

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                OutboundItem item;
                lock (_outQueueLock)
                {
                    while (_outQueue.Count == 0 && !_closed)
                        Monitor.Wait(_outQueueLock);
                    if (_outQueue.Count == 0)
                        return;
                    item = _outQueue.Dequeue();
                }

                if (item.Data is not null)
                    SendChunked(item.Data);
                else if (item.ControlPayload is not null)
                    _transport.WriteMessage(item.ControlPayload);
            }
        }
        catch (Exception ex)
        {
            if (!_closed)
            {
                _log?.Invoke($"SSH 写线程结束: {ex.Message}");
                Finish();
            }
        }
    }

    /// <summary>按对端窗口切成若干 CHANNEL_DATA;窗口不够就在这儿等它补,不丢数据。</summary>
    private void SendChunked(byte[] data)
    {
        var offset = 0;
        var reported = false;
        while (offset < data.Length && !_closed)
        {
            var want = Math.Min(data.Length - offset, (int)Math.Min(_remoteMaxPacket, 32 * 1024));
            var budget = ReserveWindow(want, ref reported);
            if (budget <= 0)
                return;   // 连接已关

            var chunk = new byte[budget];
            Buffer.BlockCopy(data, offset, chunk, 0, budget);
            _transport.WriteMessage(new SshWriter().Byte(94).UInt32(_remoteChannel).String(chunk).ToArray());
            offset += budget;
        }
    }

    /// <summary>
    /// 从对端给的窗口里扣一段。窗口耗尽就一直等 WINDOW_ADJUST —— 等太久记一条日志,
    /// 方便事后分清是“对端不给窗口”还是根本没走到发送。
    /// </summary>
    private int ReserveWindow(int want, ref bool reported)
    {
        lock (_windowLock)
        {
            var waited = 0;
            while (_remoteWindow <= 0 && !_closed)
            {
                if (waited >= 5000 && !reported)
                {
                    reported = true;
                    _log?.Invoke("对端窗口已用尽,等待 WINDOW_ADJUST 中");
                }

                Monitor.Wait(_windowLock, 250);
                waited += 250;
            }

            if (_remoteWindow <= 0)
                return 0;

            var allowed = (int)Math.Min(want, _remoteWindow);
            _remoteWindow -= allowed;
            return allowed;
        }
    }

    public void Resize(int cols, int rows)
    {
        if (_closed || !_channelOpen)
            return;

        // 投递给写线程串行发出,避免 UI 线程阻塞在传输层写锁(_gate)上。
        var payload = new SshWriter()
            .Byte(98)
            .UInt32(_remoteChannel)
            .String("window-change")
            .Bool(false)
            .UInt32((uint)Math.Clamp(cols, 1, 1000))
            .UInt32((uint)Math.Clamp(rows, 1, 1000))
            .UInt32(0)
            .UInt32(0)
            .ToArray();

        lock (_outQueueLock)
        {
            if (_closed)
                return;
            _outQueue.Enqueue(new OutboundItem(null, payload));
            Monitor.Pulse(_outQueueLock);
        }
    }

    private void ReadLoop()
    {
        try
        {
            while (!_closed)
            {
                var message = _transport.ReadMessage();
                if (message.Length == 0)
                    continue;

                // 任何一条消息都算链路活着,包括探活请求的回包。
                Volatile.Write(ref _lastReceivedTicks, Environment.TickCount64);
                Volatile.Write(ref _probePending, 0);

                HandleSessionMessage(message);
                if (message[0] == 97)
                    break;
            }
        }
        catch (SshKexIntegrityException ex)
        {
            // 运行期重协商失败。不自动重连:换传输层等于丢掉 shell 状态和远端进程,
            // 那才是真正的"连接不稳"。断开 + 说清楚,把是否重连交给用户。
            if (!_closed)
                _log?.Invoke(
                    "[kex] 服务端发起重协商时握手被链路改写,会话已断开(不自动重连,以免丢失会话状态)。" +
                    $"请检查本机代理/直连规则后重新连接。{ex.Message}");
        }
        catch (Exception ex)
        {
            // 兜底所有异常:报文截断抛的是 InvalidDataException,解密失败抛 CryptographicException,
            // 都不是 IOException,绝不能漏到后台线程外导致进程崩溃。
            if (!_closed)
                _log?.Invoke($"SSH 读取线程结束: {ex.Message}");
        }
        finally
        {
            Finish();
        }
    }

    private void HandleSessionMessage(byte[] message)
    {
        switch (message[0])
        {
            case 94: // CHANNEL_DATA
            case 95: // CHANNEL_EXTENDED_DATA
            {
                var reader = new SshReader(message, 1);
                if (reader.UInt32() != ChannelId)
                    break;
                if (message[0] == 95)
                    reader.UInt32();
                var data = reader.String();
                ConsumeWindow(data.Length);
                _output(data);
                break;
            }

            case 93: // WINDOW_ADJUST:先是通道号,后面那个才是可发的增量
            {
                var reader = new SshReader(message, 1);
                if (reader.UInt32() != ChannelId)
                    break;
                var increment = reader.UInt32();
                lock (_windowLock)
                {
                    // 同样防溢出:对端恶意给超大增量时饱和到 uint 上限,不回绕成 0。
                    _remoteWindow = _remoteWindow > uint.MaxValue - increment
                        ? uint.MaxValue
                        : _remoteWindow + increment;
                    Monitor.PulseAll(_windowLock);
                }
                break;
            }

            case 96: // EOF:对端不再发数据,但还会补一条 exit-status + close
                break;

            case 97: // CLOSE
                if (new SshReader(message, 1).UInt32() == ChannelId)
                    SendClose();
                break;

            case 98: // CHANNEL_REQUEST
            {
                var reader = new SshReader(message, 1);
                if (reader.UInt32() != ChannelId)
                    break;
                var request = reader.Text();
                var wantReply = reader.Bool();
                var known = true;
                if (request == "exit-status")
                {
                    _exitCode = (int)reader.UInt32();
                }
                else if (request == "exit-signal")
                {
                    _log?.Invoke("远端会话被信号终止");
                    _exitCode = -1;
                }
                else
                {
                    known = false;
                }

                if (wantReply)
                    _transport.WriteMessage(new SshWriter().Byte(known ? (byte)99 : (byte)100).UInt32(_remoteChannel).ToArray());
                break;
            }

            case 80: // GLOBAL_REQUEST:探活回成功,其余未知请求照旧回绝
            {
                var reader = new SshReader(message, 1);
                var request = reader.Text();
                if (!reader.Bool())
                    break;
                var reply = request == "keepalive@openssh.com" ? (byte)81 : (byte)82;
                _transport.WriteMessage(new SshWriter().Byte(reply).ToArray());
                break;
            }

            default:
                break;
        }
    }

    private void ConsumeWindow(int bytes)
    {
        uint adjust;
        lock (_windowLock)
        {
            // 饱和扣减:对端超额发送时窗口归零后按整窗补齐,绝不能 uint 下溢回绕成极大值。
            if ((uint)bytes >= _localWindowLeft)
                _localWindowLeft = 0;
            else
                _localWindowLeft -= (uint)bytes;
            if (_localWindowLeft >= LocalWindowSize / 2)
                return;
            adjust = LocalWindowSize - _localWindowLeft;
            _localWindowLeft = LocalWindowSize;
        }

        try
        {
            _transport.WriteMessage(new SshWriter().Byte(93).UInt32(_remoteChannel).UInt32(adjust).ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // 通道已经在拆了,不用补窗口
        }
    }

    private void SendClose()
    {
        try
        {
            _transport.WriteMessage(new SshWriter().Byte(97).UInt32(_remoteChannel).ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
        }
    }

    // ---- 终端探活 ----

    /// <summary>
    /// 定期发 keepalive@openssh.com 全局请求,靠"服务端必须回一条"证明链路还活着。
    /// 终端会话靠人在敲字时不需要它,但长时间挂着不动的会话同样会被中间设备悄悄清表,
    /// 没有探活界面就一直显示连着,直到下一次按键杳无音讯。
    /// </summary>
    private void HeartbeatLoop(TimeSpan interval)
    {
        var limit = HeartbeatWatch.Limit(interval);

        while (!_closed)
        {
            Thread.Sleep(interval);
            if (_closed)
                return;

            var idle = TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastReceivedTicks));
            if (HeartbeatWatch.ShouldDrop(idle, limit))
            {
                _closeReason = $"心跳超时:{idle.TotalSeconds:F0} 秒没有收到任何数据";
                _log?.Invoke($"[hba] {_closeReason},断开连接");
                Abort();
                return;
            }

            if (HeartbeatWatch.ShouldProbe(idle, interval))
                SendKeepAlive();
        }
    }

    private void SendKeepAlive()
    {
        if (_closed)
            return;
        if (Interlocked.Exchange(ref _probePending, 1) == 1)
            return;

        try
        {
            // want_reply = true:要的就是那条 81/82 回包。回包到了由读循环刷新"最后收到消息的时刻"。
            _transport.WriteMessage(new SshWriter().Byte(80).String("keepalive@openssh.com").Bool(true).ToArray());
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException or SocketException)
        {
            Volatile.Write(ref _probePending, 0);
        }
    }

    /// <summary>外部判定死链后收尾:关掉底层流,让卡在 ReadMessage 的读循环抛出来进 Finish。</summary>
    private void Abort()
    {
        _closed = true;
        PulseAll();
        CloseResources();
        Finish();
    }

    private void Finish()
    {
        if (Interlocked.Exchange(ref _finishStarted, 1) != 0)
            return;
        _closed = true;
        PulseAll();

        try
        {
            Closed?.Invoke(_exitCode);
        }
        catch (Exception ex)
        {
            _log?.Invoke($"Closed 事件订阅方异常: {ex.Message}");
        }
        finally
        {
            // 远端 97 正常断开或读循环异常退出时,同样必须释放底层流与 HostLink(含跳板套接字)。
            CloseResources();
        }
    }

    private void PulseAll()
    {
        lock (_windowLock)
        {
            Monitor.PulseAll(_windowLock);
        }

        lock (_outQueueLock)
        {
            Monitor.PulseAll(_outQueueLock);
        }
    }

    private void CloseResources()
    {
        if (Interlocked.Exchange(ref _resourcesClosed, 1) != 0)
            return;

        // 顺序与释放语义一致:先关 SSH 传输层(会触发底层流关闭),再释放 HostLink(套接字/跳板通道)。
        try { _transport.Dispose(); } catch { }
        try { _link.Dispose(); } catch { }
    }

    private void TrySendCloseSequence()
    {
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            if (_channelOpen)
            {
                _transport.WriteMessage(new SshWriter().Byte(96).UInt32(_remoteChannel).ToArray(), budget.Token);
            }
            _transport.WriteMessage(new SshWriter().Byte(97).UInt32(_remoteChannel).ToArray(), budget.Token);
            _transport.WriteMessage(new SshWriter().Byte(1).UInt32(14).String("application closed connection").String("").ToArray(), budget.Token);
        }
        catch
        {
            // 关连接是尽力而为:写不出去也要立刻释放本地资源。
        }
    }

    public void Dispose()
    {
        var first = Interlocked.Exchange(ref _disposeStarted, 1) == 0;
        if (first && Volatile.Read(ref _finishStarted) == 0)
            TrySendCloseSequence();

        _closed = true;
        PulseAll();
        CloseResources();
        Finish();
    }
}
