using System.IO.Ports;

namespace TalosDesk.Rdp;

/// <summary>串口后端抽象:默认包 <see cref="SerialPort"/>,单测用假实现注入。</summary>
internal interface IRdpSerialPort : IDisposable
{
    bool IsOpen { get; }
    int BaudRate { get; set; }
    int DataBits { get; set; }
    Parity Parity { get; set; }
    StopBits StopBits { get; set; }
    Handshake Handshake { get; set; }
    bool DtrEnable { get; set; }
    bool RtsEnable { get; set; }
    bool BreakState { get; set; }
    bool CtsHolding { get; }
    bool DsrHolding { get; }
    bool CDHolding { get; }
    int BytesToRead { get; }
    int BytesToWrite { get; }
    int ReadTimeout { get; set; }
    int WriteTimeout { get; set; }
    void Open();
    void Close();
    int Read(byte[] buffer, int offset, int count);
    void Write(byte[] buffer, int offset, int count);
    void DiscardInBuffer();
    void DiscardOutBuffer();
}

/// <summary>接 <see cref="SerialPort"/> 的默认实现:默认 9600 8N1、DTR/RTS 置起。</summary>
internal sealed class SerialPortAdapter : IRdpSerialPort
{
    private readonly SerialPort _port;

    public SerialPortAdapter(string portName)
    {
        _port = new SerialPort(portName, 9600, Parity.None, 8, StopBits.One)
        {
            Handshake = Handshake.None,
            DtrEnable = true,
            RtsEnable = true,
            ReadTimeout = 100,
            WriteTimeout = 2000,
        };
    }

    public bool IsOpen => _port.IsOpen;
    public int BaudRate { get => _port.BaudRate; set => _port.BaudRate = value; }
    public int DataBits { get => _port.DataBits; set => _port.DataBits = value; }
    public Parity Parity { get => _port.Parity; set => _port.Parity = value; }
    public StopBits StopBits { get => _port.StopBits; set => _port.StopBits = value; }
    public Handshake Handshake { get => _port.Handshake; set => _port.Handshake = value; }
    public bool DtrEnable { get => _port.DtrEnable; set => _port.DtrEnable = value; }
    public bool RtsEnable { get => _port.RtsEnable; set => _port.RtsEnable = value; }
    public bool BreakState { get => _port.BreakState; set => _port.BreakState = value; }
    public bool CtsHolding => _port.CtsHolding;
    public bool DsrHolding => _port.DsrHolding;
    public bool CDHolding => _port.CDHolding;
    public int BytesToRead => _port.BytesToRead;
    public int BytesToWrite => _port.BytesToWrite;
    public int ReadTimeout { get => _port.ReadTimeout; set => _port.ReadTimeout = value; }
    public int WriteTimeout { get => _port.WriteTimeout; set => _port.WriteTimeout = value; }

    public void Open() => _port.Open();

    public void Close()
    {
        if (_port.IsOpen)
            _port.Close();
    }

    public int Read(byte[] buffer, int offset, int count) => _port.Read(buffer, offset, count);

    public void Write(byte[] buffer, int offset, int count) => _port.Write(buffer, offset, count);

    public void DiscardInBuffer() => _port.DiscardInBuffer();

    public void DiscardOutBuffer() => _port.DiscardOutBuffer();

    public void Dispose()
    {
        try
        {
            _port.Dispose();
        }
        catch
        {
            // 端口已断开时释放可能抛异常,忽略
        }
    }
}

/// <summary>
/// rdpdr 串口设备的后端:把服务端下发的串口 IRP 落到本机串口(MS-RDPESP / MS-RDPEFS)。
///
/// 和磁盘后端不同,串口有阻塞的 READ 与 WAIT_ON_MASK,所以每条挂起的 IRP 跑在后台任务里,
/// 完成包从后台线程经发送回调写回通道(和 rdpsnd 一个路子,通道发送本身带锁)。
/// CLOSE 先取消并等挂起任务结束再关口(照 FreeRDP abort_pending_irps),
/// 保证挂起请求的完成包先于 CLOSE 完成发出去。
/// </summary>
public sealed class RdpRdpdrSerial : IDisposable
{
    public uint DeviceId { get; }
    public string PortName { get; }

    private readonly Action<byte[]> _send;
    private readonly Action<string>? _log;
    private readonly Func<string, IRdpSerialPort> _portFactory;
    private readonly object _sync = new();       // 状态与挂起表
    private readonly object _portLock = new();   // 串行化对底层端口的短操作

    private IRdpSerialPort? _port;
    private bool _open;
    private bool _disposed;
    private uint _fileId = 1;

