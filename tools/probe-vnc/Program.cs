using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using TalosDesk.Remote;
using TalosDesk.Vnc;

// VNC 客户端的端到端探针:
//   A. VNC 认证的 DES 应答,用 .NET 的 TripleDES(单 DES 等价)独立复算交叉验证;
//   B. 本地起一个假 VNC 服务端,把 RFB 3.8 全流程走一遍,逐字段比对客户端发回的字节;
//   C. 发三帧(Raw + Hextile + LastRect / CopyRect / DesktopSize),验证解码后的像素;
//   D. 校验客户端发回的 KeyEvent / PointerEvent / 滚轮字节;
//   E. 负例:口令错误的 SecurityResult 要抛出带原因的异常。
// 带 serve 参数时不跑自检,改成常驻假桌面:供界面里「手动连接 → VNC」实测用。
if (args.Length > 0 && args[0] == "serve")
    return PreviewServer.Run(args.Length > 1 ? int.Parse(args[1]) : 15930);

const string Password = "secret";
var challenge = new byte[16];
for (var i = 0; i < challenge.Length; i++)
    challenge[i] = (byte)(0x10 + i);

var failures = 0;
void Check(string name, bool ok)
{
    Console.WriteLine($"  {(ok ? "OK  " : "FAIL")}  {name}");
    if (!ok)
        failures++;
}

// ---- A. DES 应答交叉验证 ----
var mine = VncAuth.Respond(Password, challenge);
var reference = DesCheck.Respond(Password, challenge);
Check("VNC 认证应答与独立 DES 实现一致", mine.AsSpan().SequenceEqual(reference));

// ---- B/C/D. 端到端 ----
const int Port = 15920;
var server = new FakeServer();
var listener = new TcpListener(IPAddress.Loopback, Port);
listener.Start();
var serverThread = new Thread(() => server.Run(listener, challenge, Password)) { IsBackground = true };
serverThread.Start();

VncClient client;
try
{
    client = VncClient.Connect("127.0.0.1", Port, Password, _ => { });
}
catch (Exception ex)
{
    Console.WriteLine($"客户端连不上探针服务端: {ex}");
    listener.Stop();
    return 1;
}

var gate = new object();
var screen = Array.Empty<byte>();
var screenWidth = 0;
var screenHeight = 0;
var frames = 0;
var resizedSeen = false;

client.Frame += frame =>
{
    lock (gate)
    {
        if (frame.Resized || screenWidth != frame.ScreenWidth || screenHeight != frame.ScreenHeight)
        {
            screenWidth = frame.ScreenWidth;
            screenHeight = frame.ScreenHeight;
            screen = new byte[screenWidth * screenHeight * 4];
            resizedSeen |= frame.Resized;
        }

        for (var row = 0; row < frame.Height; row++)
            Array.Copy(frame.Block, row * frame.Width * 4, screen, ((frame.Y + row) * screenWidth + frame.X) * 4, frame.Width * 4);

        frames++;
    }
};

var statusText = string.Empty;
client.Status += text => statusText = text;

var deadline = DateTime.UtcNow.AddSeconds(10);
while (true)
{
    lock (gate)
    {
        if (frames >= 3)
            break;
    }

    if (DateTime.UtcNow > deadline)
        break;
    Thread.Sleep(50);
}

client.SendKey(true, 0x61);
client.SendPointer(10, 20, 1);
client.SendWheel(10, 20, 0, 120);
Thread.Sleep(600);
client.Dispose();
serverThread.Join(3000);
listener.Stop();

