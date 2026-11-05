using System.Net;
using System.Net.Sockets;
using System.Text;
using TalosDesk.Sessions;

// TelnetSession 的对端模拟:发一遍典型协商,看客户端回什么、数据有没有被吃掉。
const int Port = 2323;
var listener = new TcpListener(IPAddress.Loopback, Port);
listener.Start();

var serverLog = new StringBuilder();
var clientText = new StringBuilder();

var session = new TelnetSession("127.0.0.1", Port, 120, 40, line => serverLog.AppendLine("[log] " + line));
session.Output += bytes => clientText.Append(Encoding.UTF8.GetString(bytes));
session.Exited += code => serverLog.AppendLine($"[exited] {code}");

using var client = listener.AcceptTcpClient();
var stream = client.GetStream();

// 1) 设备要求我们报终端类型,然后发一段横幅。
stream.Write([0xFF, 0xFD, 0x18]);
stream.Write(Encoding.ASCII.GetBytes("Banner: switch-01\r\n"));
await Task.Delay(400);

// 2) 设备索要终端类型:应该是 IAC SB 24 1 IAC SE。
stream.Write([0xFF, 0xFA, 0x18, 0x01, 0xFF, 0xF0]);
await Task.Delay(300);

// 3) 设备问窗口大小:应该回 IAC WILL 31 + IAC SB 31 ... IAC SE。
stream.Write([0xFF, 0xFD, 0x1F]);
await Task.Delay(300);

// 4) 设备说「我要开回显」,我们应该 DO;说「你关掉 X」,我们应该 DONT。
stream.Write([0xFF, 0xFB, 0x01]);
stream.Write([0xFF, 0xFB, 0x22]);
await Task.Delay(300);

// 5) 数据里的 IAC IAC 是一个真实的 0xFF,不能被当成命令。
stream.Write([0x41, 0xFF, 0xFF, 0x42]);
await Task.Delay(300);

// 6) 我们敲一个命令过去,设备端收到的应该逐字节一致。
session.Write("show version\r\n");
session.Write([0x5A, 0xFF, 0x5A]);
session.Resize(100, 30);
await Task.Delay(400);

var received = new List<byte>();
stream.ReadTimeout = 400;
var buffer = new byte[4096];
try
{
    while (true)
    {
        var n = stream.Read(buffer, 0, buffer.Length);
        if (n <= 0)
            break;
        received.AddRange(buffer[..n]);
    }
}
catch (IOException)
{
    // 读超时:协商该发的都发完了。
}

client.Close();
session.Dispose();
await Task.Delay(200);

Console.WriteLine("== 客户端收到的文本 ==");
Console.WriteLine(Escape(clientText.ToString()));
Console.WriteLine("== 客户端发回的字节 ==");
Console.WriteLine(string.Join(' ', received.Select(b => b.ToString("X2"))));
Console.WriteLine("== 会话日志 ==");
Console.WriteLine(serverLog.ToString());

static string Escape(string s) =>
    s.Replace("\r", "\\r").Replace("\n", "\\n").Replace("\u00ff", "\\xFF");
