using System.Diagnostics;
using System.IO;
using System.Text;
using TalosDesk.Ssh;

namespace TalosDesk.Sessions;

/// <summary>
/// 把一条 SSH 连接包装成窗格能用的会话。
///
/// 建连、握手、认证都在后台线程跑:一台老交换机协商 + 登录要好几秒,
/// 放 UI 线程上界面会假死。连接之前的按键先攒着,连上之后一次性补发。
/// </summary>
public sealed class SshSession : ITerminalSession
{
    private const int MaxPendingKeys = 8 * 1024;

    private readonly SshConnectOptions _options;
    private readonly Action<string> _log;
    private readonly List<byte[]> _backlog = new();
    private readonly List<byte> _pendingKeys = new();
    private readonly object _sync = new();

    private SshConnection? _connection;
    private bool _disposed;
    private int _cols;
    private int _rows;
    private Action<byte[]>? _output;
    // 从窗格发起连接到服务端第一个字节落到屏幕的总耗时:用户感知的「缓几秒」就是它。
    private readonly Stopwatch _sinceStart = Stopwatch.StartNew();
    private bool _firstOutputLogged;

    /// <summary>连接建立之后回调,给外面记主机指纹用。</summary>
    public event Action<string>? HostKeyLearned;

    /// <summary>
    /// 连接**认证通过**之后触发一次。
    ///
    /// 【它跟 HostKeyLearned 的区别】
    /// HostKeyLearned 在拿到主机密钥时就触发 —— 那时用户还没通过认证。
    /// 这个是在认证完成、通道已经建好之后才触发。
    ///
    /// 【谁在等它】
    /// SFTP 文件面板:它要自己再开一条连接去拉远端目录。
    /// 只有认证真的过了才值得去试 —— 否则对着一台根本登不上去的机器
    /// 去试 SFTP,失败的原因会被认证问题盖住,用户会看到一句误导性的报错。
    /// </summary>
    public event Action? Connected;

    /// <summary>
    /// 已经认证通过了吗。
    ///
    /// 【为什么还要一个标志】
    /// 连接是在后台线程上建立的,而订阅方(文件面板)是在**之后**才订阅的。
    /// 万一连接特别快(比如连的是本机),认证可能在订阅之前就完成了 ——
    /// 那时事件已经发出去,订阅方再也收不到。
    ///
    /// 有这个标志,订阅方订阅之后能补查一次:「已经连上了吗?」
    /// 连上了就直接干活,不用等一个永远不会来的事件。
    /// </summary>
    public bool IsAuthenticated { get; private set; }

    public event Action<byte[]>? Output
    {
        add
        {
            lock (_sync)
            {
                _output += value;
                var handler = _output;
                if (handler is null || _backlog.Count == 0)
                    return;

                // 连接比订阅跑得快时,先把攒下的输出补上,别丢了服务端横幅。
                var pending = _backlog.ToArray();
                _backlog.Clear();
                foreach (var chunk in pending)
                    handler(chunk);
            }
        }
        remove
        {
            lock (_sync)
            {
                _output -= value;
            }
        }
    }

    public event Action<int>? Exited;

    public int ProcessId => 0;

    public bool IsAlive
    {
        get
        {
            lock (_sync)
            {
                return !_disposed && _connection is not null;
            }
        }
    }

    public SshSession(SshConnectOptions options, Action<string> log)
    {
        _options = options;
        _log = log;
        _cols = options.Cols;
        _rows = options.Rows;

        var thread = new Thread(Run) { IsBackground = true, Name = $"ssh-{options.Host}" };
        thread.Start();
    }

    private void Run()
    {
        try
        {
            _log($"连接 {_options.User}@{_options.Host}:{_options.Port}");

            var connection = SshConnection.Open(_options, Emit, _log);
            _log($"已连接 {_options.Host}:{_options.Port} {connection.Negotiated} {connection.HostKey?.FingerprintSha256}");

            var fingerprint = connection.HostKeyFingerprint;
            if (!string.IsNullOrEmpty(fingerprint))
                HostKeyLearned?.Invoke(fingerprint);

            connection.Closed += code =>
            {
                Emit(Encoding.UTF8.GetBytes($"\r\n[连接已断开,退出码 {code}]\r\n"));
                Exited?.Invoke(code);
                lock (_sync)
                {
                    _connection = null;
                }
            };

            byte[] pending;
            int cols;
            int rows;
            lock (_sync)
            {
                if (_disposed)
                {
                    connection.Dispose();
                    return;
                }

                _connection = connection;
                pending = _pendingKeys.ToArray();
                _pendingKeys.Clear();
                cols = _cols;
                rows = _rows;
            }

            if (pending.Length > 0)
                connection.Send(pending);
            connection.Resize(cols, rows);

            // 【认证过了】
            //
            // 这一下之后远端确实认我们了,通道也建好了。
            // SFTP 面板在等这个信号 —— 它要自己再开一条连接去探 SFTP 子系统,
            // 前提是这台机器至少是登得上去的。
            IsAuthenticated = true;
            Connected?.Invoke();
        }
        catch (Exception ex)
        {
            _log($"SSH 连接失败 {_options.Host}: {ex}");
            Emit(Encoding.UTF8.GetBytes($"连接失败: {ex.Message}\r\n"));
            lock (_sync)
            {
                _connection = null;
            }
            Exited?.Invoke(1);
        }
    }

    private void Emit(byte[] data)
    {
        if (!_firstOutputLogged)
        {
            _firstOutputLogged = true;
            _log($"[ssh-timing] first-output={_sinceStart.ElapsedMilliseconds}ms");
        }

        Action<byte[]>? handler;
        lock (_sync)
        {
            handler = _output;
            if (handler is null)
            {
                if (_backlog.Count < 64)
                    _backlog.Add(data);
                return;
            }
        }

        handler(data);
    }

    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    public void Write(byte[] data)
    {
        SshConnection? connection;
        lock (_sync)
        {
            if (_disposed)
                return;
            connection = _connection;
            if (connection is null)
            {
                if (_pendingKeys.Count == 0)
                    _log("连接还没就绪,按键先暂存,连上后补发");
                if (_pendingKeys.Count + data.Length <= MaxPendingKeys)
                    _pendingKeys.AddRange(data);
                return;
            }
        }

        try
        {
            connection.Send(data);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or SshException)
        {
            _log($"发送失败: {ex.Message}");
        }
    }

    public void Resize(int cols, int rows)
    {
        SshConnection? connection;
        lock (_sync)
        {
            _cols = cols;
            _rows = rows;
            connection = _connection;
        }

        connection?.Resize(cols, rows);
    }

    public void Dispose()
    {
        SshConnection? connection;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            connection = _connection;
            _connection = null;
            _output = null;
        }

        connection?.Dispose();
    }
}