    // 串口配置快照:服务端经 IOCTL_SERIAL_SET_* 下发,GET_* 读这里
    private uint _baudRate = 9600;
    private byte _dataBits = 8;
    private byte _stopBits;        // 0=1, 1=1.5, 2=2
    private byte _parity;          // 0=N, 1=O, 2=E, 3=M, 4=S
    private readonly byte[] _chars = new byte[RdpSerialProtocol.CharsLength];
    private uint _controlHandShake;
    private uint _flowReplace;
    private uint _xonLimit = RdpSerialProtocol.DefaultXonLimit;
    private uint _xoffLimit = RdpSerialProtocol.DefaultXoffLimit;
    private uint _readIntervalTimeout;
    private uint _readTotalTimeoutMultiplier;
    private uint _readTotalTimeoutConstant;
    private uint _writeTotalTimeoutMultiplier;
    private uint _writeTotalTimeoutConstant;

    private uint _waitMask;
    private uint _pendingEvents;
    private bool _lastCts;
    private bool _lastDsr;
    private bool _lastDcd;
    private bool _lastBreak;

    private readonly List<PendingWork> _reads = new();
    private PendingWork? _wait;

    private enum ReadWaitMode { Indefinite, Immediate, Timed }

    private sealed class PendingWork
    {
        public readonly CancellationTokenSource Cts = new();
        public Task Task = Task.CompletedTask;
    }

    public RdpRdpdrSerial(uint deviceId, string portName, Action<byte[]> send, Action<string>? log = null)
        : this(deviceId, portName, send, log, name => new SerialPortAdapter(name))
    {
    }

    internal RdpRdpdrSerial(uint deviceId, string portName, Action<byte[]> send, Action<string>? log,
        Func<string, IRdpSerialPort> portFactory)
    {
        DeviceId = deviceId;
        PortName = portName;
        _send = send;
        _log = log;
        _portFactory = portFactory;
    }

    /// <summary>
    /// 处理一条 IRP。返回 false 表示设备 id 不是这台(交调用方分派给别的设备后端);
    /// 是本设备的请求一律自己把完成包发回去,返回 true。
    /// </summary>
    public bool TryHandle(in RdpRdpdr.IoRequest irp)
    {
        if (irp.DeviceId != DeviceId)
            return false;

        // in 参数不能被 lambda 捕获,先拷出来
        var completionId = irp.CompletionId;
        var fileId = irp.FileId;
        var major = irp.Major;
        var extra = irp.Extra;

        switch (major)
        {
            case RdpRdpdr.MjCreate:
                HandleCreate(completionId, extra);
                break;
            case RdpRdpdr.MjClose:
                HandleClose(completionId, fileId, extra);
                break;
            case RdpRdpdr.MjRead:
                HandleRead(completionId, extra);
                break;
            case RdpRdpdr.MjWrite:
                HandleWrite(completionId, extra);
                break;
            case RdpRdpdr.MjDeviceControl:
                HandleDeviceControl(completionId, extra);
                break;
            default:
                Send(completionId, RdpRdpdr.StatusNotSupported, Array.Empty<byte>());
                break;
        }
        return true;
    }

    // ======================= CREATE / CLOSE =======================

    private void HandleCreate(uint completionId, byte[] extra)
    {
        // 串口 CREATE 的路径不能为空(MS-RDPESP 2.2.2.2),Path 内容本身不参与定位
        if (extra.Length < 32 || !RdpRdpdr.TryReadCreate(extra, out var req) || req.Path.Length == 0)
        {
            Send(completionId, RdpRdpdr.StatusInvalidParameter, Array.Empty<byte>());
            return;
        }

        var status = RdpRdpdr.StatusSuccess;
        var output = Array.Empty<byte>();
        var logMessage = "";
        IRdpSerialPort? port = null;
        lock (_sync)
        {
            if (_disposed)
                return;
            if (_open)
            {
                status = RdpRdpdr.StatusInvalidDeviceRequest;
            }
            else
            {
                try
                {
                    port = _portFactory(PortName);
                    port.Handshake = Handshake.None;
                    port.DtrEnable = true;
                    port.RtsEnable = true;
                    port.ReadTimeout = 100;
                    port.WriteTimeout = 2000;
                    port.Open();

                    var cts = false;
                    var dsr = false;
                    var dcd = false;
                    var brk = false;
                    try
                    {
                        cts = port.CtsHolding;
                        dsr = port.DsrHolding;
                        dcd = port.CDHolding;
                        brk = port.BreakState;
                    }
                    catch
                    {
                        // 取不到初始信号就按低电平算
                    }

                    _port = port;
                    _open = true;
                    _fileId = 1;
                    ResetStateLocked(cts, dsr, dcd, brk);
                    output = RdpRdpdr.BuildCreateResponse(_fileId, 1);
                    logMessage = $"RDP 串口 {PortName} 已打开(设备 id {DeviceId})";
                }
                catch (Exception ex)
                {
                    status = RdpRdpdr.StatusUnsuccessful;
                    logMessage = $"RDP 串口 {PortName} 打开失败: {ex.Message}";
                    try
                    {
                        port?.Dispose();
                    }
                    catch
                    {
                    }
                    port = null;
                    _port = null;
                    _open = false;
                }
            }
        }

        if (logMessage.Length > 0)
            _log?.Invoke(logMessage);
        Send(completionId, status, output);
    }

