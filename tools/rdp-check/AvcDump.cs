using System;
using System.IO;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 抓 AVC444/AVC444v2 的真实码流落盘 —— 合成算法必须对着真字节写,不能照着图猜。
///
/// 【为什么必须先抓真码流】
/// 规范 3.3.8.3.2/3.3.8.3.3 描述 YUV444 两视图的对应关系时,
/// 关键布局全在插图里(B1~B9 各块对应 Y444/U444/V444 的哪一半),
/// 文字只说「interleaving in the chroma subframe for B4 and B5 on an 8-line basis」。
/// 只看文字实现必然出错,必须拿真码流 + 已知颜色的画面反推。
///
/// 用法:
///   rdpcheck --avcdump &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;pass&gt; [输出目录]
/// </summary>
internal static class AvcDump
{
    internal static int Run(string host, int port, string user, string password, string outDir)
    {
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码。");
                return 2;
            }

            if (string.IsNullOrEmpty(user))
                user = storedUser;
            password = storedPassword;
        }

        Directory.CreateDirectory(outDir);

        var got = 0;

        // 报 10.4 档 + AVC_THINCLIENT(0x40):这是实测能让服务端真的发 H.264 的唯一组合。
        // 规范 2.2.3.7:AVC_THINCLIENT = 「客户端偏好 YUV444 模式的 H.264」。
        Environment.SetEnvironmentVariable("TALOS_CS_EARLY_FLAGS", "0143");
        RdpGfxProbe.CapsSetsOverride = new[]
        {
            (Version: 0x00080004u, Flags: 0u),          // 8.0
            (Version: 0x000A0400u, Flags: 0x00000040u), // 10.4 + AVC_THINCLIENT
        };

        using var client = RdpClient.Connect(
            host, port, user, password,
            line => { if (line.Contains("gfx") || line.Contains("Graphics") ||
                         line.Contains("能力") || line.Contains("解码统计"))
                        Console.WriteLine($"  {line}"); },
            width: 2560, height: 1440);

        client.H264BlockReceived += (codec, bytes) =>
        {
            var name = codec switch
            {
                RdpGfxWire.CodecAvc420 => "avc420",
                RdpGfxWire.CodecAvc444 => "avc444",
                RdpGfxWire.CodecAvc444v2 => "avc444v2",
                _ => $"codec{codec:X4}",
            };

            var path = Path.Combine(outDir, $"{name}-{got:D3}.bin");
            File.WriteAllBytes(path, bytes);
            Console.WriteLine($"抓到 {name} 码流 {bytes.Length} 字节 → {path}");
            got++;
        };

        // 持续产生输入,让服务端持续重绘 —— 静止桌面本来就不发帧。
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var input = new Thread(() =>
        {
            var x = 400;
            var y = 300;
            while (clock.Elapsed.TotalSeconds < 10)
            {
                x = 400 + (int)(300 * Math.Sin(clock.Elapsed.TotalSeconds * 2));
                y = 300 + (int)(200 * Math.Cos(clock.Elapsed.TotalSeconds * 3));
                try { client.SendPointer(x, y, 0); } catch { }
                Thread.Sleep(16);
            }
        })
        { IsBackground = true };
        input.Start();

        while (clock.Elapsed.TotalSeconds < 10)
            Thread.Sleep(100);

        Console.WriteLine($"共抓到 {got} 块 H.264 码流");
        return 0;
    }
}