Console.WriteLine($"  状态: {statusText},收到 {frames} 帧,被服务端记录的输入 {server.Inputs.Count} 条");
Check("服务端收到的客户端版本串正确", server.VersionOk);
Check("客户端选了 VNC 认证(类型 2)", server.SecurityOk);
Check("客户端挑战应答字节正确", server.AuthOk);
Check("ClientInit 声明 shared=1", server.SharedOk);
Check("SetPixelFormat 为 32bpp/24 深真彩/BGRA", server.PixelFormatOk);
Check("SetEncodings 含 Raw/CopyRect/Hextile/DesktopSize/LastRect", server.EncodingsOk);
Check("收到三帧", frames >= 3);
Check("DesktopSize 触发了重建", resizedSeen);
Check("Raw 帧写对(0,0) 为红色", PixelIs(screen, screenWidth, 0, 0, 0, 0, 255));
Check("Hextile 子矩形写对(32,0) 为蓝色", PixelIs(screen, screenWidth, 32, 0, 255, 0, 0));
Check("Hextile 背景写对(40,4) 为黑色", PixelIs(screen, screenWidth, 40, 4, 0, 0, 0));
Check("CopyRect 搬对(40,40) 为红色", PixelIs(screen, screenWidth, 40, 40, 0, 0, 255));
Check("按键事件字节正确", server.Inputs.Exists(x => x == "key down=1 keysym=0x61"));
Check("鼠标事件字节正确", server.Inputs.Exists(x => x == "pointer buttons=1 x=10 y=20"));
Check("滚轮按下/抬起两个事件正确",
    server.Inputs.Exists(x => x == "pointer buttons=8 x=10 y=20")
    && server.Inputs.Exists(x => x == "pointer buttons=0 x=10 y=20"));

// ---- E. 负例:口令错误 ----
const int BadPort = 15921;
var bad = new BadPasswordServer();
var badListener = new TcpListener(IPAddress.Loopback, BadPort);
badListener.Start();
var badThread = new Thread(() => bad.Run(badListener, challenge)) { IsBackground = true };
badThread.Start();

var message = string.Empty;
try
{
    using var rejected = VncClient.Connect("127.0.0.1", BadPort, "wrong", _ => { });
    message = "没有抛异常";
}
catch (Exception ex)
{
    message = ex.Message;
}

badThread.Join(2000);
badListener.Stop();
Check("错误口令被识别并给出服务端原因", message.Contains("VNC 认证失败") && message.Contains("Authentication failure"));

Console.WriteLine();
Console.WriteLine(failures == 0 ? "全部通过" : $"{failures} 项未通过");
return failures == 0 ? 0 : 1;

// ---------------- 辅助 ----------------

static bool PixelIs(byte[] buffer, int width, int x, int y, byte b, byte g, byte r)
{
    if (buffer.Length == 0 || width <= 0)
        return false;

    var index = (y * width + x) * 4;
    if (index < 0 || index + 3 >= buffer.Length)
        return false;

    return buffer[index] == b && buffer[index + 1] == g && buffer[index + 2] == r;
}

/// <summary>独立实现:位序反转 + .NET TripleDES(三段同 key 等价单 DES)。</summary>
internal static class DesCheck
{
    public static byte[] Respond(string password, byte[] challenge)
    {
    var key = new byte[8];
    var raw = Encoding.Latin1.GetBytes(password);
    for (var i = 0; i < 8 && i < raw.Length; i++)
    {
        var value = raw[i];
        var reversed = 0;
        for (var bit = 0; bit < 8; bit++)
            if ((value & (1 << bit)) != 0)
                reversed |= 1 << (7 - bit);
        key[i] = (byte)reversed;
    }

    var triple = new byte[24];
    Array.Copy(key, 0, triple, 0, 8);
    Array.Copy(key, 0, triple, 8, 8);
    Array.Copy(key, 0, triple, 16, 8);

    // 不能用 TripleDES 拿同样的 key 重复三段 ——— 那是退化密钥,.NET 会直接拒。
    using var des = DES.Create();
    des.Mode = CipherMode.ECB;
    des.Padding = PaddingMode.None;
    des.Key = key;
    return des.CreateEncryptor().TransformFinalBlock(challenge, 0, challenge.Length);
    }
}

internal static class Wire
{
    public static void Write(Stream stream, byte[] data)
    {
        stream.Write(data, 0, data.Length);
        stream.Flush();
    }