    private void ResetStateLocked(bool cts, bool dsr, bool dcd, bool brk)
    {
        _baudRate = 9600;
        _dataBits = 8;
        _stopBits = 0;
        _parity = 0;
        Array.Clear(_chars);
        _chars[4] = RdpSerialProtocol.DefaultXonChar;
        _chars[5] = RdpSerialProtocol.DefaultXoffChar;
        _controlHandShake = RdpSerialProtocol.DtrControl;
        _flowReplace = RdpSerialProtocol.RtsControl;
        _xonLimit = RdpSerialProtocol.DefaultXonLimit;
        _xoffLimit = RdpSerialProtocol.DefaultXoffLimit;
        _readIntervalTimeout = 0;
        _readTotalTimeoutMultiplier = 0;
        _readTotalTimeoutConstant = 0;
        _writeTotalTimeoutMultiplier = 0;
        _writeTotalTimeoutConstant = 0;
        _waitMask = 0;
        _pendingEvents = 0;
        _lastCts = cts;
        _lastDsr = dsr;
        _lastDcd = dcd;
        _lastBreak = brk;
        _reads.Clear();
        _wait = null;
    }

    private void HandleClose(uint completionId, uint fileId, byte[] extra)
    {
        // 串口 CLOSE 的 Extra 是 32 字节填充
        if (extra.Length < 32)
        {
            Send(completionId, RdpRdpdr.StatusInvalidParameter, RdpRdpdr.BuildSerialCloseResponse());
            return;
        }

        // 照 FreeRDP abort_pending_irps:先中止挂起的 READ/WAIT_ON_MASK 并等它们结束,
        // 让它们的完成包先于 CLOSE 完成发出去,再关口。
        CancelPendingAndWait();

        var open = false;
        lock (_sync)
        {
            if (_disposed)
                return;
            open = _open;
            _open = false;
            _waitMask = 0;
            _pendingEvents = 0;
        }

        ClosePort();

        Send(completionId, open ? RdpRdpdr.StatusSuccess : RdpRdpdr.StatusInvalidDeviceRequest,
            RdpRdpdr.BuildSerialCloseResponse());
        if (open)
            _log?.Invoke($"RDP 串口 {PortName} 已关闭(设备 id {DeviceId},文件 {fileId})");
    }

