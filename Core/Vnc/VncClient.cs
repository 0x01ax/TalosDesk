using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Threading;
using TalosDesk.Hosts;
using TalosDesk.Net;
using TalosDesk.Remote;
using TalosDesk.Ssh;

namespace TalosDesk.Vnc;

/// <summary>
/// 自研的 VNC(RFB 3.3 / 3.7 / 3.8)客户端,不外挂任何 VNC 程序或第三方库。
///
/// 只做「能看能操作」这一层:握手、VNC 认证、ServerInit、Tight / ZRLE / Raw / CopyRect / Hextile
/// 五种编码、DesktopSize / ExtendedDesktopSize 自适应(后者还能主动请求改远端分辨率
/// 做到 1:1 不缩放),输入走 KeyEvent / PointerEvent。
/// Cursor 伪编码没协商,所以服务端不会发过来。
/// </summary>
public sealed class VncClient : IRemoteSession
{
    private const int EncodingRaw = 0;
    private const int EncodingCopyRect = 1;
    private const int EncodingHextile = 5;
    private const int EncodingTight = 7;
    private const int EncodingZrle = 16;
    private const int EncodingDesktopSize = -223;
    private const int EncodingExtendedDesktopSize = -228;
    private const int EncodingLastRect = -224;

    private const byte HextileRaw = 1;
    private const byte HextileBackground = 2;
    private const byte HextileForeground = 4;
    private const byte HextileAnySubrects = 8;
    private const byte HextileSubrectsColoured = 16;

    private readonly HostLink? _link;
    private readonly Stream _stream;
    private readonly VncReader _reader;
    private readonly VncWriter _writer;
    private readonly object _sendLock = new();
    private readonly Action<string> _log;

    /// <summary>
    /// 运行期的出站消息队列 + 独立写线程。
    ///
    /// 按键/鼠标/更新请求/改分辨率以前都在调用方线程上直接 lock + Flush ——
    /// 调用方里有 UI 线程(输入事件、工具点击)和读线程(收到更新后请求下一帧)。
    /// socket 发送缓冲一满(服务端卡顿、连接半开),同步 Flush 会把 UI 线程整个钉死,
    /// Windows 直接判「未响应」。现在调用方只入队,慢的只剩后台写线程。
    /// 写线程没起来(握手阶段/单测只走 Handshake)时仍走原同步直写,行为不变。
    /// </summary>
    private readonly ConcurrentQueue<byte[]> _outbox = new();
    private readonly AutoResetEvent _outWake = new(false);
    private Thread? _writeLoop;
    private volatile bool _writerRunning;
    private int _queuedMessages;
    private int _droppedMoves;
    private int _lastPointerButtons;
    private const int MaxQueuedMessages = 256;

    private byte[] _pixels = [];
    private int _width;
    private int _height;

    /// <summary>
    /// Hextile 的背景/前景色,跨 tile、跨矩形、跨更新持久。
    ///
    /// 协议里这两个颜色只在变化时才发(BackgroundSpecified/ForegroundSpecified),
    /// 没发就沿用上一次的值 —— 部分 VNC 服务端整片纯色桌面只在第一个 tile 报一次
    /// 背景色,后面全省。以前把这俩放在 ReadHextile 的局部变量里,每个矩形清零重来,
    /// 省掉背景色的那些纯色 tile 就全画成黑:壁纸、任务栏整片黑,图标文字却正常。
    /// </summary>
    private readonly byte[] _hextileBackground = new byte[4];
    private readonly byte[] _hextileForeground = new byte[4];

    /// <summary>Tight 的四条 zlib 流跨矩形持久,解码器要活得跟连接一样久。</summary>
    private readonly VncTightDecoder _tight = new();

    /// <summary>ZRLE 的一条 zlib 流同样跨矩形持久。</summary>
    private readonly VncZrleDecoder _zrle = new();

    /// <summary>
    /// 服务端是否支持 ExtendedDesktopSize(-228)—— 也就是能不能改远端分辨率。
    ///
    /// 我们在 SetEncodings 里报了 -228,支持的服务端会在首个帧缓冲更新里回一个
    /// ExtendedDesktopSize 矩形报告当前屏幕布局 —— 收到它就把这个置真。
    /// 只有置真后 <see cref="Resize"/> 才敢发 SetDesktopSize(251):
    /// 不支持的服务端不认这条消息,发了轻则被忽略、重则断流。
    /// </summary>
    private bool _supportsExtendedDesktopSize;
    private bool _desktopResizeSupportChecked;

