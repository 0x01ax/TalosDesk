using System.IO;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Ssh;

namespace TalosDesk.Sessions;

/// <summary>
/// Telnet 会话:一条 TCP 连接 + RFC 854 的选项协商。
///
/// 网络设备的 Console server、老交换机只开 Telnet,没有 SSH。
/// 这里要做的事情只有三件:把 IAC 序列从字节流里挑出来、按标准回话、
/// 剩下的原样喂给终端。协商只支持对设备有用的几项——终端类型、窗口大小、
/// 关闭回显与服务端回显,其余一律拒绝(拒绝了设备也不会断,只是不用那个功能)。
/// </summary>
public sealed class TelnetSession : ITerminalSession
{
    private const int MaxPendingKeys = 8 * 1024;

    // 命令码
    private const byte Iac = 255;
    private const byte Dont = 254;
    private const byte Do = 253;
    private const byte Wont = 252;
    private const byte Will = 251;
    private const byte Sb = 250;
    private const byte Se = 240;
    private const byte Brk = 243;
    private const byte Ip = 244;
    private const byte Susp = 237;

    // 选项码
    private const byte OptBinary = 0;
    private const byte OptEcho = 1;
    private const byte OptSga = 3;
    private const byte OptTermType = 24;
    private const byte OptNaws = 31;

    // 终端类型子协商
    private const byte TermTypeIs = 0;
    private const byte TermTypeSend = 1;

    private readonly string _host;
    private readonly int _port;
    private readonly ProxyRecord? _proxy;
    private readonly Action<string> _log;
    private readonly object _sync = new();
    private readonly List<byte[]> _backlog = new();
    private readonly List<byte> _pendingKeys = new();

    private HostLink? _link;
    private Stream? _stream;
    private bool _disposed;
    private int _cols;
    private int _rows;
    private bool _nawsAgreed;
    private Action<byte[]>? _output;

    /// <summary>Ctrl+] 进的本地逃逸模式(telnet> 提示符),跟真 telnet 客户端一个手感。</summary>
    private bool _escape;
    private readonly StringBuilder _escapeLine = new();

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

