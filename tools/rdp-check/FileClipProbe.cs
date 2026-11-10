using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 文件剪贴板的实机探针(MS-RDPECLIP 2.2.5):本机复制一个文件 → 远端桌面粘贴;
/// 远端把这个文件再复制一次 → 本机取回、逐字节比对。
///
/// 为什么用手势而不是敲路径:远端的输入法时不时吃掉键盘输入(见 <see cref="ClipboardProbe"/>
/// 里那段)。这里不靠桌面:桌面上残留的窗口会把 Win+D 抢回去(实测 Ctrl+V 粘到「快速访问」里,
/// 远端反复重发清单请求却永远取不到内容)。改走资源管理器:Win+E → Ctrl+L → 敲绝对路径 → 回车,
/// 目标是**必定可写**的下载目录 —— 粘上去的文件会在 Ctrl+C 之后被删掉。
///
/// 两个方向互为判据:远端粘不出东西,文件夹里就没有这个文件,后面 Ctrl+C 也就没什么可复制的,
/// 本机自然取不回内容 —— 所以「取回的字节和原件一模一样」这一条同时证明了两个方向。
///
/// 用法: rdpcheck --fileclip &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password&gt; [每步等待秒] [截图前缀]
/// </summary>
internal static class FileClipProbe
{
    private const int SuperL = 0xFFEB;
    private const int CtrlL = 0xFFE3;
    private const int ShiftL = 0xFFE1;
    private const int Return = 0xFF0D;
    private const int KeyC = 0x63;
    private const int KeyD = 0x64;
    private const int KeyE = 0x65;
    private const int KeyL = 0x6C;
    private const int KeyV = 0x76;
    private const int DeleteKey = 0xFF9F;

    /// <summary>远端的粘放目标。挑下载目录:必定存在、当前用户必定可写,不用管理员令牌。</summary>
    private const string RemoteFolder = @"c:\users\administrator\downloads";

    /// <summary>
    /// 标记文件大小。故意超过 64KB:一块 64KB,双方都得走好几轮 RANGE,
    /// 单块那点字节盖不到分块循环和偏移推进。
    /// </summary>
    private const int MarkerBytes = 300 * 1024;

    public static int Run(string host, int port, string user, string password,
        int stepSeconds, string shotPrefix)
    {
        var clipLines = new List<string>();
        var gotFiles = new List<string[]>();
        var gate = new object();
        var canvas = new ProbeCanvas();

        // 标记文件:名字以 z 开头(桌面按字母定位要用),内容带随机串,取回来能逐字节比对。
        var marker = $"talos-file-{Guid.NewGuid():N}";
        var fileName = $"ztalos-l2r-{Guid.NewGuid().ToString("N")[..8]}.txt";
        var localPath = Path.Combine(Path.GetTempPath(), fileName);
        var content = new System.Text.StringBuilder(MarkerBytes + marker.Length + 1);
        while (content.Length < MarkerBytes)
            content.Append(marker).Append('\n');
        content.Append(marker).Append('\n');
        File.WriteAllText(localPath, content.ToString());
        var original = File.ReadAllBytes(localPath);
        Console.WriteLine($"本机标记文件:{localPath}({original.Length} 字节)");

        using var client = RdpClient.Connect(host, port, user, password, line =>
        {
            Console.WriteLine($"  {line}");
            if (line.Contains("cliprdr", StringComparison.OrdinalIgnoreCase))
                lock (gate) clipLines.Add(line);
        });

        client.Frame += canvas.Apply;

        // 文件流程的字段摆法只能拿线上字节对:远端那条 FILECONTENTS_REQUEST 到底长什么样,
        // 日志里只看得见我们自己的应答 —— 把入站原始帧也记下来。
        client.DumpChannelData = true;

        client.ClipboardFilesFromRemote += files =>
        {
            lock (gate) gotFiles.Add(files.ToArray());
            Console.WriteLine($"[远端→本机] 拿到 {files.Count} 条文件:" + string.Join(", ", files.Select(Path.GetFileName)));
        };

        Console.WriteLine($"会话已建立(桌面 {client.Width}x{client.Height}),等首帧…");
        var until = DateTime.UtcNow.AddSeconds(15);
        while (canvas.Width == 0 && DateTime.UtcNow < until && client.IsAlive)
            Thread.Sleep(100);
        Wait(client, 2);
        canvas.Save($"{shotPrefix}-00-desktop.png");

        // ---- 本机 → 远端 ----
        Console.WriteLine();
        Console.WriteLine($"① 本机把文件清单报出去:{fileName}");
        lock (gate) clipLines.Clear();
        client.OfferClipboard("", new[] { localPath });
        Wait(client, 3);
        DumpClipLines(gate, clipLines, "①");

        Console.WriteLine("② 远端 Win+E 开资源管理器,Ctrl+L 敲路径回车,Ctrl+V 把文件粘进去…");
        lock (gate) clipLines.Clear();
        Combo(client, SuperL, KeyE);
        Wait(client, 3);
        Combo(client, CtrlL, KeyL);
        Wait(client, 1);
        Type(client, RemoteFolder);
        Tap(client, Return);
        Wait(client, 3);
        var before = (byte[])canvas.Pixels.Clone();
        Combo(client, CtrlL, KeyV);
        Wait(client, stepSeconds + 2);
        var after = Step(canvas, before, $"{shotPrefix}-01-remote-paste.png");

        var offered = false;
        var pulled = false;
        lock (gate)
        {
            offered = clipLines.Any(l => l.Contains("已把本机文件清单交给远端"));
            pulled = clipLines.Any(l => l.Contains("开始分块取本机文件") || l.Contains("已把整个"));
            // 大文件靠多轮 RANGE:数一下给了几块内容应答,顺便看清分块确实跑满了。
            var chunks = clipLines.Count(l => l.Contains("类型 0x0009"));
            Console.WriteLine(offered && pulled
                ? $"★ 本机→远端:远端来要了文件清单,也把内容取走了({chunks} 块应答)"
                : offered
                    ? "[结果] 本机→远端:清单给了,内容没来要(远端拿到清单但没取内容)"
                    : $"[结果] 本机→远端:远端没来要文件清单(格式表{(clipLines.Any(l => l.Contains("服务端已收下本机格式表")) ? "它收了" : "没应答")})");
        }
        DumpClipLines(gate, clipLines, "②");

        // ---- 远端 → 本机 ----
        Console.WriteLine();
        Console.WriteLine("③ 刚粘上去的文件还是选中状态,Ctrl+C 复制它…");
        lock (gate) clipLines.Clear();
        Combo(client, CtrlL, KeyC);
        Wait(client, stepSeconds + 4);
        Step(canvas, after, $"{shotPrefix}-02-remote-copy.png");

        // ---- 清理:那个文件还是选中状态,Delete 送进回收站 ----
        Tap(client, DeleteKey);
        Wait(client, 1);

        Console.WriteLine();
        lock (gate)
        {
            if (gotFiles.Count == 0)
            {
                Console.WriteLine("[结果] 远端→本机:一条文件都没取回" +
                    (clipLines.Any(l => l.Contains("远端复制了文件")) ? "(服务端报了文件,但我们没取成)" : "(服务端连文件格式表都没推)"));
            }
            else
            {
                var fetched = gotFiles[^1].FirstOrDefault(File.Exists);
                if (fetched is null)
                {
                    Console.WriteLine("[结果] 远端→本机:清单回来了,但没有一条落成文件");
                }
                else
                {
                    var bytes = File.ReadAllBytes(fetched);
                    var same = bytes.AsSpan().SequenceEqual(original);
                    Console.WriteLine(same
                        ? $"★ 远端→本机:取回的 {Path.GetFileName(fetched)} 和原件逐字节相同({bytes.Length} 字节)—— 两个方向都通了"
                        : $"△ 远端→本机:取回了 {Path.GetFileName(fetched)},{bytes.Length} 字节,和原件({original.Length} 字节)对不上");
                }
            }

            DumpClipLines(gate, clipLines, "③");
        }

        Console.WriteLine("远端下载目录里的那个文件已按 Delete 送进回收站,探针留下的临时目录自己清理即可。");
        return 0;
    }

