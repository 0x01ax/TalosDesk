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

    /// <summary>连接建立之后回调,给外面记主机指纹用。</summary>
    public event Action<string>? HostKeyLearned;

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
