using System.Text;
using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 「让远端画面真的在动,然后测帧率」的对照实验。
///
/// 【为什么需要它】光是把鼠标在远端晃来晃去量不到帧率:
///   1. 光标形状走的是指针流(FASTPATH/POINTER_POSITION),根本不产生 GFX 帧;
///   2. 按住左键在桌面拖选,前提是桌面真的有 Explorer 在画选择框 ——
///      远端若是空白会话/锁屏,这一拖什么都不会发生。
/// 于是量出来的是「远端屏幕有多静止」,不是「我们的解码管线能跑多快」。
///
/// 【这里的做法】用 Win+R 打开运行框,让远端起一个**一直在变**的控制台窗口:
///   cmd /k for /L %i in (1,200000) do @echo %time% %i
/// 这个循环每轮往控制台打一行新内容,窗口内容一直在滚动 ——
/// 像素每时每刻都在变,服务端才肯持续重发 GFX 帧。
/// 这时量出来的帧率,才是「内容真的在变」时我们能吃下的帧率。
///
/// 用法: rdpcheck --gfxmotion &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;pass&gt; [秒] [宽] [高]
/// </summary>
internal static class GfxMotion
{
    private const int SuperL = 0xFFEB;
    private const int Return = 0xFF0D;
    private const int ShiftL = 0xFFE1;

    /// <summary>
    /// 远端跑的那个命令:控制台不停打新行。
    ///
    /// 【为什么是无限循环 (0,0,0)】for /L 的步长为 0 会一直循环;以前写 (1,200000)
    /// 这种有上限的循环,cmd 几秒内就跑到头停在最后一行,4 秒稳定期之后窗口已经
    /// 不动了,量出来 0 帧 —— 看着像激励没生效,其实是循环跑完了。
    /// </summary>
    private const string MotionCommand = "cmd /k for /L %i in (0,0,0) do @echo %time% %i";

    public static int Run(string host, int port, string user, string password, int seconds, int width, int height)
    {
        // 密码传 "-" 时从设备清单取(和主探针同一条路)。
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

        var perSecond = new int[seconds];
        var frameCount = 0;

        using var client = RdpClient.Connect(
            host, port, user, password,
            line =>
            {
                if (line.Contains("gfx", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("能力", StringComparison.Ordinal))
                    Console.WriteLine($"  {line}");
            },
            width: width, height: height,
            requestedProtocols: RdpProtocol.Tls | RdpProtocol.CredSsp | RdpProtocol.HybridEx);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        client.Frame += _ =>
        {
            var index = (int)clock.Elapsed.TotalSeconds;
            if (index >= 0 && index < perSecond.Length)
                perSecond[index]++;
            frameCount++;
        };

        // 等首帧 —— 服务端把初始桌面画完之前,后面的统计没有意义。
        var ready = DateTime.UtcNow.AddSeconds(15);
        while (frameCount == 0 && DateTime.UtcNow < ready && client.IsAlive)
            Thread.Sleep(100);

        Console.WriteLine($"首帧已到,开始让远端动起来({MotionCommand})…");

        // Win+R 打开运行框。
        client.SendKey(true, SuperL);
        client.SendKey(true, 0x72);       // r
        client.SendKey(false, 0x72);
        client.SendKey(false, SuperL);
        Thread.Sleep(1500);

        Type(client, MotionCommand);
        Thread.Sleep(500);
        client.SendKey(true, Return);
        client.SendKey(false, Return);

        // 让远端把窗口开出来,再重新计时 —— 开窗那几秒不算进帧率。
        Thread.Sleep(4000);
        Array.Clear(perSecond);
        frameCount = 0;
        clock.Restart();
        var started = DateTime.UtcNow;

        while ((DateTime.UtcNow - started).TotalSeconds < seconds)
            Thread.Sleep(100);

        Console.WriteLine();
        Console.WriteLine($"=== 远端画面持续变化,{seconds}s 窗口 ===");
        Console.WriteLine($"共 {frameCount} 帧,平均 {frameCount / (double)seconds:F1} fps");

        var sb = new StringBuilder("逐秒帧数: ");
        for (var i = 0; i < perSecond.Length; i++)
            sb.Append($"{perSecond[i]} ");
        Console.WriteLine(sb.ToString());

        // 峰值那一秒才是「管线能吞多快」的答案 —— 均值会被启动阶段的静默秒拉低。
        var peak = perSecond.Length == 0 ? 0 : perSecond.Max();
        Console.WriteLine($"峰值 {peak} fps(这一秒内解码并上屏了 {peak} 帧)");
        Console.WriteLine($"画面路径: {client.FramePath}");
        if (client.GfxStats is { } gfx)
            Console.WriteLine($"GFX 统计: {gfx}");
        return 0;
    }

    /// <summary>需要按住 Shift 才打得出来的符号:值 = 对应「不加 Shift」那个键的 keysym。</summary>
    private static readonly Dictionary<char, int> Shifted = new()
    {
        ['!'] = 0x31, ['@'] = 0x32, ['#'] = 0x33, ['$'] = 0x34, ['%'] = 0x35,
        ['^'] = 0x36, ['&'] = 0x37, ['*'] = 0x38, ['('] = 0x39, [')'] = 0x30,
        ['_'] = 0x2D, ['+'] = 0x3D, ['{'] = 0x5B, ['}'] = 0x5D, ['|'] = 0x5C,
        [':'] = 0x3B, ['"'] = 0x27, ['<'] = 0x2C, ['>'] = 0x2E, ['?'] = 0x2F,
        ['~'] = 0x60,
    };

    private static void Type(RdpClient client, string text)
    {
        foreach (var ch in text.ToLowerInvariant())
        {
            if (Shifted.TryGetValue(ch, out var shifted))
            {
                Combo(client, ShiftL, shifted);
                Thread.Sleep(40);
                continue;
            }

            var keysym = ch switch
            {
                ' ' => 0x20,
                '\\' => 0x5C,
                '.' => 0x2E,
                '/' => 0x2F,
                '-' => 0x2D,
                ';' => 0x3B,
                '=' => 0x3D,
                ',' => 0x2C,
                '`' => 0x60,
                '[' => 0x5B,
                ']' => 0x5D,
                '\'' => 0x27,
                _ when ch is >= 'a' and <= 'z' => ch,
                _ when ch is >= '0' and <= '9' => ch,
                _ => 0,
            };

            if (keysym == 0)
                continue;

            client.SendKey(true, keysym);
            client.SendKey(false, keysym);
            Thread.Sleep(40);
        }
    }

    private static void Combo(RdpClient client, int modifier, int key)
    {
        client.SendKey(true, modifier);
        client.SendKey(true, key);
        client.SendKey(false, key);
        client.SendKey(false, modifier);
    }
}
