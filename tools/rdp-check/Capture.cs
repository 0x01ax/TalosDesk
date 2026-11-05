using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 抓一次包,把服务端发的所有 TS_BITMAP_DATA 原样存盘。
///
/// 服务器连太勤会被限流,所以要一次抓全,之后全部离线分析。
/// 文件格式:每条报文写成 [4 字节长度][原始字节],顺序拼接。
/// </summary>
internal static class Capture
{
    public static int Run(string host, int port, string user, string password,
        int width, int height, string path, int seconds)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");

        using var file = new FileStream(path, FileMode.Create, FileAccess.Write);
        using var writer = new BinaryWriter(file);

        var count = 0;
        var bytes = 0L;

        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"), width: width, height: height);

        client.RawBitmapData = raw =>
        {
            writer.Write(raw.Length);
            writer.Write(raw);
            count++;
            bytes += raw.Length + 4;
        };

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
            Thread.Sleep(200);

        writer.Flush();
        Console.WriteLine();
        Console.WriteLine($"抓到 {count} 条 TS_BITMAP_DATA,共 {bytes} 字节 → {path}");

        return 0;
    }
}