    private static void DumpClipLines(object gate, List<string> clipLines, string stage)
    {
        lock (gate)
        {
            Console.WriteLine($"{stage} 之间的 cliprdr 日志共 {clipLines.Count} 行:");
            foreach (var line in clipLines)
                Console.WriteLine($"  · {line}");
        }
        Console.WriteLine();
    }

    /// <summary>存一张图、报一下和上一步差了多少个像素,然后把当前画面记成新的基准。</summary>
    private static byte[] Step(ProbeCanvas canvas, byte[] prev, string path)
    {
        canvas.Save(path);
        var changed = ChangedPixels(prev, canvas.Pixels);
        Console.WriteLine($"   画面较上一步变了 {changed} 个点" +
            (changed == 0 ? "(没动 —— 这一步的输入很可能没落地)" : ""));
        return (byte[])canvas.Pixels.Clone();
    }

    private static int ChangedPixels(byte[] before, byte[] now)
    {
        if (before.Length != now.Length)
            return int.MaxValue;

        var changed = 0;
        for (var i = 0; i + 3 < before.Length; i += 4)
            if (before[i] != now[i] || before[i + 1] != now[i + 1] || before[i + 2] != now[i + 2])
                changed++;
        return changed;
    }

    private static void Tap(RdpClient client, int key)
    {
        client.SendKey(true, key);
        Thread.Sleep(50);
        client.SendKey(false, key);
    }

    /// <summary>
    /// 敲一串字符。除了字母/数字/空格,还认路径里绕不开的几个标点:
    /// <c>:</c> 要按住 Shift(Shift+;)、<c>\</c> / <c>.</c> / <c>-</c> / <c>/</c> 直接发。
    /// </summary>
    private static void Type(RdpClient client, string text)
    {
        foreach (var ch in text.ToLowerInvariant())
        {
            var keysym = ch switch
            {
                >= 'a' and <= 'z' => (int)ch,
                >= '0' and <= '9' => (int)ch,
                ' ' => 0x20,
                ':' => 0x3B,          // Shift + ';'
                '\\' => 0x5C,
                '.' => 0x2E,
                '-' => 0x2D,
                '/' => 0x2F,
                '_' => 0x2D,          // Shift + '-'
                _ => -1,
            };
            if (keysym < 0)
                continue;

            var shift = ch is ':' or '_';
            if (shift)
            {
                client.SendKey(true, ShiftL);
                Thread.Sleep(20);
            }

            client.SendKey(true, keysym);
            Thread.Sleep(25);
            client.SendKey(false, keysym);

            if (shift)
            {
                Thread.Sleep(20);
                client.SendKey(false, ShiftL);
            }
            Thread.Sleep(25);
        }
    }

    private static void Combo(RdpClient client, int modifier, int key)
    {
        client.SendKey(true, modifier);
        Thread.Sleep(50);
        client.SendKey(true, key);
        Thread.Sleep(50);
        client.SendKey(false, key);
        Thread.Sleep(50);
        client.SendKey(false, modifier);
    }

    private static void Wait(RdpClient client, int seconds)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline)
        {
            if (!client.IsAlive)
            {
                Console.WriteLine("会话已断开,探针提前结束。");
                return;
            }
            Thread.Sleep(100);
        }
    }
}