    /// <summary>服务端报的第一个屏幕 id。发 SetDesktopSize 时原样回填,免得布局对不上被拒。</summary>
    private int _screenId;

    /// <summary>
    /// 支持还没确认时收到的 Resize 请求先挂这儿,确认后补发一次。
    /// 窗格布局可能先于首个 ExtendedDesktopSize 到达,不留这个就会错过第一次改分辨率。
    /// </summary>
    private int _pendingWidth;
    private int _pendingHeight;
    private volatile bool _alive;
    private Thread? _loop;

    public event Action<RemoteFrame>? Frame;
    public event Action<string>? Status;
    public event Action<int>? Closed;

    /// <summary>服务端在 ServerInit 里报的名字,状态栏用。</summary>
    public string ServerName { get; private set; } = string.Empty;

    public bool IsAlive => _alive;
    public int Width => _width;
    public int Height => _height;

    private VncClient(HostLink link, Action<string> log)
    {
        _link = link;
        _stream = link.Stream;
        _reader = new VncReader(_stream);
        _writer = new VncWriter(_stream);
        _log = log;
    }

    /// <summary>测试用:拿任意流走完握手,不碰真实网络。</summary>
    internal VncClient(Stream stream, Action<string> log)
    {
        _stream = stream;
        _reader = new VncReader(stream);
        _writer = new VncWriter(stream);
        _log = log;
    }

    /// <summary>
    /// 连一台 VNC 服务端并完成握手。失败直接抛 VncException,消息可以直接给用户看。
    /// 返回时画面还没到,读线程已经起来了。
    /// </summary>
    /// <param name="proxy">设备挂的代理设置。为空直连;给了就走 SOCKS5 / HTTP CONNECT / 跳板机。</param>
    public static VncClient Connect(string host, int port, string password, Action<string> log,
        ProxyRecord? proxy = null)
    {
        HostLink link;
        try
        {
            link = ProxyConnector.Connect(host, port, TimeSpan.FromSeconds(8), proxy, log);
            log($"连路 {link.Route} → {host}:{port}");
        }
        catch (Exception ex) when (ex is not VncException)
        {
            throw new VncException($"连 {host}:{port} 失败: {ex.Message}", ex);
        }

        try
        {
            var client = new VncClient(link, log);
            client.Handshake(password);
            client.Start();
            return client;
        }
        catch
        {
            link.Dispose();
            throw;
        }
    }

    // ---- 握手 ----

    internal void Handshake(string password)
    {
        var banner = new byte[12];
        _reader.ReadExactly(banner);
        var text = Encoding.ASCII.GetString(banner);
        if (!text.StartsWith("RFB ", StringComparison.Ordinal) || text.Length < 12 || text[^1] != '\n')
            throw new VncException($"对端不是 VNC 服务端(收到 {text.Trim()})");

        // 版本号形如 003.008:只认前两段,后面不补零的写法(Debian 的一些服务端)也容忍。
        var ver = text[4..11].Split('.');
        if (ver.Length != 2 || !int.TryParse(ver[0], out var major) || !int.TryParse(ver[1], out var minor))
            throw new VncException($"看不懂的 VNC 版本: {text.Trim()}");

        var (useMajor, useMinor) = major > 3 ? (3, 8) : (major, Math.Min(minor, 8));
        _writer.Raw(Encoding.ASCII.GetBytes($"RFB {useMajor:000}.{useMinor:000}\n"));
        _writer.Flush();
        _log($"VNC 版本协商: 服务端 {text.Trim()} → 使用 {useMajor}.{useMinor}");

        var security = NegotiateSecurity(useMajor, useMinor, password);

        // SecurityResult:3.8 里 None 也有;3.3/3.7 只有 VNC 认证才有;Tight 一律有。
        var hasResult = security == 2 || security == 16 || (useMajor == 3 && useMinor >= 8);
        if (hasResult)
        {
            var result = _reader.S32();
            if (result != 0)
            {
                var reason = useMinor >= 8 ? _reader.Reason() : string.Empty;
                throw new VncException(string.IsNullOrEmpty(reason) ? "VNC 认证失败(密码不对)" : $"VNC 认证失败: {reason}");
            }
        }

        _writer.U8(1); // ClientInit: shared=1,别人已经连着的会话也允许我们进
        _writer.Flush();

        _width = _reader.U16();
        _height = _reader.U16();
        if (_width <= 0 || _height <= 0 || _width > 16384 || _height > 16384)
            throw new VncException($"服务端报的桌面尺寸不合理: {_width}x{_height}");

        var pixelFormat = new byte[16];
        _reader.ReadExactly(pixelFormat);
        if (pixelFormat[3] == 0)
            throw new VncException("服务端用的是调色板模式,这里只支持真彩色");

        var nameLength = _reader.S32();
        ServerName = nameLength is > 0 and < 4096 ? _reader.Ascii(nameLength) : string.Empty;

        _pixels = new byte[_width * _height * 4];

        SendPixelFormat();
        SendEncodings();
        _alive = true;
        _log($"VNC 已连上 {ServerName} {_width}x{_height}");
        Status?.Invoke($"已连上 {(_width > 0 ? $"{_width}x{_height}" : string.Empty)}");
    }

