using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// 连上远端、等首帧,然后发 Win+L 把工作站锁屏。
/// 只为复现「锁屏那种静态全屏爆发刷新」这一场景,方便验证实时渲染丢帧的修复。
/// </summary>
internal static class LockWorkstation
{
    private const int SuperL = 0xFFEB;
    private const int KeyL = 0x6C;

    public static int Run(string host, int port, string user, string password)
    {
        var sawFrame = false;
        using var client = RdpClient.Connect(host, port, user, password,
            line => Console.WriteLine($"  {line}"));

        client.Frame += _ => sawFrame = true;

        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (!sawFrame && DateTime.UtcNow < deadline)
            Thread.Sleep(200);

        if (!sawFrame)
        {
            Console.WriteLine("没等到首帧,锁屏中止。");
            return 1;
        }

        Console.WriteLine("首帧已到,发送 Win+L 锁屏…");
        client.SendKey(true, SuperL);
        Thread.Sleep(60);
        client.SendKey(true, KeyL);
        Thread.Sleep(60);
        client.SendKey(false, KeyL);
        Thread.Sleep(60);
        client.SendKey(false, SuperL);

        // 给锁屏画面一点时间画出来再断开。
        Thread.Sleep(3000);
        Console.WriteLine("已发送 Win+L,断开。远端应处于锁屏。");
        return 0;
    }
}
