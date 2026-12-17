using System.IO;
using System.IO.Ports;

namespace TalosDesk.Sessions;

/// <summary>
/// 串口会话:一根 USB Console 线插上去,设备那头就是个哑终端。
///
/// 没有登录、没有协商,只有字节进字节出。所以这里除了收发什么都没做,
/// 唯一要注意的是流控:DTR/RTS 不拉高,很多交换机的 Console 口根本不出字。
/// </summary>
public sealed class SerialSession : ITerminalSession
{
    private const int MaxPendingKeys = 8 * 1024;

    private readonly string _portName;
    private readonly int _baudRate;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private readonly List<byte[]> _backlog = new();
    private readonly List<byte> _pendingKeys = new();

    private SerialPort? _port;
    private bool _disposed;
    private Action<byte[]>? _output;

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
                return !_disposed && _port?.IsOpen == true;
            }
        }
    }

    public SerialSession(string portName, int baudRate, int cols, int rows, Action<string> log)
    {
        _portName = portName;
        _baudRate = baudRate;
        _log = log;
        _ = cols;
        _ = rows; // 串口没有窗口大小的概念,尺寸只影响本机回显。

        var thread = new Thread(Run) { IsBackground = true, Name = $"serial-{portName}" };
        thread.Start();
    }

    private void Run()
    {
        try
        {
            var port = new SerialPort(_portName, _baudRate, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                DtrEnable = true,
                RtsEnable = true,
                ReadTimeout = 250,
                WriteTimeout = 2000,
            };

            port.Open();
            _log($"串口已打开 {_portName} {_baudRate} 8N1");

            byte[] pending;
            lock (_sync)
            {
                if (_disposed)
                {
                    port.Dispose();
                    return;
                }

                _port = port;
                pending = _pendingKeys.ToArray();
                _pendingKeys.Clear();
            }

            if (pending.Length > 0)
                port.Write(pending, 0, pending.Length);

            Pump(port);
        }
        catch (Exception ex)
        {
            _log($"串口打开失败 {_portName}: {ex}");
            Emit(System.Text.Encoding.UTF8.GetBytes($"打开串口失败: {ex.Message}\r\n"));
            lock (_sync)
            {
                _port = null;
            }
            Exited?.Invoke(1);
            return;
        }

        Emit(System.Text.Encoding.UTF8.GetBytes("\r\n[串口已关闭]\r\n"));
        Exited?.Invoke(0);
    }

    private void Pump(SerialPort port)
    {
        var buffer = new byte[4096];

        while (true)
        {
            lock (_sync)
            {
                if (_disposed)
                    return;
            }

            int read;
            try
            {
                read = port.Read(buffer, 0, buffer.Length);
            }
            catch (TimeoutException)
            {
                // 空闲。设备不发话是常态,继续等。
                continue;
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                // 拔线、口被独占,都归这里。
                _log($"串口读取中断 {_portName}: {ex.Message}");
                return;
            }

            if (read <= 0)
                continue;

            Emit(buffer[..read]);
        }
    }

    public void Write(string text) => Write(System.Text.Encoding.UTF8.GetBytes(text));

    public void Write(byte[] data)
    {
        SerialPort? port;
        lock (_sync)
        {
            if (_disposed)
                return;

            port = _port;
            if (port is null)
            {
                if (_pendingKeys.Count + data.Length <= MaxPendingKeys)
                    _pendingKeys.AddRange(data);
                return;
            }
        }

        try
        {
            port.Write(data, 0, data.Length);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException)
        {
            _log($"串口发送失败 {_portName}: {ex.Message}");
        }
    }

    /// <summary>串口没有窗口尺寸协商,这里什么都不用做。</summary>
    public void Resize(int cols, int rows)
    {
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

    public void Dispose()
    {
        SerialPort? port;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            port = _port;
            _port = null;
            _output = null;
        }

        try
        {
            port?.Dispose();
        }
        catch (Exception ex)
        {
            _log($"串口关闭异常 {_portName}: {ex.Message}");
        }
    }
}