    /// <summary>返回选中的安全类型:1 = 无认证,2 = VNC 认证,16 = Tight(内层再谈子认证)。</summary>
    private int NegotiateSecurity(int major, int minor, string password)
    {
        int security;
        if (major == 3 && minor >= 7)
        {
            var count = _reader.U8();
            if (count == 0)
                throw new VncException($"服务端拒绝连接: {_reader.Reason()}");

            var types = new byte[count];
            _reader.ReadExactly(types);

            if (Array.IndexOf(types, (byte)2) >= 0)
                security = 2;
            else if (Array.IndexOf(types, (byte)1) >= 0)
                security = 1;
            else if (Array.IndexOf(types, (byte)16) >= 0)
                security = 16;
            else
                throw new VncException($"服务端只提供不支持的认证方式: {string.Join(",", types)}");

            _writer.U8((byte)security);
            _writer.Flush();

            if (security == 16)
            {
                NegotiateTight(password);
                return security;
            }
        }
        else
        {
            security = _reader.S32();
            if (security == 0)
                throw new VncException($"服务端拒绝连接: {_reader.Reason()}");
            if (security != 1 && security != 2)
                throw new VncException($"服务端要求的认证方式(类型 {security})不支持");
        }

        if (security == 2)
        {
            if (string.IsNullOrEmpty(password))
                throw new VncException("服务端要求 VNC 密码,但当前没有提供");

            var challenge = new byte[16];
            _reader.ReadExactly(challenge);
            _writer.Raw(VncAuth.Respond(password, challenge));
            _writer.Flush();
        }

        return security;
    }

    /// <summary>
    /// Tight(16) 的内层协商:先隧道能力表,再子认证能力表,两段都是
    /// U32 计数 + 每行 16 字节的能力描述(code U32 + vendor 4 + name 8)。
    /// 计数为 0 表示空表 —— 此时协议规定客户端不发选择,直接进下一段。
    /// 隧道一律选「无隧道」(code 0);子认证优先 VNC 密码(2),其次无认证(1)。
    /// </summary>
    private void NegotiateTight(string password)
    {
        var tunnelCount = _reader.U32();
        if (tunnelCount is < 0 or > 64)
            throw new VncException($"Tight 隧道能力数量不合理: {tunnelCount}");

        var tunnels = new List<(int Code, string Vendor, string Name)>(tunnelCount);
        for (var i = 0; i < tunnelCount; i++)
            tunnels.Add(ReadCapability());

        if (tunnels.Count > 0)
        {
            if (tunnels.All(t => t.Code != 0))
                throw new VncException("Tight 服务端不提供「无隧道」选项,只支持: " +
                    string.Join(",", tunnels.Select(t => $"{t.Vendor}/{t.Name}")));
            _writer.S32(0); // 选无隧道:我们不做任何隧道封装
            _writer.Flush();
        }

        var authCount = _reader.U32();
        if (authCount is < 0 or > 64)
            throw new VncException($"Tight 认证能力数量不合理: {authCount}");

        var auths = new List<(int Code, string Vendor, string Name)>(authCount);
        for (var i = 0; i < authCount; i++)
            auths.Add(ReadCapability());

        int chosen;
        if (auths.Any(a => a.Code == 2))
            chosen = 2; // VNC 密码,和裸 VncAuth 同一套 challenge/DES
        else if (auths.Any(a => a.Code == 1))
            chosen = 1; // 无认证
        else
            throw new VncException("Tight 认证只提供了不支持的: " +
                string.Join(",", auths.Select(a => DescribeTightAuth(a.Code, a.Name))) +
                "。若是 RealVNC 系服务端,请在服务端把认证改为 VNC 密码后重试。");

        _writer.S32(chosen);
        _writer.Flush();
        _log($"VNC Tight 协商: 子认证选 {DescribeTightAuth(chosen, string.Empty)}");

        if (chosen == 2)
        {
            if (string.IsNullOrEmpty(password))
                throw new VncException("服务端要求 VNC 密码,但当前没有提供");

            var challenge = new byte[16];
            _reader.ReadExactly(challenge);
            _writer.Raw(VncAuth.Respond(password, challenge));
            _writer.Flush();
        }
    }