                // 设备横幅往往在连上的瞬间就到,那时终端还没订阅;先攒着,订阅时补发。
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
                return !_disposed && _stream is not null;
            }
        }
    }

    /// <param name="proxy">设备挂的代理设置。网络设备的 Console server 常在跳板后面,
    /// 所以 telnet 也走同一条连路,不另开一条直连。</param>
    public TelnetSession(string host, int port, int cols, int rows, Action<string> log,
        ProxyRecord? proxy = null)
    {
        _host = host;
        _port = port;
        _proxy = proxy;
        _cols = cols;
        _rows = rows;
        _log = log;

        var thread = new Thread(Run) { IsBackground = true, Name = $"telnet-{host}" };
        thread.Start();
    }

    private void Run()
    {
        var code = 0;
        try
        {
            _log($"连接 telnet {_host}:{_port}");

            var link = ProxyConnector.Connect(_host, _port, TimeSpan.FromSeconds(15), _proxy, _log);
            _log($"连路 {link.Route} → {_host}:{_port}");

            var stream = link.Stream;
            byte[] pending;
            lock (_sync)
            {
                if (_disposed)
                {
                    link.Dispose();
                    return;
                }

                _link = link;
                _stream = stream;
                pending = _pendingKeys.ToArray();
                _pendingKeys.Clear();
            }

            _log($"已连接 telnet {_host}:{_port}({link.Route})");
            if (pending.Length > 0)
                SendData(pending);

            Pump(stream);
        }
        catch (Exception ex)
        {
            code = 1;
            _log($"Telnet 连接失败 {_host}:{_port} {ex}");
            Emit(Encoding.UTF8.GetBytes($"连接失败: {Unwrap(ex).Message}\r\n"));
        }
        finally
        {
            lock (_sync)
            {
                _stream = null;
                _link?.Dispose();
                _link = null;
            }

            if (code == 0)
                Emit(Encoding.UTF8.GetBytes("\r\n[连接已断开]\r\n"));
            Exited?.Invoke(code);
        }
    }

    private static Exception Unwrap(Exception ex) =>
        ex is AggregateException { InnerException: { } inner } ? inner : ex;

    /// <summary>读循环:数据原样吐给终端,命令码就地处理,不往下传。</summary>
    private void Pump(Stream stream)
    {
        var buffer = new byte[8 * 1024];
        var plain = new List<byte>(1024);

        // 解析状态机。SB 的子协商内容我们只需要看懂 TTYPE,其余整段丢弃。
        var state = 0; // 0=数据 1=收到 IAC 2=等选项码 3=SB 子选项 4=SB 内容 5=SB 里的 IAC
        byte verb = 0;
        byte sbOption = 0;
        var sbPayload = new List<byte>(32);

        while (true)
        {
            int read;
            try
            {
                read = stream.Read(buffer, 0, buffer.Length);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                break;
            }

            if (read <= 0)
                break;

            for (var i = 0; i < read; i++)
            {
                var b = buffer[i];

                switch (state)
                {
                    case 0:
                        if (b == Iac)
                        {
                            state = 1;
                        }
                        else
                        {
                            plain.Add(b);
                        }
                        break;

                    case 1:
                        if (b == Iac)
                        {
                            // IAC IAC 是一个真正的 0xFF 数据字节。
                            plain.Add(Iac);
                            state = 0;
                        }
                        else if (b is Will or Wont or Do or Dont)
                        {
                            verb = b;
                            state = 2;
                        }
                        else if (b == Sb)
                        {
                            state = 3;
                            sbPayload.Clear();
                        }
                        else
                        {
                            // NOP、GA、其它单字节命令:丢掉。
                            state = 0;
                        }
                        break;

                    case 2:
                        Answer(verb, b);
                        state = 0;
                        break;

                    case 3:
                        sbOption = b;
                        state = 4;
                        break;

                    case 4:
                        if (b == Iac)
                        {
                            state = 5;
                        }
                        else if (b == Se)
                        {
                            OnSubnegotiation(sbOption, sbPayload);
                            state = 0;
                        }
                        else
                        {
                            sbPayload.Add(b);
                        }
                        break;

                    case 5:
                        // 子协商里 IAC IAC 是数据 0xFF,其它 IAC x 都当结束处理。
                        if (b == Iac)
                        {
                            sbPayload.Add(Iac);
                            state = 4;
                        }
                        else if (b == Se)
                        {
                            OnSubnegotiation(sbOption, sbPayload);
                            state = 0;
                        }
                        else
                        {
                            state = 4;
                        }
                        break;
                }
            }

            if (plain.Count == 0)
                continue;

            var chunk = plain.ToArray();
            plain.Clear();
            Emit(chunk);
        }
    }

    /// <summary>回复一条 WILL/WONT/DO/DONT。只答应真正用得上的选项。</summary>
    private void Answer(byte verb, byte option)
    {
        switch (verb)
        {
            // 设备说「我要开 X」:同意的回 DO,其余回 DONT。
            case Will:
                if (option is OptEcho or OptSga or OptBinary or OptTermType or OptNaws)
                    SendCommand(Do, option);
                else
                    SendCommand(Dont, option);
                break;

            case Wont:
                SendCommand(Dont, option);
                break;

            // 设备要求「你来开 X」:窗口大小、终端类型、抑制继续、二进制。
            case Do:
                if (option is OptSga or OptBinary or OptTermType or OptNaws)
                {
                    SendCommand(Will, option);
                    if (option == OptNaws)
                    {
                        _nawsAgreed = true;
                        SendWindowSize();
                    }
                }
                else
                {
                    // ECHO 这类由设备自己做,我们不能接。
                    SendCommand(Wont, option);
                }
                break;

            case Dont:
                SendCommand(Wont, option);
                if (option == OptNaws)
                    _nawsAgreed = false;
                break;
        }
    }

    private void OnSubnegotiation(byte option, List<byte> payload)
    {
        // 设备回问终端类型:SB TTYPE SEND。
        if (option == OptTermType && payload.Count > 0 && payload[0] == TermTypeSend)
            SendTerminalType();
    }

    private void SendTerminalType()
    {
        var name = Encoding.ASCII.GetBytes("xterm-256color");
        var frame = new List<byte>(name.Length + 6) { Iac, Sb, OptTermType, TermTypeIs };
        frame.AddRange(name);
        frame.Add(Iac);
        frame.Add(Se);
        WriteWire(frame.ToArray());
    }

    private void SendWindowSize()
    {
        if (!_nawsAgreed)
            return;

        int cols;
        int rows;
        lock (_sync)
        {
            cols = Math.Clamp(_cols, 1, 65535);
            rows = Math.Clamp(_rows, 1, 65535);
        }

        WriteWire([Iac, Sb, OptNaws, (byte)(cols >> 8), (byte)cols, (byte)(rows >> 8), (byte)rows, Iac, Se]);
    }

    private void SendCommand(byte verb, byte option) => WriteWire([Iac, verb, option]);

    public void Write(string text) => Write(Encoding.UTF8.GetBytes(text));

    /// <summary>
    /// 键盘字节上线前的翻译层。
    ///
    /// 【★ 为什么不能原样发】
    /// 终端把 Ctrl+C 翻成 0x03、Ctrl+Z 翻成 0x1A —— 那是 shell 串口的习惯;
    /// telnet 协议里中断/挂起是 IAC IP / IAC SUSP 命令帧,裸 0x03 发到设备上
    /// 只是一个普通字符,用户的「中断」永远没效果。
    /// Ctrl+](0x1D)进本地逃逸模式:端口探测连上去之后想退出,
    /// 敲 quit 就断 —— 不用关标签,也不用对着不回话的端口发呆。
    /// </summary>
    public void Write(byte[] data)
    {
        var plain = new List<byte>(data.Length);
        foreach (var b in data)
        {
            if (_escape)
            {
                EscapeByte(b);
                continue;
            }

            switch (b)
            {
                case 0x1D:
                    FlushPlain(plain);
                    _escape = true;
                    _escapeLine.Clear();
                    Emit(Encoding.UTF8.GetBytes("\r\ntelnet> "));
                    break;
                case 0x03:
                    FlushPlain(plain);
                    WriteWire([Iac, Ip]);
                    break;
                case 0x1A:
                    FlushPlain(plain);
                    WriteWire([Iac, Susp]);
                    break;
                default:
                    plain.Add(b);
                    break;
            }
        }

        FlushPlain(plain);
    }

    /// <summary>逃逸模式下的键:本地回显 + 攒行,回车执行。不上线。</summary>
    private void EscapeByte(byte b)
    {
        switch (b)
        {
            case (byte)'\r':
            case (byte)'\n':
                var line = _escapeLine.ToString().Trim();
                _escapeLine.Clear();
                Emit(Encoding.UTF8.GetBytes("\r\n"));
                RunEscapeCommand(line);
                break;
            case 0x7f:
                if (_escapeLine.Length > 0)
                {
                    _escapeLine.Length--;
                    Emit(Encoding.UTF8.GetBytes("\b \b"));
                }
                break;
            default:
                if (b >= 32)
                {
                    _escapeLine.Append((char)b);
                    Emit([b]);
                }
                break;
        }
    }

    private void RunEscapeCommand(string line)
    {
        switch (line.ToLowerInvariant())
        {
            case "quit":
            case "q":
            case "exit":
            case "close":
                _escape = false;
                bool dialing;
                lock (_sync)
                {
                    dialing = _stream is null && !_disposed;
                }

                CloseLink();
                // 还没连上(正在拨号)就取消:不然拨号成功后读循环又活过来,
                // 用户敲了 quit 却看着会话自己连上了。
                if (dialing)
                    Dispose();
                break;
            case "brk":
            case "break":
                WriteWire([Iac, Brk]);
                _escape = false;
                break;
            case "":
                _escape = false;
                break;
            case "?":
            case "help":
                Emit(Encoding.UTF8.GetBytes("quit 退出会话 / brk 发送中断 / 空回车返回会话\r\ntelnet> "));
                break;
            default:
                Emit(Encoding.UTF8.GetBytes($"不认识的命令: {line}(quit 退出 / brk 中断 / 空回车返回)\r\ntelnet> "));
                break;
        }
    }

    /// <summary>拆连接:读循环随之收尾,发「连接已断开」+ Exited,窗格进可重连态。</summary>
    private void CloseLink()
    {
        HostLink? link;
        lock (_sync)
        {
            link = _link;
            _link = null;
            _stream = null;
        }

        link?.Dispose();
    }

    /// <summary>普通数据:没连上先攒着,连上了补发(设备横幅那套 backlog 逻辑不变)。</summary>
    private void FlushPlain(List<byte> plain)
    {
        if (plain.Count == 0)
            return;

        var data = plain.ToArray();
        plain.Clear();

        Stream? stream;
        lock (_sync)
        {
            if (_disposed)
                return;

            stream = _stream;
            if (stream is null)
            {
                if (_pendingKeys.Count + data.Length <= MaxPendingKeys)
                    _pendingKeys.AddRange(data);
                return;
            }
        }

        SendData(data);
    }

    /// <summary>
    /// 发数据。数据里的 0xFF 必须写成 0xFF 0xFF,否则对端会当成命令码 ——
    /// 但命令帧本身不能这么处理,所以命令那边单独走 WriteWire。
    /// </summary>
    private void SendData(byte[] data)
    {
        if (Array.IndexOf(data, Iac) < 0)
        {
            WriteWire(data);
            return;
        }

        var escaped = new List<byte>(data.Length + 8);
        foreach (var b in data)
        {
            escaped.Add(b);
            if (b == Iac)
                escaped.Add(Iac);
        }

        WriteWire(escaped.ToArray());
    }

    /// <summary>原样上线,不做任何转义。命令帧和已经转义过的数据都走这里。</summary>
    private void WriteWire(byte[] payload)
    {
        Stream? stream;
        lock (_sync)
        {
            if (_disposed)
                return;
            stream = _stream;
        }

        if (stream is null)
            return;

        try
        {
            stream.Write(payload, 0, payload.Length);
            stream.Flush();
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            _log($"Telnet 发送失败: {ex.Message}");
        }
    }

    public void Resize(int cols, int rows)
    {
        int oldCols;
        int oldRows;
        lock (_sync)
        {
            oldCols = _cols;
            oldRows = _rows;
            _cols = cols;
            _rows = rows;
        }

        if (cols != oldCols || rows != oldRows)
            SendWindowSize();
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
        HostLink? link;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            link = _link;
            _link = null;
            _stream = null;
            _output = null;
        }

        link?.Dispose();
    }
}
