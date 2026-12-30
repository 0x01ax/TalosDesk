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
    private int _connectionGeneration;
    private volatile bool _isAuthenticated;
    private CancellationTokenSource? _connectStop = new();
    private readonly CancellationToken _connectToken;

    /// <summary>
    /// 连接**认证通过**之后触发一次。
    ///
    /// 主机指纹在认证前已由 HostKeyVerifier 验证并自动保存,不再有“连上后自动记录”的路径。
    ///
    /// 【谁在等它】
    /// SFTP 文件面板:它要自己再开一条连接去拉远端目录。
    /// 只有认证真的过了才值得去试 —— 否则对着一台根本登不上去的机器
    /// 去试 SFTP,失败的原因会被认证问题盖住,用户会看到一句误导性的报错。
    /// </summary>
    public event Action? Connected;

    /// <summary>已认证的连接断开时触发;主动关闭也遵循同一状态契约。</summary>
    public event Action? Disconnected;

    /// <summary>每次认证成功递增,用于拒绝旧连接迟到的结果。</summary>
    public int ConnectionGeneration => Volatile.Read(ref _connectionGeneration);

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
    public bool IsAuthenticated => _isAuthenticated;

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
        _connectToken = _connectStop.Token;

        var thread = new Thread(Run) { IsBackground = true, Name = $"ssh-{options.Host}" };
        thread.Start();
    }

    private void Run()
    {
        try
        {
            _log($"连接 {_options.User}@{_options.Host}:{_options.Port}");

            var connection = SshConnection.OpenDeferred(_options, Emit, _log, _connectToken);
            _log($"已连接 {_options.Host}:{_options.Port} {connection.Negotiated} {connection.HostKey?.FingerprintSha256}");

            connection.Closed += code =>
            {
                try
                {
                    var reason = connection.CloseReason;
                    Emit(Encoding.UTF8.GetBytes(reason is null
                        ? $"\r\n[连接已断开,退出码 {code}]\r\n"
                        : $"\r\n[连接已断开:{reason}]\r\n"));
                    if (MarkDisconnected())
                        Disconnected?.Invoke();
                    Exited?.Invoke(code);
                }
                finally
                {
                    lock (_sync)
                    {
                        if (ReferenceEquals(_connection, connection))
                            _connection = null;
                    }

                    // 兜底释放底层传输与套接字,防止上层原地重连时旧连接已清引用而泄漏。
                    connection.Dispose();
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
            lock (_sync)
            {
                if (_disposed || !ReferenceEquals(_connection, connection))
                    return;
                _isAuthenticated = true;
                Interlocked.Increment(ref _connectionGeneration);
                // 先发布 Connected 再启动读循环:极快断开也只能排在其后,不能丢失或乱序。
                Connected?.Invoke();
                connection.Start();
            }
        }
        catch (Exception ex)
        {
            if (_connectToken.IsCancellationRequested) return;
            _log($"SSH 连接失败 {_options.Host}: {ex}");
            var message = ex is OperationCanceledException
                ? $"连接超时({(_options.Timeout > TimeSpan.Zero ? _options.Timeout : TimeSpan.FromSeconds(15)).TotalSeconds:0} 秒内未完成)"
                : ex.Message;
            Emit(Encoding.UTF8.GetBytes($"连接失败: {message}\r\n"));
            if (MarkDisconnected())
                Disconnected?.Invoke();
            Exited?.Invoke(1);
        }
        finally { Interlocked.Exchange(ref _connectStop, null)?.Dispose(); }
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

    private bool MarkDisconnected()
    {
        lock (_sync)
        {
            if (!_isAuthenticated)
                return false;
            _isAuthenticated = false;
            return true;
        }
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

        var connecting = Interlocked.Exchange(ref _connectStop, null);
        if (connecting is not null)
        {
            try { connecting.Cancel(); }
            finally { connecting.Dispose(); }
        }
        if (MarkDisconnected())
            Disconnected?.Invoke();
        connection?.Dispose();
    }
}