    /// <summary>Tight 能力行:code U32 大端 + vendor 4 字节 ASCII + name 8 字节 ASCII。</summary>
    private (int Code, string Vendor, string Name) ReadCapability()
    {
        var code = _reader.U32();
        var raw = new byte[12];
        _reader.ReadExactly(raw);
        var vendor = Encoding.ASCII.GetString(raw, 0, 4).TrimEnd('\0');
        var name = Encoding.ASCII.GetString(raw, 4, 8).TrimEnd('\0');
        return (code, vendor, name);
    }

    /// <summary>把 Tight 子认证能力翻译成人话,报错和日志都用。</summary>
    private static string DescribeTightAuth(int code, string name) => code switch
    {
        1 => "无认证",
        2 => "VNC 密码",
        129 => "Unix 用户名密码",
        _ when name.Contains("SRP", StringComparison.OrdinalIgnoreCase) =>
            $"RealVNC SRP 用户名密码认证({name})",
        _ => string.IsNullOrEmpty(name) ? $"代码 {code}" : $"{name}(代码 {code})",
    };

    private void SendPixelFormat()
    {
        lock (_sendLock)
        {
            // 统一要 32bpp/24 深度真彩色、BGRA 小端:服务端按这个格式发像素,
            // 我们就不用每帧做颜色转换。
            _writer.U8(0);
            _writer.U8(0);
            _writer.U8(0);
            _writer.U8(0);
            _writer.Raw(new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
            _writer.Flush();
        }
    }

    private void SendEncodings()
    {
        lock (_sendLock)
        {
            _writer.U8(2);
            _writer.U8(0);
            _writer.U16(8);
            // 偏好顺序:服务端从上往下挑第一个支持的。Tight 带宽最省,放最前;
            // ZRLE 次之(不支持 Tight 的服务端大多有它),再才是裸像素系。
            _writer.S32(EncodingTight);
            _writer.S32(EncodingZrle);
            _writer.S32(EncodingRaw);
            _writer.S32(EncodingCopyRect);
            _writer.S32(EncodingHextile);
            _writer.S32(EncodingDesktopSize);
            _writer.S32(EncodingExtendedDesktopSize);
            _writer.S32(EncodingLastRect);
            _writer.Flush();
        }
    }

    /// <summary>internal 是给测试留的缝:可单独起写/读线程验证发送不阻塞调用方。</summary>
    internal void Start()
    {
        _writerRunning = true;
        _writeLoop = new Thread(WriteLoop)
        {
            IsBackground = true,
            Name = "vnc-write",
        };
        _writeLoop.Start();

        _loop = new Thread(Pump)
        {
            IsBackground = true,
            Name = "vnc-read",
        };
        _loop.Start();
        RequestUpdate(incremental: false);
    }

    private void WriteLoop()
    {
        try
        {
            while (true)
            {
                var wrote = false;
                while (_outbox.TryDequeue(out var message))
                {
                    Interlocked.Decrement(ref _queuedMessages);
                    _writer.Raw(message);
                    wrote = true;
                }

                if (wrote)
                {
                    _writer.Flush();
                    var dropped = Interlocked.Exchange(ref _droppedMoves, 0);
                    if (dropped > 0)
                        _log($"VNC 发送队列积压已恢复,期间丢弃 {dropped} 条鼠标移动");
                }

                if (!_writerRunning && _outbox.IsEmpty)
                    break;

                _outWake.WaitOne(200);
            }
        }
        catch (Exception ex)
        {
            if (_alive)
                _log($"VNC 发送循环结束: {ex.Message}");
        }
    }

    // ---- 读循环 ----

    private void Pump()
    {
        try
        {
            while (_alive)
            {
                var type = _reader.U8();
                switch (type)
                {
                    case 0:
                        ReadFramebufferUpdate();
                        break;
                    case 1:
                        SkipColourMap();
                        break;
                    case 2:
                        break; // bell,不处理
                    case 3:
                        SkipServerCutText();
                        break;
                    default:
                        throw new VncException($"收到不认识的 VNC 消息类型 {type}");
                }
            }
        }
        catch (Exception ex)
        {
            if (_alive)
            {
                _log($"VNC 读循环结束: {ex.Message}");
                Status?.Invoke("连接断开: " + ex.Message);
            }
        }
        finally
        {
            var wasAlive = _alive;
            _alive = false;
            if (wasAlive)
                Closed?.Invoke(1);
        }
    }

    private void SkipColourMap()
    {
        _reader.U8();          // padding
        _reader.U16();         // first colour
        var count = _reader.U16();
        var scratch = new byte[count * 6];
        _reader.ReadExactly(scratch);
    }

    private void SkipServerCutText()
    {
        _reader.U8();
        _reader.U8();
        _reader.U8();
        var length = _reader.S32();
        if (length is > 0 and < 8 * 1024 * 1024)
        {
            var scratch = new byte[length];
            _reader.ReadExactly(scratch);
        }
    }

    /// <summary>internal 是给测试留的缝:脚本流摆好更新消息后直接喂进来解码。</summary>
    internal void ReadFramebufferUpdate()
    {
        _reader.U8(); // padding
        var count = _reader.U16();

        var minX = int.MaxValue;
        var minY = int.MaxValue;
        var maxX = -1;
        var maxY = -1;
        var resized = false;
        var done = false;

        for (var i = 0; i < count && !done; i++)
        {
            int x = _reader.U16();
            int y = _reader.U16();
            int w = _reader.U16();
            int h = _reader.U16();
            var encoding = _reader.S32();

            switch (encoding)
            {
                case EncodingRaw:
                    ReadRaw(x, y, w, h);
                    break;
                case EncodingCopyRect:
                {
                    int srcX = _reader.U16();
                    int srcY = _reader.U16();
                    CopyRect(x, y, w, h, srcX, srcY);
                    break;
                }
                case EncodingHextile:
                    ReadHextile(x, y, w, h);
                    break;
                case EncodingTight:
                {
                    var block = _tight.Read(_reader, w, h);
                    Blit(x, y, w, h, block, w * 4);
                    break;
                }
                case EncodingZrle:
                {
                    var block = _zrle.Read(_reader, w, h);
                    Blit(x, y, w, h, block, w * 4);
                    break;
                }
                case EncodingDesktopSize:
                    ApplyDesktopSize(w, h);
                    resized = true;
                    break;
                case EncodingExtendedDesktopSize:
                    // 头部的 w/h 是新的帧缓冲尺寸;矩形数据里是屏幕表。
                    // 初次上报当前尺寸时不算变(返回 false),只是让我们学到「支持改分辨率」。
                    if (ReadExtendedDesktopSize(w, h))
                        resized = true;
                    break;
                case EncodingLastRect:
                    done = true;
                    continue;
                default:
                    throw new VncException($"服务端用了没协商的编码 {encoding}");
            }

            if (encoding == EncodingDesktopSize || encoding == EncodingExtendedDesktopSize)
                continue;

            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x + w);
            maxY = Math.Max(maxY, y + h);
        }

        if (!_desktopResizeSupportChecked)
        {
            _desktopResizeSupportChecked = true;
            if (!_supportsExtendedDesktopSize)
                _log("VNC 服务端不支持 ExtendedDesktopSize,固定分辨率将整窗适配");
        }

        if (resized)
        {
            PushFrame(0, 0, _width, _height, resized: true);
            RequestUpdate(incremental: false);
            return;
        }

        if (maxX > minX && maxY > minY)
            PushFrame(minX, minY, maxX - minX, maxY - minY, resized: false);

        RequestUpdate(incremental: true);
    }