    public static byte[] Read(Stream stream, int count)
    {
        var buffer = new byte[count];
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0)
                throw new EndOfStreamException($"对端关闭(还差 {count - read} 字节)");
            read += n;
        }

        return buffer;
    }

    public static bool TryRead(Stream stream, byte[] buffer, int count)
    {
        try
        {
            var read = 0;
            while (read < count)
            {
                var n = stream.Read(buffer, read, count - read);
                if (n <= 0)
                    return false;
                read += n;
            }

            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }

    public static void U16(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    public static void S32(Stream stream, int value)
    {
        stream.WriteByte((byte)(value >> 24));
        stream.WriteByte((byte)(value >> 16));
        stream.WriteByte((byte)(value >> 8));
        stream.WriteByte((byte)value);
    }

    public static int BE16(byte[] buffer, int offset) => (buffer[offset] << 8) | buffer[offset + 1];

    public static int BE32(byte[] buffer, int offset) =>
        (buffer[offset] << 24) | (buffer[offset + 1] << 16) | (buffer[offset + 2] << 8) | buffer[offset + 3];

    public static void U16To(List<byte> body, int value)
    {
        body.Add((byte)(value >> 8));
        body.Add((byte)value);
    }

    public static void S32To(List<byte> body, int value)
    {
        body.Add((byte)(value >> 24));
        body.Add((byte)(value >> 16));
        body.Add((byte)(value >> 8));
        body.Add((byte)value);
    }
}

/// <summary>假 VNC 服务端:严格按 RFB 3.8 的顺序发消息,并把客户端发来的字节记下来。</summary>
internal sealed class FakeServer
{
    public bool VersionOk;
    public bool SecurityOk;
    public bool AuthOk;
    public bool SharedOk;
    public bool PixelFormatOk;
    public bool EncodingsOk;
    public readonly List<string> Inputs = new();
    public string? Error;

    private int[] _encodings = [];

    public void Run(TcpListener listener, byte[] challenge, string password)
    {
        try
        {
            using var tcp = listener.AcceptTcpClient();
            tcp.NoDelay = true;
            var stream = tcp.GetStream();

            Wire.Write(stream, Encoding.ASCII.GetBytes("RFB 003.008\n"));
            var banner = Wire.Read(stream, 12);
            VersionOk = Encoding.ASCII.GetString(banner) == "RFB 003.008\n";

            Wire.Write(stream, new byte[] { 1, 2 }); // 一种安全类型:VNC 认证
            SecurityOk = Wire.Read(stream, 1)[0] == 2;

            Wire.Write(stream, challenge);
            var response = Wire.Read(stream, 16);
            AuthOk = response.AsSpan().SequenceEqual(DesCheck.Respond(password, challenge));

            Wire.S32(stream, 0); // SecurityResult: OK
            SharedOk = Wire.Read(stream, 1)[0] == 1;

            // ServerInit: 64x48,32bpp/24 深真彩,名字 probe-vnc
            Wire.U16(stream, 64);
            Wire.U16(stream, 48);
            Wire.Write(stream, new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
            Wire.S32(stream, 9);
            Wire.Write(stream, Encoding.ASCII.GetBytes("probe-vnc"));

            ReadPixelFormat(stream);
            ReadEncodings(stream);

            WaitUpdateRequest(stream);
            Thread.Sleep(250); // 给探针订阅 Frame 事件的时间
            // 尺寸变化要排在最前:客户端收到 DesktopSize 会清空自己的缓冲再要一次全量,
            // 放最后会把前面画的像素全抹掉,后面的像素检查就成了空缓冲假象。
            SendResize(stream);

            WaitUpdateRequest(stream);
            SendFrame1(stream);

            WaitUpdateRequest(stream);
            SendFrame2(stream);

            ReadInputs(stream);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
    }

    private void ReadPixelFormat(Stream stream)
    {
        var head = Wire.Read(stream, 4);
        var format = Wire.Read(stream, 16);
        PixelFormatOk = head[0] == 0
            && format[0] == 32 && format[1] == 24 && format[2] == 0 && format[3] == 1
            && format[4] == 0 && format[5] == 255
            && format[6] == 0 && format[7] == 255
            && format[8] == 0 && format[9] == 255
            && format[10] == 16 && format[11] == 8 && format[12] == 0;
    }

    private void ReadEncodings(Stream stream)
    {
        var head = Wire.Read(stream, 4);
        var count = Wire.BE16(head, 2);
        var encodings = new int[count];
        for (var i = 0; i < count; i++)
            encodings[i] = Wire.BE32(Wire.Read(stream, 4), 0);

        _encodings = encodings;
        EncodingsOk = encodings.Length == 5
            && Array.IndexOf(encodings, 0) >= 0
            && Array.IndexOf(encodings, 1) >= 0
            && Array.IndexOf(encodings, 5) >= 0
            && Array.IndexOf(encodings, -223) >= 0
            && Array.IndexOf(encodings, -224) >= 0;
    }

    private static void WaitUpdateRequest(Stream stream)
    {
        while (true)
        {
            var type = Wire.Read(stream, 1)[0];
            switch (type)
            {
                case 3:
                    Wire.Read(stream, 9);
                    return;
                case 0:
                    Wire.Read(stream, 19);
                    break;
                case 2:
                    var head = Wire.Read(stream, 3);
                    var count = Wire.BE16(head, 1);
                    Wire.Read(stream, count * 4);
                    break;
                case 4:
                    Wire.Read(stream, 7);
                    break;
                case 5:
                    Wire.Read(stream, 5);
                    break;
                default:
                    throw new Exception($"没料到的客户端消息类型 {type}");
            }
        }
    }

    private void ReadInputs(Stream stream)
    {
        stream.ReadTimeout = 1500;
        var one = new byte[1];
        while (Wire.TryRead(stream, one, 1))
        {
            switch (one[0])
            {
                case 3:
                    Wire.Read(stream, 9);
                    break;
                case 4:
                    var key = Wire.Read(stream, 7);
                    Inputs.Add($"key down={key[0]} keysym=0x{Wire.BE32(key, 3):X}");
                    break;
                case 5:
                    var pointer = Wire.Read(stream, 5);
                    Inputs.Add($"pointer buttons={pointer[0]} x={Wire.BE16(pointer, 1)} y={Wire.BE16(pointer, 3)}");
                    break;
                case 0:
                    Wire.Read(stream, 19);
                    break;
                case 2:
                    var head = Wire.Read(stream, 3);
                    Wire.Read(stream, Wire.BE16(head, 1) * 4);
                    break;
                default:
                    throw new Exception($"没料到的客户端消息类型 {one[0]}");
            }
        }
    }

    private static void SendFrame1(Stream stream)
    {
        var body = new List<byte> { 0, 0 };
        body.Add(0);
        body.Add(3); // 3 个 rect:Raw + Hextile + LastRect

        // rect 1: (0,0) 32x32 Raw 纯红
        AddRectHead(body, 0, 0, 32, 32, 0);
        for (var i = 0; i < 32 * 32; i++)
            body.AddRange(new byte[] { 0, 0, 255, 0 });

        // rect 2: (32,0) 16x16 Hextile: 黑底 + 一个 8x8 蓝色子矩形
        AddRectHead(body, 32, 0, 16, 16, 5);
        body.Add(2 | 4 | 8 | 16);       // 背景+前景+有子矩形+彩色子矩形
        body.AddRange(new byte[] { 0, 0, 0, 0 });     // 背景黑
        body.AddRange(new byte[] { 0, 255, 0, 0 });   // 前景绿(这帧不用,但格式要走一遍)
        body.Add(1);                     // 1 个子矩形
        body.AddRange(new byte[] { 255, 0, 0, 0 });   // 蓝色(BGRA)
        body.Add(0x00);                  // x=0 y=0
        body.Add(0x77);                  // w=8 h=8

        // rect 3: LastRect,提前结束
        AddRectHead(body, 0, 0, 0, 0, -224);

        Wire.Write(stream, body.ToArray());
    }

    private static void SendFrame2(Stream stream)
    {
        var body = new List<byte> { 0, 0, 0, 1 };
        AddRectHead(body, 40, 40, 8, 8, 1);
        Wire.U16To(body, 0);  // srcX
        Wire.U16To(body, 0);  // srcY
        Wire.Write(stream, body.ToArray());
    }

    private static void SendResize(Stream stream)
    {
        var body = new List<byte> { 0, 0, 0, 1 };
        AddRectHead(body, 0, 0, 64, 64, -223);
        Wire.Write(stream, body.ToArray());
    }

    private static void AddRectHead(List<byte> body, int x, int y, int w, int h, int encoding)
    {
        Wire.U16To(body, x);
        Wire.U16To(body, y);
        Wire.U16To(body, w);
        Wire.U16To(body, h);
        Wire.S32To(body, encoding);
    }
}

/// <summary>
/// 常驻的假 VNC 桌面:只提供 None 认证,先发一张固定的彩条+棋盘桌面,
/// 之后每次增量刷新就挪一块黄方块 —— 用来在界面里看「连上 / 出画面 / 会刷新」。
/// 只在探针里用,不进产品构建。
/// </summary>
internal static class PreviewServer
{
    private const int ScreenWidth = 800;
    private const int ScreenHeight = 600;
    private const int MarkerSize = 16;

    public static int Run(int port)
    {
        var desktop = BuildDesktop();
        var listener = new TcpListener(IPAddress.Loopback, port);
        listener.Start();
        Console.WriteLine($"[serve] listening 127.0.0.1:{port}");

        while (true)
        {
            using var tcp = listener.AcceptTcpClient();
            tcp.NoDelay = true;
            try
            {
                Session(tcp.GetStream(), desktop);
                Console.WriteLine("[serve] session closed");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[serve] session dropped: {ex.Message}");
            }
        }
    }

    private static void Session(Stream stream, byte[] desktop)
    {
        Wire.Write(stream, Encoding.ASCII.GetBytes("RFB 003.008\n"));
        Wire.Read(stream, 12);

        Wire.Write(stream, new byte[] { 1, 1 }); // 只提供 None 认证
        Wire.Read(stream, 1);                    // 客户端选中的安全类型(None)
        Wire.S32(stream, 0);                      // SecurityResult:3.8 连 None 也要回一句
        var clientInit = Wire.Read(stream, 1);
        Console.WriteLine($"[serve] client connected shared={clientInit[0]}");

        Wire.U16(stream, ScreenWidth);
        Wire.U16(stream, ScreenHeight);
        Wire.Write(stream, new byte[] { 32, 24, 0, 1, 0, 255, 0, 255, 0, 255, 16, 8, 0, 0, 0, 0 });
        var name = Encoding.UTF8.GetBytes("TalosDesk probe desktop");
        Wire.S32(stream, name.Length);
        Wire.Write(stream, name);

        var painted = false;
        var markerX = 40;
        var markerY = ScreenHeight / 2;

        while (true)
        {
            var type = Wire.Read(stream, 1)[0];
            switch (type)
            {
                case 0: // SetPixelFormat
                    Wire.Read(stream, 19);
                    break;
                case 2: // SetEncodings
                    var head = Wire.Read(stream, 3);
                    Wire.Read(stream, Wire.BE16(head, 1) * 4);
                    break;
                case 3: // FramebufferUpdateRequest
                    var request = Wire.Read(stream, 9);
                    if (!painted || request[0] == 0)
                    {
                        SendUpdate(stream,
                            (desktop, 0, 0, ScreenWidth, ScreenHeight),
                            (Marker(), markerX, markerY, MarkerSize, MarkerSize));
                        painted = true;
                    }
                    else
                    {
                        // 擦掉旧位置、画到新位置,一次更新里两个矩形。
                        SendUpdate(stream, (Region(desktop, markerX, markerY), markerX, markerY, MarkerSize, MarkerSize));
                        markerX = 40 + (markerX - 40 + 12) % (ScreenWidth - 80);
                        SendUpdate(stream, (Marker(), markerX, markerY, MarkerSize, MarkerSize));
                        // 真实服务端只在画面变了才回,不会按请求不限速地发;这里跟着限一下,
                        // 否则客户端会陷入「收到一帧马上再要一帧」的死循环。
                        Thread.Sleep(40);
                    }
                    break;
                case 4: // KeyEvent
                    var key = Wire.Read(stream, 7);
                    Console.WriteLine($"key down={key[0]} keysym=0x{Wire.BE32(key, 3):X}");
                    break;
                case 5: // PointerEvent
                    var pointer = Wire.Read(stream, 5);
                    Console.WriteLine($"pointer buttons={pointer[0]} x={Wire.BE16(pointer, 1)} y={Wire.BE16(pointer, 3)}");
                    break;
                case 6: // ClientCutText
                    var cut = Wire.Read(stream, 7);
                    Wire.Read(stream, Wire.BE32(cut, 3));
                    break;
                default:
                    Console.WriteLine($"[serve] unexpected message {type}, closing");
                    return;
            }
        }
    }

    private static void SendUpdate(Stream stream, params (byte[] Pixels, int X, int Y, int W, int H)[] rects)
    {
        var body = new List<byte> { 0, 0 };
        Wire.U16To(body, rects.Length);
        foreach (var rect in rects)
        {
            Wire.U16To(body, rect.X);
            Wire.U16To(body, rect.Y);
            Wire.U16To(body, rect.W);
            Wire.U16To(body, rect.H);
            Wire.S32To(body, 0); // Raw(画面小,不值得为它写编码器)
            for (var row = 0; row < rect.H; row++)
                body.AddRange(new ArraySegment<byte>(rect.Pixels, row * rect.W * 4, rect.W * 4));
        }

        Wire.Write(stream, body.ToArray());
    }

    private static byte[] Region(byte[] source, int x, int y)
    {
        var buffer = new byte[MarkerSize * MarkerSize * 4];
        for (var row = 0; row < MarkerSize; row++)
            Array.Copy(source, ((y + row) * ScreenWidth + x) * 4, buffer, row * MarkerSize * 4, MarkerSize * 4);
        return buffer;
    }

    private static byte[] Marker()
    {
        var buffer = new byte[MarkerSize * MarkerSize * 4];
        for (var i = 0; i < buffer.Length; i += 4)
        {
            buffer[i] = 0;
            buffer[i + 1] = 255;
            buffer[i + 2] = 255;
            buffer[i + 3] = 0; // 纯黄(BGRA 里的 B=0 G=255 R=255)
        }

        return buffer;
    }

    /// <summary>上半是八色彩条,下半是棋盘格,每 40px 一条暗网格 —— 解码错位一眼就能看出来。</summary>
    private static byte[] BuildDesktop()
    {
        var pixels = new byte[ScreenWidth * ScreenHeight * 4];
        (byte R, byte G, byte B)[] bars =
        [
            (255, 255, 255), (255, 255, 0), (0, 255, 255), (0, 255, 0),
            (255, 0, 255), (255, 0, 0), (0, 0, 255), (0, 0, 0),
        ];

        for (var y = 0; y < ScreenHeight; y++)
        for (var x = 0; x < ScreenWidth; x++)
        {
            byte r, g, b;
            if (y < ScreenHeight * 2 / 3)
            {
                (r, g, b) = bars[x * bars.Length / ScreenWidth];
            }
            else
            {
                var value = ((x / 25) + (y / 25)) % 2 == 0 ? (byte)200 : (byte)40;
                (r, g, b) = (value, value, value);
            }

            if (x % 40 == 0 || y % 40 == 0)
                (r, g, b) = (60, 60, 60);

            var index = (y * ScreenWidth + x) * 4;
            pixels[index] = b;
            pixels[index + 1] = g;
            pixels[index + 2] = r;
        }

        return pixels;
    }
}

/// <summary>认证失败的服务端:SecurityResult=1 + 原因。</summary>
internal sealed class BadPasswordServer
{
    public void Run(TcpListener listener, byte[] challenge)
    {
        try
        {
            using var tcp = listener.AcceptTcpClient();
            var stream = tcp.GetStream();

            Wire.Write(stream, Encoding.ASCII.GetBytes("RFB 003.008\n"));
            Wire.Read(stream, 12);
            Wire.Write(stream, new byte[] { 1, 2 });
            Wire.Read(stream, 1);
            Wire.Write(stream, challenge);
            Wire.Read(stream, 16);

            Wire.S32(stream, 1); // SecurityResult: 失败
            var reason = Encoding.ASCII.GetBytes("Authentication failure");
            Wire.S32(stream, reason.Length);
            Wire.Write(stream, reason);
        }
        catch
        {
            // 客户端断开就算了
        }
    }
}