    private void CancelPendingAndWait()
    {
        var work = new List<PendingWork>();
        lock (_sync)
        {
            work.AddRange(_reads);
            if (_wait is not null)
                work.Add(_wait);
        }

        foreach (var w in work)
        {
            try
            {
                w.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        foreach (var w in work)
        {
            try
            {
                w.Task.Wait(2000);
            }
            catch
            {
                // 任务自身不抛,这里兜底等待异常
            }
        }

        lock (_sync)
        {
            _reads.Clear();
            _wait = null;
        }
    }

    private void ClosePort()
    {
        IRdpSerialPort? port;
        lock (_sync)
        {
            port = _port;
            _port = null;
        }
        if (port is null)
            return;

        lock (_portLock)
        {
            try
            {
                port.Close();
            }
            catch
            {
            }
            try
            {
                port.Dispose();
            }
            catch
            {
            }
        }
    }

    // ======================= READ / WRITE =======================

    private void HandleRead(uint completionId, byte[] extra)
    {
        if (extra.Length < 32 || !RdpRdpdr.TryReadRead(extra, out var req))
        {
            Send(completionId, RdpRdpdr.StatusInvalidParameter,
                RdpRdpdr.BuildReadResponse(ReadOnlySpan<byte>.Empty));
            return;
        }

        var length = (int)Math.Min(req.Length, (uint)RdpSerialProtocol.MaxBufferLength);
        if (length == 0)
        {
            Send(completionId, RdpRdpdr.StatusSuccess, RdpRdpdr.BuildReadResponse(ReadOnlySpan<byte>.Empty));
            return;
        }

        var work = new PendingWork();
        var rejected = false;
        lock (_sync)
        {
            if (_disposed)
            {
                work.Cts.Dispose();
                return;
            }
            if (!_open || _port is null)
            {
                rejected = true;
            }
            else
            {
                _reads.Add(work);
                work.Task = Task.Run(() => ReadWorker(work, completionId, length));
            }
        }

        if (rejected)
        {
            work.Cts.Dispose();
            Send(completionId, RdpRdpdr.StatusInvalidDeviceRequest,
                RdpRdpdr.BuildReadResponse(ReadOnlySpan<byte>.Empty));
        }
    }

    /// <summary>
    /// 读超时分类,照 FreeRDP comm_io.c:
    /// 间隔与总常不能同时 MAX;间隔 MAX 且乘 0 常 0 立即返回;
    /// 余下 Tmax=Length*乘+常,且 Tmax 0 而间隔&lt;MAX 且乘 0 时无限等第一字节。
    /// </summary>
    private static ReadWaitMode ClassifyReadTimeout(uint interval, uint mul, uint constant, int length,
        out long tmaxMs)
    {
        tmaxMs = 0;
        // 非法组合 SET_TIMEOUTS 已拒,这里按立即返回兜底
        if (interval == uint.MaxValue && constant == uint.MaxValue)
            return ReadWaitMode.Immediate;

        long tmax;
        if (interval == uint.MaxValue && mul == uint.MaxValue)
            tmax = constant;                 // 只剩常量超时
        else
            tmax = (long)length * mul + constant;

        if (tmax == 0 && interval < uint.MaxValue && mul == 0)
            return ReadWaitMode.Indefinite;
        if (interval == uint.MaxValue && mul == 0 && constant == 0)
            return ReadWaitMode.Immediate;
        if (tmax <= 0)
            return ReadWaitMode.Immediate;

        tmaxMs = tmax;
        return ReadWaitMode.Timed;
    }

    private void ReadWorker(PendingWork work, uint completionId, int length)
    {
        uint interval, mul, constant;
        lock (_sync)
        {
            interval = _readIntervalTimeout;
            mul = _readTotalTimeoutMultiplier;
            constant = _readTotalTimeoutConstant;
        }

        var mode = ClassifyReadTimeout(interval, mul, constant, length, out var tmaxMs);
        var started = Environment.TickCount64;
        var buffer = new byte[length];
        var got = 0;
        var status = RdpRdpdr.StatusSuccess;
        try
        {
            while (true)
            {
                if (work.Cts.IsCancellationRequested)
                {
                    status = RdpRdpdr.StatusCancelled;
                    break;
                }

                IRdpSerialPort? port;
                lock (_sync)
                {
                    port = _open ? _port : null;
                }
                if (port is null)
                {
                    status = RdpRdpdr.StatusInvalidDeviceRequest;
                    break;
                }

                var available = 0;
                try
                {
                    lock (_portLock)
                    {
                        available = port.BytesToRead;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                    break;
                }

                if (available > 0)
                {
                    try
                    {
                        int n;
                        lock (_portLock)
                        {
                            n = port.Read(buffer, 0, Math.Min(available, length));
                        }
                        if (n > 0)
                        {
                            got = n;
                            break;
                        }
                    }
                    catch (TimeoutException)
                    {
                        // 竞态下没读到,继续等
                    }
                    catch (Exception)
                    {
                        status = RdpRdpdr.StatusIoDeviceError;
                        break;
                    }
                }

                if (mode == ReadWaitMode.Immediate)
                {
                    status = RdpRdpdr.StatusTimeout;
                    break;
                }
                if (mode == ReadWaitMode.Timed && Environment.TickCount64 - started >= tmaxMs)
                {
                    status = RdpRdpdr.StatusTimeout;
                    break;
                }

                // 取消可立即唤醒;正常情况 10ms 后再采一次
                try
                {
                    if (work.Cts.Token.WaitHandle.WaitOne(10))
                    {
                        status = RdpRdpdr.StatusCancelled;
                        break;
                    }
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            status = RdpRdpdr.StatusIoDeviceError;
        }
        finally
        {
            lock (_sync)
            {
                _reads.Remove(work);
            }
            work.Cts.Dispose();
        }

        if (got > 0)
        {
            var data = new byte[got];
            Buffer.BlockCopy(buffer, 0, data, 0, got);
            Send(completionId, status, RdpRdpdr.BuildReadResponse(data));
        }
        else
        {
            Send(completionId, status, RdpRdpdr.BuildReadResponse(ReadOnlySpan<byte>.Empty));
        }
    }

    private void HandleWrite(uint completionId, byte[] extra)
    {
        if (extra.Length < 32 || !RdpRdpdr.TryReadWrite(extra, out var req))
        {
            Send(completionId, RdpRdpdr.StatusInvalidParameter, RdpRdpdr.BuildWriteResponse(0));
            return;
        }

        if (!TryGetOpenPort(out var port))
        {
            Send(completionId, RdpRdpdr.StatusInvalidDeviceRequest, RdpRdpdr.BuildWriteResponse(0));
            return;
        }

        var status = RdpRdpdr.StatusSuccess;
        var written = 0u;
        try
        {
            lock (_portLock)
            {
                if (req.Length > 0)
                    port.Write(req.Data, 0, (int)req.Length);
            }
            written = req.Length;
            lock (_sync)
            {
                _pendingEvents |= RdpSerialProtocol.EvTxEmpty;
            }
        }
        catch (TimeoutException)
        {
            status = RdpRdpdr.StatusTimeout;
        }
        catch (Exception)
        {
            status = RdpRdpdr.StatusIoDeviceError;
        }

        Send(completionId, status, RdpRdpdr.BuildWriteResponse(written));
    }

    // ======================= DEVICE_CONTROL =======================

    private void HandleDeviceControl(uint completionId, byte[] extra)
    {
        if (extra.Length < 32 || !RdpRdpdr.TryReadDeviceControl(extra, out var req))
        {
            SendDeviceControl(completionId, RdpRdpdr.StatusInvalidParameter, ReadOnlySpan<byte>.Empty);
            return;
        }

        // WAIT_ON_MASK 会挂起等事件,走异步分支
        if (req.IoControlCode == RdpSerialProtocol.IoctlWaitOnMask)
        {
            StartWaitOnMask(completionId, req);
            return;
        }

        if (!TryGetOpenPort(out var port))
        {
            SendDeviceControl(completionId, RdpRdpdr.StatusInvalidDeviceRequest, ReadOnlySpan<byte>.Empty);
            return;
        }

        var status = RdpRdpdr.StatusSuccess;
        var output = Array.Empty<byte>();

        switch (req.IoControlCode)
        {
            case RdpSerialProtocol.IoctlSetBaudRate:
            {
                if (req.Input.Length < 4)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var baud = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                if (baud is 0 or > 4_000_000)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                try
                {
                    lock (_portLock)
                    {
                        port.BaudRate = (int)baud;
                    }
                    lock (_sync)
                    {
                        _baudRate = baud;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetBaudRate:
            {
                if (req.OutputBufferLength < 4)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                uint baud;
                lock (_sync)
                {
                    baud = _baudRate;
                }
                output = RdpSerialProtocol.BuildBaudRate(baud);
                break;
            }

            case RdpSerialProtocol.IoctlSetLineControl:
            {
                if (req.Input.Length < RdpSerialProtocol.LineControlLength)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var stop = req.Input[0];
                var parity = req.Input[1];
                var bits = req.Input[2];
                if (!TryMapStopBits(stop, out var stopBits) || !TryMapParity(parity, out var parityMode)
                    || bits is < 5 or > 8
                    || (bits == 5 && stop == 2)                 // 5 位 + 2 停止位非法
                    || (bits is >= 6 and <= 8 && stop == 1))    // 6/7/8 位 + 1.5 停止位非法
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                try
                {
                    lock (_portLock)
                    {
                        port.StopBits = stopBits;
                        port.Parity = parityMode;
                        port.DataBits = bits;
                    }
                    lock (_sync)
                    {
                        _stopBits = stop;
                        _parity = parity;
                        _dataBits = bits;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetLineControl:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.LineControlLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                lock (_sync)
                {
                    output = RdpSerialProtocol.BuildLineControl(_stopBits, _parity, _dataBits);
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetTimeouts:
            {
                if (req.Input.Length < RdpSerialProtocol.TimeoutsLength)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var ri = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                var rm = RdpSerialProtocol.ReadUInt32(req.Input, 4);
                var rc = RdpSerialProtocol.ReadUInt32(req.Input, 8);
                var wm = RdpSerialProtocol.ReadUInt32(req.Input, 12);
                var wc = RdpSerialProtocol.ReadUInt32(req.Input, 16);
                if (ri == uint.MaxValue && rc == uint.MaxValue)
                {
                    // 间隔与总常不能同时 MAXULONG(照 FreeRDP)
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                lock (_sync)
                {
                    _readIntervalTimeout = ri;
                    _readTotalTimeoutMultiplier = rm;
                    _readTotalTimeoutConstant = rc;
                    _writeTotalTimeoutMultiplier = wm;
                    _writeTotalTimeoutConstant = wc;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetTimeouts:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.TimeoutsLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                lock (_sync)
                {
                    output = RdpSerialProtocol.BuildTimeouts(_readIntervalTimeout, _readTotalTimeoutMultiplier,
                        _readTotalTimeoutConstant, _writeTotalTimeoutMultiplier, _writeTotalTimeoutConstant);
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetChars:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.CharsLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                lock (_sync)
                {
                    output = RdpSerialProtocol.BuildChars(_chars[0], _chars[1], _chars[2], _chars[3],
                        _chars[4], _chars[5]);
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetChars:
            {
                if (req.Input.Length < RdpSerialProtocol.CharsLength)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                lock (_sync)
                {
                    Array.Copy(req.Input, _chars, RdpSerialProtocol.CharsLength);
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetDtr:
            case RdpSerialProtocol.IoctlClrDtr:
            {
                var handshake = 0u;
                lock (_sync)
                {
                    handshake = _controlHandShake;
                }
                if ((handshake & RdpSerialProtocol.DtrHandshake) != 0)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                try
                {
                    lock (_portLock)
                    {
                        port.DtrEnable = req.IoControlCode == RdpSerialProtocol.IoctlSetDtr;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetRts:
            case RdpSerialProtocol.IoctlClrRts:
            {
                var flow = 0u;
                lock (_sync)
                {
                    flow = _flowReplace;
                }
                if ((flow & RdpSerialProtocol.RtsHandshake) != 0)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                try
                {
                    lock (_portLock)
                    {
                        port.RtsEnable = req.IoControlCode == RdpSerialProtocol.IoctlSetRts;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlResetDevice:
            {
                lock (_sync)
                {
                    _xonLimit = RdpSerialProtocol.DefaultXonLimit;
                    _xoffLimit = RdpSerialProtocol.DefaultXoffLimit;
                    _pendingEvents = 0;
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetXoff:
            case RdpSerialProtocol.IoctlSetXon:
            {
                byte ch;
                lock (_sync)
                {
                    ch = req.IoControlCode == RdpSerialProtocol.IoctlSetXoff ? _chars[5] : _chars[4];
                }
                try
                {
                    lock (_portLock)
                    {
                        port.Write(new[] { ch }, 0, 1);
                    }
                }
                catch (TimeoutException)
                {
                    status = RdpRdpdr.StatusTimeout;
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetBreakOn:
            case RdpSerialProtocol.IoctlSetBreakOff:
            {
                try
                {
                    lock (_portLock)
                    {
                        port.BreakState = req.IoControlCode == RdpSerialProtocol.IoctlSetBreakOn;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetQueueSize:
            {
                if (req.Input.Length < RdpSerialProtocol.QueueSizeLength)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var inSize = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                var outSize = RdpSerialProtocol.ReadUInt32(req.Input, 4);
                // 和 FreeRDP 的 N_TTY_BUF_SIZE 对齐:超过 4096 就拒
                if (inSize > RdpSerialProtocol.DefaultQueueSize
                    || outSize > RdpSerialProtocol.DefaultQueueSize)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetWaitMask:
            {
                if (req.OutputBufferLength < 4)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                uint mask;
                lock (_sync)
                {
                    mask = _waitMask;
                }
                output = RdpSerialProtocol.BuildUInt32(mask);
                break;
            }

            case RdpSerialProtocol.IoctlSetWaitMask:
            {
                if (req.Input.Length < 4)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var mask = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                if ((mask & ~RdpSerialProtocol.SupportedEvents) != 0)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                // 先停掉挂起的 WAIT_ON_MASK(它会按掩码 0 的成功完成回出去),再改掩码
                StopPendingWait();
                lock (_sync)
                {
                    _waitMask = mask;
                    if (mask == 0)
                        _pendingEvents = 0;
                }
                break;
            }

            case RdpSerialProtocol.IoctlImmediateChar:
            {
                if (req.Input.Length < 1)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var ch = req.Input[0];
                try
                {
                    lock (_portLock)
                    {
                        port.Write(new[] { ch }, 0, 1);
                    }
                }
                catch (TimeoutException)
                {
                    status = RdpRdpdr.StatusTimeout;
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlPurge:
            {
                if (req.Input.Length < 4)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var mask = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                if ((mask & ~RdpSerialProtocol.PurgeMaskAll) != 0)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                // RXABORT 中止挂起读(它们会回 STATUS_CANCELLED);写是同步的,TXABORT 无需处理
                if ((mask & RdpSerialProtocol.PurgeRxAbort) != 0)
                    CancelPendingReads();
                try
                {
                    lock (_portLock)
                    {
                        if ((mask & RdpSerialProtocol.PurgeRxClear) != 0)
                            port.DiscardInBuffer();
                        if ((mask & RdpSerialProtocol.PurgeTxClear) != 0)
                            port.DiscardOutBuffer();
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetHandflow:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.HandflowLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                lock (_sync)
                {
                    output = RdpSerialProtocol.BuildHandflow(_controlHandShake, _flowReplace,
                        _xonLimit, _xoffLimit);
                }
                break;
            }

            case RdpSerialProtocol.IoctlSetHandflow:
            {
                if (req.Input.Length < RdpSerialProtocol.HandflowLength)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                    break;
                }
                var control = RdpSerialProtocol.ReadUInt32(req.Input, 0);
                var flow = RdpSerialProtocol.ReadUInt32(req.Input, 4);
                var xonLimit = RdpSerialProtocol.ReadUInt32(req.Input, 8);
                var xoffLimit = RdpSerialProtocol.ReadUInt32(req.Input, 12);

                const uint unsupportedControl = RdpSerialProtocol.DtrHandshake | RdpSerialProtocol.DsrHandshake |
                    RdpSerialProtocol.DcdHandshake | RdpSerialProtocol.DsrSensitivity | RdpSerialProtocol.ErrorAbort;
                const uint unsupportedFlow = RdpSerialProtocol.BreakChar | RdpSerialProtocol.XoffContinue;
                if ((control & unsupportedControl) != 0 || (flow & unsupportedFlow) != 0)
                {
                    status = RdpRdpdr.StatusNotSupported;
                    break;
                }

                try
                {
                    lock (_portLock)
                    {
                        ApplyHandflow(port, control, flow);
                    }
                    lock (_sync)
                    {
                        _controlHandShake = control;
                        _flowReplace = flow;
                        _xonLimit = xonLimit;
                        _xoffLimit = xoffLimit;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusInvalidParameter;
                }
                break;
            }

            case RdpSerialProtocol.IoctlGetModemStatus:
            {
                if (req.OutputBufferLength < 4)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                bool cts = false, dsr = false, dcd = false;
                try
                {
                    lock (_portLock)
                    {
                        cts = port.CtsHolding;
                        dsr = port.DsrHolding;
                        dcd = port.CDHolding;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                    break;
                }
                output = RdpSerialProtocol.BuildModemStatus(cts, dsr, dcd);
                break;
            }

            case RdpSerialProtocol.IoctlGetCommStatus:
            case RdpSerialProtocol.IoctlGetCommStatusDoc:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.StatusLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                var amountIn = 0;
                var amountOut = 0;
                try
                {
                    lock (_portLock)
                    {
                        amountIn = port.BytesToRead;
                        amountOut = port.BytesToWrite;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                    break;
                }
                SampleEvents();
                lock (_sync)
                {
                    if (amountOut == 0)
                        _pendingEvents |= RdpSerialProtocol.EvTxEmpty;
                    else
                        _pendingEvents &= ~RdpSerialProtocol.EvTxEmpty;
                }
                output = RdpSerialProtocol.BuildCommStatus(0, 0, (uint)Math.Max(0, amountIn),
                    (uint)Math.Max(0, amountOut), false, false);
                break;
            }

            case RdpSerialProtocol.IoctlGetProperties:
            {
                if (req.OutputBufferLength < RdpSerialProtocol.PropertiesLength)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                output = RdpSerialProtocol.BuildProperties();
                break;
            }

            case RdpSerialProtocol.IoctlGetDtrRts:
            {
                if (req.OutputBufferLength < 4)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                bool dtr = false, rts = false;
                try
                {
                    lock (_portLock)
                    {
                        dtr = port.DtrEnable;
                        rts = port.RtsEnable;
                    }
                }
                catch (Exception)
                {
                    status = RdpRdpdr.StatusIoDeviceError;
                    break;
                }
                // Windows DDI 语义:置位表示 DTR/RTS 已置起
                uint mask = 0;
                if (dtr) mask |= RdpSerialProtocol.DtrState;
                if (rts) mask |= RdpSerialProtocol.RtsState;
                output = RdpSerialProtocol.BuildUInt32(mask);
                break;
            }

            case RdpSerialProtocol.IoctlConfigSize:
            {
                if (req.OutputBufferLength < 4)
                {
                    status = RdpRdpdr.StatusBufferTooSmall;
                    break;
                }
                output = RdpSerialProtocol.BuildUInt32(0);
                break;
            }

            default:
                status = RdpRdpdr.StatusNotImplemented;
                break;
        }

        SendDeviceControl(completionId, status, output);
    }

    private static bool TryMapStopBits(byte value, out StopBits stopBits)
    {
        switch (value)
        {
            case 0:
                stopBits = StopBits.One;
                return true;
            case 1:
                stopBits = StopBits.OnePointFive;
                return true;
            case 2:
                stopBits = StopBits.Two;
                return true;
            default:
                stopBits = StopBits.One;
                return false;
        }
    }

    private static bool TryMapParity(byte value, out Parity parity)
    {
        switch (value)
        {
            case 0:
                parity = Parity.None;
                return true;
            case 1:
                parity = Parity.Odd;
                return true;
            case 2:
                parity = Parity.Even;
                return true;
            case 3:
                parity = Parity.Mark;
                return true;
            case 4:
                parity = Parity.Space;
                return true;
            default:
                parity = Parity.None;
                return false;
        }
    }

    private static void ApplyHandflow(IRdpSerialPort port, uint control, uint flow)
    {
        var rtsCts = (control & RdpSerialProtocol.CtsHandshake) != 0
            || (flow & RdpSerialProtocol.RtsHandshake) != 0;
        var xonXoff = (flow & (RdpSerialProtocol.AutoTransmit | RdpSerialProtocol.AutoReceive)) != 0;
        var handshake = rtsCts && xonXoff ? Handshake.RequestToSendXOnXOff
            : rtsCts ? Handshake.RequestToSend
            : xonXoff ? Handshake.XOnXOff
            : Handshake.None;
        port.Handshake = handshake;
        try
        {
            port.DtrEnable = (control & RdpSerialProtocol.DtrControl) != 0;
        }
        catch
        {
            // 某些平台 DTR 与握手联动,失败不影响握手本身
        }
        if (handshake is Handshake.None or Handshake.XOnXOff)
        {
            try
            {
                port.RtsEnable = (flow & (RdpSerialProtocol.RtsControl | RdpSerialProtocol.RtsHandshake)) != 0;
            }
            catch
            {
            }
        }
    }

    // ======================= WAIT_ON_MASK 与事件采样 =======================

    private void StartWaitOnMask(uint completionId, RdpRdpdr.DeviceControlRequest req)
    {
        if (req.OutputBufferLength < 4)
        {
            SendDeviceControl(completionId, RdpRdpdr.StatusBufferTooSmall, ReadOnlySpan<byte>.Empty);
            return;
        }
        if (!TryGetOpenPort(out _))
        {
            SendDeviceControl(completionId, RdpRdpdr.StatusInvalidDeviceRequest, ReadOnlySpan<byte>.Empty);
            return;
        }

        var work = new PendingWork();
        var rejected = false;
        lock (_sync)
        {
            if (_disposed)
            {
                work.Cts.Dispose();
                return;
            }
            if (_wait is not null)
            {
                rejected = true;   // 同时只允许一条挂起的 WAIT_ON_MASK
            }
            else
            {
                _wait = work;
                work.Task = Task.Run(() => WaitWorker(work, completionId));
            }
        }

        if (rejected)
        {
            work.Cts.Dispose();
            SendDeviceControl(completionId, RdpRdpdr.StatusInvalidParameter, ReadOnlySpan<byte>.Empty);
        }
    }

    private void WaitWorker(PendingWork work, uint completionId)
    {
        uint result = 0;
        try
        {
            while (true)
            {
                lock (_sync)
                {
                    if (work.Cts.IsCancellationRequested)
                        break;
                }

                SampleEvents();

                lock (_sync)
                {
                    if (work.Cts.IsCancellationRequested)
                        break;
                    var matched = _waitMask & _pendingEvents;
                    if (matched != 0)
                    {
                        _pendingEvents &= ~matched;
                        result = matched;
                        break;
                    }
                }

                try
                {
                    if (work.Cts.Token.WaitHandle.WaitOne(10))
                        break;   // 被 SET_WAIT_MASK / CLOSE 停止:按成功回掩码 0
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
            }
        }
        catch (Exception)
        {
            // 意外一律按停止处理,回掩码 0 的成功完成
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_wait, work))
                    _wait = null;
            }
            work.Cts.Dispose();
        }

        SendDeviceControl(completionId, RdpRdpdr.StatusSuccess, RdpSerialProtocol.BuildUInt32(result));
    }

    private void SampleEvents()
    {
        IRdpSerialPort? port;
        lock (_sync)
        {
            port = _open && !_disposed ? _port : null;
        }
        if (port is null)
            return;

        var hasData = false;
        var cts = false;
        var dsr = false;
        var dcd = false;
        var brk = false;
        try
        {
            lock (_portLock)
            {
                hasData = port.BytesToRead > 0;
                cts = port.CtsHolding;
                dsr = port.DsrHolding;
                dcd = port.CDHolding;
                brk = port.BreakState;
            }
        }
        catch (Exception)
        {
            return;
        }

        lock (_sync)
        {
            if (_disposed || !_open || !ReferenceEquals(_port, port))
                return;
            if (hasData)
                _pendingEvents |= RdpSerialProtocol.EvRxChar;
            if (cts != _lastCts)
            {
                _lastCts = cts;
                _pendingEvents |= RdpSerialProtocol.EvCts;
            }
            if (dsr != _lastDsr)
            {
                _lastDsr = dsr;
                _pendingEvents |= RdpSerialProtocol.EvDsr;
            }
            if (dcd != _lastDcd)
            {
                _lastDcd = dcd;
                _pendingEvents |= RdpSerialProtocol.EvRlsd;
            }
            if (brk != _lastBreak)
            {
                _lastBreak = brk;
                if (brk)
                    _pendingEvents |= RdpSerialProtocol.EvBreak;
            }
        }
    }

    private void StopPendingWait()
    {
        PendingWork? work;
        lock (_sync)
        {
            work = _wait;
            _wait = null;
        }
        if (work is null)
            return;

        try
        {
            work.Cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
        try
        {
            work.Task.Wait(1000);
        }
        catch
        {
        }
    }

    private void CancelPendingReads()
    {
        List<PendingWork> reads;
        lock (_sync)
        {
            reads = new List<PendingWork>(_reads);
        }
        foreach (var r in reads)
        {
            try
            {
                r.Cts.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }
    }

    // ======================= 公共工具 =======================

    private bool TryGetOpenPort(out IRdpSerialPort port)
    {
        lock (_sync)
        {
            if (!_disposed && _open && _port is not null)
            {
                port = _port;
                return true;
            }
        }
        port = null!;
        return false;
    }

    private void Send(uint completionId, uint status, byte[] output, uint information = 0)
    {
        lock (_sync)
        {
            if (_disposed)
                return;
        }
        try
        {
            _send(RdpRdpdr.BuildIoCompletion(DeviceId, completionId, status, information, output));
        }
        catch
        {
            // 通道已断,丢这一条完成
        }
    }

    private void SendDeviceControl(uint completionId, uint status, ReadOnlySpan<byte> payload) =>
        Send(completionId, status, RdpRdpdr.BuildDeviceControlResponse(payload));

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            _open = false;
            _waitMask = 0;
            _pendingEvents = 0;
        }

        CancelPendingAndWait();
        ClosePort();

        lock (_sync)
        {
            _reads.Clear();
            _wait = null;
        }
    }
}