    private void ApplyDesktopSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            throw new VncException($"服务端改的尺寸不合理: {width}x{height}");

        _width = width;
        _height = height;
        _pixels = new byte[width * height * 4];
    }

    /// <summary>
    /// 读一个 ExtendedDesktopSize(-228) 矩形。
    ///
    /// 矩形头部的 x/y 是结果码/变更来源(这里用不上),w/h 是新的帧缓冲尺寸;
    /// 矩形数据是 U8 屏幕数 + 3 字节填充 + 每屏 16 字节(id U32 + x S16 + y S16 + w U16 + h U16 + flags U32)。
    /// 数据必须整块读掉,否则流就错位了。
    ///
    /// 收到它就证明服务端支持改分辨率 —— 记下第一个屏幕 id 供 SetDesktopSize 回填,
    /// 并把之前挂起的 Resize 请求补发。返回 true 表示尺寸真的变了(要重建画布);
    /// 初次上报当前尺寸时返回 false。
    /// </summary>
    private bool ReadExtendedDesktopSize(int width, int height)
    {
        var screenCount = _reader.U8();
        Span<byte> pad = stackalloc byte[3];
        _reader.ReadExactly(pad);

        if (screenCount is > 0 and <= 64)
        {
            for (var i = 0; i < screenCount; i++)
            {
                var id = _reader.U32();
                var rest = new byte[12]; // x/y/w/h/flags,布局用不上,只为了把流读齐。
                _reader.ReadExactly(rest);
                if (i == 0)
                    _screenId = id;
            }
        }

        if (!_supportsExtendedDesktopSize)
        {
            _supportsExtendedDesktopSize = true;
            _log("VNC 服务端支持 ExtendedDesktopSize,可协商改分辨率");

            // 支持刚确认:把之前挂起、且与当前尺寸不同的请求补发出去。
            if (_pendingWidth > 0 && _pendingHeight > 0 &&
                (_pendingWidth != width || _pendingHeight != height))
            {
                var (pw, ph) = (_pendingWidth, _pendingHeight);
                _pendingWidth = _pendingHeight = 0;
                SendSetDesktopSize(pw, ph);
            }
        }

        _pendingWidth = _pendingHeight = 0;

        if (width <= 0 || height <= 0 || width > 16384 || height > 16384)
            return false;
        if (width == _width && height == _height)
            return false;

        ApplyDesktopSize(width, height);
        return true;
    }

    private void ReadRaw(int x, int y, int w, int h)
    {
        var stride = w * 4;
        var buffer = new byte[stride * h];
        _reader.ReadExactly(buffer);
        Blit(x, y, w, h, buffer, stride);
    }

    private void CopyRect(int x, int y, int w, int h, int srcX, int srcY)
    {
        var stride = _width * 4;
        x = Math.Clamp(x, 0, _width);
        y = Math.Clamp(y, 0, _height);
        w = Math.Clamp(w, 0, _width - x);
        h = Math.Clamp(h, 0, _height - y);
        if (w <= 0 || h <= 0)
            return;

        // 源和目标可能重叠,先整块搬到临时缓冲再写回,省得按方向判断。
        var temp = new byte[w * 4 * h];
        var srcStride = stride;
        for (var row = 0; row < h; row++)
        {
            var sy = Math.Clamp(srcY + row, 0, _height - 1);
            var sx = Math.Clamp(srcX, 0, _width);
            var take = Math.Min(w, _width - sx) * 4;
            if (take > 0)
                Array.Copy(_pixels, sy * srcStride + sx * 4, temp, row * w * 4, take);
        }

        for (var row = 0; row < h; row++)
            Array.Copy(temp, row * w * 4, _pixels, (y + row) * stride + x * 4, w * 4);
    }

    private void Blit(int x, int y, int w, int h, byte[] source, int sourceStride)
    {
        var stride = _width * 4;
        x = Math.Clamp(x, 0, _width);
        y = Math.Clamp(y, 0, _height);
        var copyW = Math.Clamp(w, 0, _width - x);
        var copyH = Math.Clamp(h, 0, _height - y);
        if (copyW <= 0 || copyH <= 0)
            return;

        for (var row = 0; row < copyH; row++)
        {
            var destination = (y + row) * stride + x * 4;
            Array.Copy(source, row * sourceStride, _pixels, destination, copyW * 4);

            // 24 位真彩里第 4 个字节是填充,WPF 的 Bgra32 却当真当透明度用 ——
            // 不改成不透明,整块画面就是全透明的(看起来一片黑)。
            for (var i = destination + 3; i < destination + copyW * 4; i += 4)
                _pixels[i] = 0xFF;
        }
    }

    private void ReadHextile(int x, int y, int w, int h)
    {
        var background = _hextileBackground;
        var foreground = _hextileForeground;
        var tile = new byte[16 * 16 * 4];

        for (var top = 0; top < h; top += 16)
        {
            var tileH = Math.Min(16, h - top);
            for (var left = 0; left < w; left += 16)
            {
                var tileW = Math.Min(16, w - left);
                var sub = _reader.U8();

                if ((sub & HextileRaw) != 0)
                {
                    var raw = new byte[tileW * tileH * 4];
                    _reader.ReadExactly(raw);
                    Blit(x + left, y + top, tileW, tileH, raw, tileW * 4);
                    continue;
                }

                if ((sub & HextileBackground) != 0)
                    _reader.ReadExactly(background);
                if ((sub & HextileForeground) != 0)
                    _reader.ReadExactly(foreground);

                Array.Clear(tile);
                for (var row = 0; row < tileH; row++)
                    for (var col = 0; col < tileW; col++)
                        background.CopyTo(tile, (row * tileW + col) * 4);

                if ((sub & HextileAnySubrects) != 0)
                {
                    var count = _reader.U8();
                    for (var i = 0; i < count; i++)
                    {
                        // 不带 SubrectsColoured 时所有子矩形同色 = 前景色。
                        // 以前错拿背景色画,单色子矩形(文字笔画这类)就溶进底里看不见。
                        var colour = foreground;
                        if ((sub & HextileSubrectsColoured) != 0)
                        {
                            var raw = new byte[4];
                            _reader.ReadExactly(raw);
                            colour = raw;
                        }

                        var xy = _reader.U8();
                        var wh = _reader.U8();
                        var sx = xy >> 4;
                        var sy = xy & 0x0F;
                        var sw = (wh >> 4) + 1;
                        var sh = (wh & 0x0F) + 1;

                        for (var row = sy; row < Math.Min(sy + sh, tileH); row++)
                            for (var col = sx; col < Math.Min(sx + sw, tileW); col++)
                                colour.CopyTo(tile, (row * tileW + col) * 4);
                    }
                }

                Blit(x + left, y + top, tileW, tileH, tile, tileW * 4);
            }
        }
    }

    private void PushFrame(int x, int y, int w, int h, bool resized)
    {
        var stride = _width * 4;
        var block = new byte[w * 4 * h];
        for (var row = 0; row < h; row++)
            Array.Copy(_pixels, (y + row) * stride + x * 4, block, row * w * 4, w * 4);

        Frame?.Invoke(new RemoteFrame
        {
            X = x,
            Y = y,
            Width = w,
            Height = h,
            Block = block,
            ScreenWidth = _width,
            ScreenHeight = _height,
            Resized = resized,
        });
    }

    // ---- 发消息 ----

    private void RequestUpdate(bool incremental)
    {
        if (!_alive)
            return;

        var message = new byte[10];
        message[0] = 3;
        message[1] = incremental ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(6), (ushort)_width);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(8), (ushort)_height);
        Post(message, "VNC 请求更新失败");
    }

    public void RequestFullUpdate() => RequestUpdate(incremental: false);

    /// <summary>
    /// 请求服务端把帧缓冲改成窗格尺寸,做到 1:1 不缩放(画质最锐)。
    ///
    /// 走 RFB 的 ExtendedDesktopSize 扩展:客户端发 SetDesktopSize(251),
    /// 服务端支持就改分辨率并回一个 ExtendedDesktopSize(-228) 矩形确认。
    /// 支持还没确认时先把请求挂起(确认后补发);服务端不支持(从未回过 -228)
    /// 则退回等比缩放 —— 那时请求只是挂在 _pending 里,永远不会发出,和以前一样。
    /// </summary>
    public void Resize(int width, int height)
    {
        if (!_alive || width <= 0 || height <= 0)
            return;

        if (!_supportsExtendedDesktopSize)
        {
            // 首个 -228 还没到:记下来,确认支持后补发。
            _pendingWidth = width;
            _pendingHeight = height;
            return;
        }

        if (width == _width && height == _height)
            return;

        _pendingWidth = _pendingHeight = 0;
        SendSetDesktopSize(width, height);
    }

    /// <summary>
    /// 发 SetDesktopSize(251):新帧缓冲宽高 + 一张覆盖全屏的屏幕表(回填服务端给的屏幕 id)。
    /// </summary>
    private void SendSetDesktopSize(int width, int height)
    {
        var message = new byte[24];
        message[0] = 251;
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)height);
        message[6] = 1; // number-of-screens
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(8), _screenId);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(16), (ushort)width);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(18), (ushort)height);
        if (Post(message, "VNC 请求改分辨率失败"))
            _log($"VNC 请求改分辨率 → {width}x{height}");
    }

    public void SendKey(bool down, int keysym)
    {
        if (!_alive)
            return;

        var message = new byte[8];
        message[0] = 4;
        message[1] = down ? (byte)1 : (byte)0;
        BinaryPrimitives.WriteInt32BigEndian(message.AsSpan(4), keysym);
        Post(message, "VNC 发送按键失败");
    }

    public void SendPointer(int x, int y, int buttons)
    {
        if (!_alive)
            return;

        var prev = Interlocked.Exchange(ref _lastPointerButtons, buttons);
        // 只有按键状态没变的纯悬停移动才允许在队列积压时丢弃;按下/抬起必须送达。
        Post(PointerMessage(x, y, buttons), "VNC 发送鼠标失败", droppable: buttons == prev);
    }

    public void SendWheel(int x, int y, int buttons, int delta)
    {
        if (!_alive)
            return;

        // VNC 没有独立的滚轮消息:滚轮就是按键 4(上)/5(下) 的按下再抬起。
        var button = delta > 0 ? 4 : 5;
        var mask = buttons | 1 << (button - 1);
        Interlocked.Exchange(ref _lastPointerButtons, buttons);
        Post(PointerMessage(x, y, mask), "VNC 发送鼠标失败");
        Post(PointerMessage(x, y, buttons), "VNC 发送鼠标失败");
    }

    private byte[] PointerMessage(int x, int y, int buttons)
    {
        var message = new byte[6];
        message[0] = 5;
        message[1] = (byte)(buttons & 0xFF);
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(2), (ushort)Math.Max(0, Math.Min(x, _width - 1)));
        BinaryPrimitives.WriteUInt16BigEndian(message.AsSpan(4), (ushort)Math.Max(0, Math.Min(y, _height - 1)));
        return message;
    }

    /// <summary>
    /// 把一条消息交给写线程;写线程没起来(握手/单测)时退回原来的同步直写。
    /// 返回 false 表示没发出去(同步写失败或被当作冗余移动丢弃)。
    /// </summary>
    private bool Post(byte[] message, string failure, bool droppable = false)
    {
        if (!_writerRunning)
        {
            lock (_sendLock)
            {
                try
                {
                    _writer.Raw(message);
                    _writer.Flush();
                    return true;
                }
                catch (Exception ex)
                {
                    _log($"{failure}: {ex.Message}");
                    return false;
                }
            }
        }

        if (droppable && Volatile.Read(ref _queuedMessages) >= MaxQueuedMessages)
        {
            if (Interlocked.Increment(ref _droppedMoves) == 1)
                _log("VNC 发送队列积压,开始丢弃鼠标悬停移动");
            return false;
        }

        _outbox.Enqueue(message);
        Interlocked.Increment(ref _queuedMessages);
        _outWake.Set();
        return true;
    }

    public void Dispose()
    {
        _alive = false;
        _writerRunning = false;
        _outWake.Set();

        if (_writeLoop is { IsAlive: true } && _writeLoop != Thread.CurrentThread)
            _writeLoop.Join(300);

        if (_loop is { IsAlive: true } && _loop != Thread.CurrentThread)
            _loop.Join(500);

        // 关流就够:HostLink 会按反序把底下的 socket / 跳板隧道一起拆掉。
        _link?.Dispose();
        _tight.Dispose();
        _zrle.Dispose();
    }
}
