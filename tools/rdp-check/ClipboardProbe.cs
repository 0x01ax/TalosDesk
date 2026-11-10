using TalosDesk.Rdp;
using TalosDesk.Remote;

namespace RdpCheck;

/// <summary>
/// cliprdr 剪贴板通道的实机探针。
///
/// 两边各走一遍:
///   远端 → 本机:远端复制一段标记文字,服务端应发 FORMAT_LIST,本端回 OK 再发 FORMAT_DATA_REQUEST,
///     取回的文本必须等于打进去的那行;
///   本机 → 远端:本端报 FORMAT_LIST,远端粘贴时服务端来 FORMAT_DATA_REQUEST,本端把标记文本交出去。
///
/// 一切结论只看通道日志说了什么,截图只是佐证 —— 通道上的报文不会说谎。
///
/// 记事本怎么起的、判据从哪来:前两轮真机栽在两件事上 ——
///   · Win+R 的运行框在这台机器上起不来,记事本根本没开;
///   · 记事本开起来之后,远端输入法是「中」,打进去的字母被拼音换成了汉字(截图里那句
///     「他咯是让了7被6145到3047打发」就是 "talos r2l 7b04..." 被拼音吃掉的样子),
///     于是「复制」到底有没有发生根本说不清。
/// 所以:Win+E 起窗口 → 地址栏敲 notepad 回车(地址栏不过输入法,这条已验通) →
/// Win+Up 最大化(别让资源管理器把字挡住) → Ctrl+Space 把输入法切到英文 → 再打字。
/// 「远端剪贴板到底有没有内容」不靠猜:另起一行 Ctrl+V,粘得出来就有内容 ——
/// 这时服务端还不发 FORMAT_LIST,才真是通道的问题。
///
/// 用法: rdpcheck --clip &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password&gt; [每步等待秒] [截图前缀]
/// </summary>
internal static class ClipboardProbe
{
    // X11 keysym。SendKey 走的是和产品里键盘一样的那条路。
    private const int SuperL = 0xFFEB;
    private const int AltL = 0xFFE9;
    private const int CtrlL = 0xFFE3;
    private const int Return = 0xFF0D;
    private const int UpKey = 0xFF52;
    private const int EndKey = 0xFF57;
    private const int Space = 0x20;
    private const int KeyE = 0x65;
    private const int KeyA = 0x61;
    private const int KeyC = 0x63;
    private const int KeyD = 0x64;
    private const int KeyV = 0x76;
    private const int PrintKey = 0xFF61;
    private const int ShiftL = 0xFFE1;

    /// <summary>
    /// 真机 PrintScreen 的按键序列:增强键盘上这个键实际发的是 Shift 前缀 + E0 37,
    /// 老式剪贴板查看器(含 rdpclip 的监视链)认这一套。裸发 E037 在部分镜像上不入链。
    /// </summary>
    private static void PrintScreen(RdpClient client)
    {
        client.SendKey(true, ShiftL);
        client.SendKey(true, PrintKey);
        client.SendKey(false, PrintKey);
        client.SendKey(false, ShiftL);
    }

    public static int Run(string host, int port, string user, string password,
        int stepSeconds, string shotPrefix, bool restartRdpclip = false)
    {
        var got = new List<string>();
        var clipLines = new List<string>();
        var gate = new object();
        var canvas = new ProbeCanvas();

        // 打进远端的标记只用小写字母、数字和空格:扫描码表里这两区是稳的,别拿字符冒险。
        var remoteMarker = $"talos r2l {Guid.NewGuid():N}"[..30];
        var localMarker = $"TALOS-L2R-{Guid.NewGuid():N}";

        using var client = RdpClient.Connect(host, port, user, password, line =>
        {
            Console.WriteLine($"  {line}");
            if (line.Contains("cliprdr", StringComparison.OrdinalIgnoreCase))
                lock (gate) clipLines.Add(line);
        });

        client.Frame += canvas.Apply;

        client.ClipboardFromRemote += text =>
        {
            lock (gate) got.Add(text);
            Console.WriteLine($"[远端→本机] 拿到文本 {text.Length} 字:{Trim(text)}");
        };

        Console.WriteLine($"会话已建立(桌面 {client.Width}x{client.Height}),等首帧…");
        var until = DateTime.UtcNow.AddSeconds(15);
        while (canvas.Width == 0 && DateTime.UtcNow < until && client.IsAlive)
            Thread.Sleep(100);

        // 首帧往往还没贴满,先静置两秒再取基准,免得后面的像素差全被这件事污染。
        Wait(client, 2);
        canvas.Save($"{shotPrefix}-00-desktop.png");
        var prev = (byte[])canvas.Pixels.Clone();

        // ---- 可选:把远端的 rdpclip 重启一次 ----
        // 真机上服务端只发了能力集和 Monitor Ready 就再没开口,远端剪贴板明明变了也不发格式表,
        // 本机报的格式表也石沉大海。这两种症状「我们发的它没收到」和「它自己挂了」看着一模一样,
        // 只能靠重启把它逼回初始状态:重启后若重新发来能力集/Monitor Ready,服务端这一侧就是活的。
        if (restartRdpclip)
        {
            Console.WriteLine();
            Console.WriteLine("⓪ 起一个 cmd,把远端 rdpclip 杀掉再拉起来(taskkill /im rdpclip.exe /f)…");
            lock (gate) clipLines.Clear();
            Combo(client, SuperL, KeyE);
            Wait(client, 2);
            Combo(client, AltL, KeyD);
            Wait(client, 1);
            Type(client, "cmd");
            Tap(client, Return);
            Wait(client, stepSeconds);
            Combo(client, CtrlL, Space);                 // 输入法切英文,否则命令会被拼音吃掉
            Wait(client, 1);
            Type(client, "taskkill /im rdpclip.exe /f");
            Tap(client, Return);
            Wait(client, stepSeconds);
            Type(client, "rdpclip");
            Tap(client, Return);
            Wait(client, stepSeconds);
            prev = Step(canvas, prev, $"{shotPrefix}-00b-rdpclip.png");

            lock (gate)
            {
                var reborn = clipLines.Any(l => l.Contains("服务端就绪通知") || l.Contains("服务端能力集"));
                Console.WriteLine(reborn
                    ? "   重启后服务端又发过能力集/就绪通知 —— 服务端这侧的通道是活的"
                    : "   重启后服务端什么都没再发 —— 服务端这侧的通道没被重新开口");
            }
        }

        // ---- 把记事本弄起来,并且先把输入法切走 ----
        Console.WriteLine();
        Console.WriteLine("① Win+E 开资源管理器,地址栏里敲 notepad 回车…");
        Combo(client, SuperL, KeyE);
        Wait(client, 2);
        Combo(client, AltL, KeyD);
        Wait(client, 1);
        Type(client, "notepad");
        client.SendKey(true, Return);
        client.SendKey(false, Return);
        Wait(client, stepSeconds);
        prev = Step(canvas, prev, $"{shotPrefix}-01-notepad.png");

        // 最大化:后面每一步都靠画面上的字来判据,窗口被资源管理器挡住就什么都看不见了。
        Console.WriteLine("② Ctrl+Space 切英文输入法,窗口最大化,往记事本打字…");
        Combo(client, SuperL, UpKey);
        Wait(client, 1);
        Combo(client, CtrlL, Space);
        Wait(client, 1);
        Type(client, remoteMarker);
        client.SendKey(true, Return);          // 收尾另起一行:万一还有没交出去的拼音串,让它落定
        client.SendKey(false, Return);
        Wait(client, 1);
        prev = Step(canvas, prev, $"{shotPrefix}-02-typed.png");

        // ---- 先把本机格式表报出去,再让远端复制 ----
        // 真机上一直栽在步骤顺序里:远端 Ctrl+C 之前本机一条 FORMAT_LIST 都没报过,于是
        // 「服务端为什么不发格式表」根本没法排除 —— 它很可能压根没把这轮同步点起来。
        // 顺序倒过来:格式表先交出去,再动远端剪贴板,两边各是谁的问题才分得清。
        Console.WriteLine();
        Console.WriteLine($"③ 本机先把格式表报出去:{localMarker}");
        lock (gate) clipLines.Clear();
        client.OfferClipboardText(localMarker);
        Wait(client, 3);
        DumpClipLines(gate, clipLines, "③");

        // ---- 远端 → 本机:格式表已交出去之后,远端剪贴板再变一次 ----
        Console.WriteLine("④ 记事本里全选 + 复制(Ctrl+A / Ctrl+C),这一下远端剪贴板才变…");
        lock (gate) clipLines.Clear();
        Combo(client, CtrlL, KeyA);
        Wait(client, 1);
        Combo(client, CtrlL, KeyC);
        Wait(client, stepSeconds);
        Step(canvas, prev, $"{shotPrefix}-03-copied.png");
        ReportRemoteToLocal(clipLines, got, remoteMarker);

        // ---- 先证「远端剪贴板到底有没有内容」:另起一行粘一次,粘得出来才轮到通道背锅 ----
        Console.WriteLine("⑤ 另起一行粘贴(Ctrl+V)——先看远端剪贴板是不是真有内容…");
        RemotePaste(client);
        prev = Step(canvas, prev, $"{shotPrefix}-04-remote-paste.png");

        // ---- 本机 → 远端 ----
        var localMarker2 = $"TALOS-L2R2-{Guid.NewGuid():N}";
        Console.WriteLine();
        Console.WriteLine($"⑥ 本机换一份新文本再报:{localMarker2}");
        lock (gate) clipLines.Clear();
        client.OfferClipboardText(localMarker2);
        Wait(client, 2);

        Console.WriteLine("⑦ 再另起一行粘贴 —— 粘出来是本机标记才算本机→远端通了…");
        RemotePaste(client);
        Step(canvas, prev, $"{shotPrefix}-05-local-paste.png");

        lock (gate)
        {
            var handed = clipLines.Any(l => l.Contains("已把本机文本交给远端"));
            var refused = clipLines.Any(l => l.Contains("本机没有可给的文本"));
            var acked = clipLines.Any(l => l.Contains("服务端已收下本机格式表"));
            var offered = clipLines.Any(l => l.Contains("本机格式表已报出"));
            Console.WriteLine(handed
                ? "★ 本机→远端 通了:服务端来要了内容,本端把标记文本交了出去(见上面那行日志)"
                : refused
                    ? "△ 本机→远端 服务端来要了内容,但本端给不出文本(格式表它收了,内容没给成)"
                    : offered
                        ? $"[结果] 本机→远端 服务端没来要内容(格式表{(acked ? "它收了" : "它没收、也没应答")})"
                        : "[结果] 本机→远端 连格式表都没报出去(⑥ 那步没发 FORMAT_LIST)");
        }
        DumpClipLines(gate, clipLines, "⑥⑦");

        Console.WriteLine();
        Console.WriteLine("结束。⑤⑦ 两张截图里粘出来的那行字就是远端剪贴板的真身;远端留下的窗口自己关掉即可。");
        return 0;
    }

    /// <summary>
    /// 纯静置监听:连上、把 cliprdr 握手走完,然后什么都不干,只把通道上出现的每一条报文
    /// 连时间戳记下来。远端剪贴板由外部改(remote-clip-trigger.ps1 在活会话里跑 clip.exe)。
    ///
    /// 为什么要有这个模式:上面那套带 UI 的步骤里,「远端到底复制成功没有」要靠截图和输入法
    /// 状态去猜,而 A/B 对照要求两边的触发完全同一、可复现。剪贴板通道上的报文不会说谎,
    /// 静置监听把变量清干净 —— 唯一变量就是「用哪个客户端连的」。
    /// </summary>
    public static int RunIdle(string host, int port, string user, string password,
        int seconds, string? offerText, bool ping = false, bool mute = false, bool shortNames = false,
        bool noTempDir = false, int burst = 0, string? single = null, string? security = null,
        bool printScreen = false)
    {
        var clipLines = new List<string>();
        var got = new List<string>();
        var gate = new object();

        // 安全层是一个独立的对照变量:服务端可以同时接受纯 TLS 和 CredSSP,
        // 两条路建立出来的会话未必一样。把安全层钉死,才能单独看它的影响。
        var requested = RdpProtocol.Tls | RdpProtocol.Hybrid | RdpProtocol.HybridEx;
        if (!string.IsNullOrEmpty(security))
        {
            requested = security switch
            {
                "tls" => RdpProtocol.Tls,
                "hybrid" => RdpProtocol.Hybrid,
                _ => requested,
            };
            Console.WriteLine($"只请求安全层: {requested}");
        }

        using var client = RdpClient.Connect(host, port, user, password, line =>
        {
            // cliprdr 与 rdpdr 一起记:rdpdr 的握手是"本端发的字节到没到服务端"的对照实验,
            // 一条日志里两条通道并排看,才能分清是通道层坏了还是只有 rdpclip 不认。
            // 「通道」也放进来:MCS 各虚拟通道的 join 回执(成没成)是通道层最底下那一步。
            if (!line.Contains("cliprdr", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("rdpdr", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("通道", StringComparison.OrdinalIgnoreCase))
                return;
            var stamp = DateTime.Now.ToString("HH:mm:ss.fff");
            lock (gate) clipLines.Add($"{stamp}  {line}");
            Console.WriteLine($"  [{stamp}] {line}");
        }, driveRedirection: true, requestedProtocols: requested);

        // 入站原始转储:攒分片之前就把服务端落到 cliprdr/drdynvc 通道上的字节记下来。
        // 现在要把「服务端根本没发」和「发了但我们没攒起来」这两件事彻底分开。
        client.DumpChannelData = true;

        // 静默模式:本端一个字都不往 cliprdr 通道发,只当听众 —— 基线对照用。
        client.MuteCliprdr = mute;
        if (mute)
            Console.WriteLine("静默模式:本端不往 cliprdr 通道发任何报文,只监听服务端。");

        // 短格式名模式:能力集里不报 CB_USE_LONG_FORMAT_NAMES,格式表按 36 字节定长槽发。
        // 长名那份每条是「id(4) + UTF-16 名 + NUL」变长,标准格式只有 6 字节;短名定长 36。
        // 两种摆法 rdpclip 读法不同,只改这一位做 A/B。
        client.CliprdrShortNames = shortNames;
        if (shortNames)
            Console.WriteLine("短格式名模式:能力集不报长名,格式表按 36 字节定长槽。");

        client.SkipTempDirectory = noTempDir;
        if (noTempDir)
            Console.WriteLine("跳过临时目录:只发能力集和格式表(对照「是不是它把整路弄哑的」)。");

        client.ClipboardFromRemote += text =>
        {
            lock (gate) got.Add(text);
            Console.WriteLine($"  [{DateTime.Now:HH:mm:ss.fff}] [远端→本机] 拿到文本 {Trim(text)}");
        };

        Console.WriteLine($"会话已建立(桌面 {client.Width}x{client.Height})," +
            $"静置 {seconds} 秒,期间只记录通道报文,不碰任何界面。");

        // 标记前面加 early: 就在**就绪之前**先把文本交给客户端,这样初始化收尾那一步报出去的
        // 就是一份带 CF_UNICODETEXT 的格式表,而不是空表 —— 真机上一直在验证「先发空表会不会
        // 把服务端惹毛」这个变量,两种摆法必须能分开打。
        if (offerText is not null && offerText.StartsWith("early:", StringComparison.Ordinal))
        {
            offerText = offerText[6..];
            Console.WriteLine($"先把本机文本交进去(就绪前):{offerText} —— 初始化时不再发空表");
            client.OfferClipboardText(offerText);
            offerText = null;
        }

        if (!string.IsNullOrEmpty(offerText))
        {
            // 规范 1.3.1:客户端的格式表是对 CB_MONITOR_READY 的应答,不是想什么时候报就什么时候报。
            // 真机上两种报法都试过:就绪前报 —— 服务端收下后依旧什么都不发;干脆不报 —— 也什么都不发。
            // 所以这里必须等就绪通知落地再报,把「报早了」和「没报」这两种失败分开。
            var untilReady = DateTime.UtcNow.AddSeconds(15);
            var ready = false;
            while (!ready && DateTime.UtcNow < untilReady && client.IsAlive)
            {
                lock (gate)
                    ready = clipLines.Any(l => l.Contains("服务端就绪通知"));
                if (!ready)
                    Thread.Sleep(100);
            }
            Console.WriteLine(ready
                ? "服务端就绪通知已到,现在才把本机格式表报出去:" + offerText
                : "等 15 秒没等到就绪通知,照样报出去(当作反例)");
            Wait(client, 2);
            client.OfferClipboardText(offerText);
        }

        // ---- 最小化打靶:整个会话只发一条报文 ----
        // 前面静默期把所有自动应答都拦下来,所以对端见到的第一句话就是这一条。
        // FORMAT_LIST 对端必回 FORMAT_LIST_RESPONSE,FORMAT_DATA_REQUEST 必回 FORMAT_DATA_RESPONSE ——
        // 回不回就直接回答「rdpclip 的读循环还在不在」。
        if (single is not null)
        {
            var untilSingle = DateTime.UtcNow.AddSeconds(15);
            var readyForSingle = false;
            while (!readyForSingle && DateTime.UtcNow < untilSingle && client.IsAlive)
            {
                lock (gate)
                    readyForSingle = clipLines.Any(l => l.Contains("服务端就绪通知"));
                if (!readyForSingle)
                    Thread.Sleep(50);
            }

            var onlyPdu = single switch
            {
                "fmtlist" => RdpCliprdr.BuildFormatList(false,
                    new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null)),
                "fmtlistlong" => RdpCliprdr.BuildFormatList(true,
                    new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null)),
                "fmtlistfull" => RdpCliprdr.BuildFormatList(true,
                    new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null),
                    new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null)),
                "caps" => RdpCliprdr.BuildCapabilities(shortNames),
                "tempdir" => RdpCliprdr.BuildTempDirectory(Path.GetTempPath()),
                _ => RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText),
            };

            client.MuteCliprdr = false;

            // caps 先走,隔两秒再发格式表:rdpclip 收下能力集后可能是异步去建客户端状态,
            // 紧跟着的格式表会被它当成"客户端还没准备好"丢掉。真机上我们一直是一口气连发的。
            if (single == "capsfmtlist" || single == "full")
            {
                var withTemp = single == "full";
                Console.WriteLine($"SINGLE(就绪={readyForSingle}):" +
                    (withTemp ? "能力集 → 临时目录 → 格式表" : "先进能力集,隔 2 秒再发格式表") + "…");
                lock (gate) clipLines.Clear();
                client.SendCliprdrProbe(RdpCliprdr.BuildCapabilities(shortNames));
                Wait(client, 2);
                if (withTemp)
                    client.SendCliprdrProbe(RdpCliprdr.BuildTempDirectory(Path.GetTempPath()));
                client.SendCliprdrProbe(RdpCliprdr.BuildFormatList(shortNames,
                    new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null)));
                Wait(client, 6);
            }
            else
            {
                Console.WriteLine($"SINGLE(就绪={readyForSingle}):整场只发这一条 {single}…");
                lock (gate) clipLines.Clear();
                client.SendCliprdrProbe(onlyPdu);
                Wait(client, 6);
            }

            lock (gate)
            {
                var replied = clipLines.Any(l =>
                    l.Contains("服务端已收下本机格式表") || l.Contains("服务端拒了本机格式表") ||
                    l.Contains("远端没有给出可用的文本") || l.Contains("取回远端文本"));
                Console.WriteLine(replied
                    ? $"★ SINGLE {single} 有回应 —— 对端活着,读循环正常"
                    : $"[结果] SINGLE {single} 没有任何回应");
                foreach (var line in clipLines)
                    Console.WriteLine($"  · {line}");
            }
        }

        // ---- 连发一批:放大服务端的 I/O 读计数 ----
        // 单条报文到没到对端,从网络这头看不出来(rdpdr 能发不等于 cliprdr 能到)。
        // 一次灌 N 条,对端只要读通道,ReadOperationCount 就会跟着涨 —— 这是从服务端
        // 进程自己身上取的证据,不依赖它肯不肯回话。
        if (burst > 0)
        {
            var untilBurst = DateTime.UtcNow.AddSeconds(15);
            var sawReadyForBurst = false;
            while (!sawReadyForBurst && DateTime.UtcNow < untilBurst && client.IsAlive)
            {
                lock (gate)
                    sawReadyForBurst = clipLines.Any(l => l.Contains("服务端就绪通知"));
                if (!sawReadyForBurst)
                    Thread.Sleep(50);
            }

            Console.WriteLine($"BURST(就绪={sawReadyForBurst}):连发 {burst} 条 FORMAT_DATA_REQUEST…");
            for (var i = 0; i < burst && client.IsAlive; i++)
            {
                client.SendCliprdrProbe(RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText));
                Thread.Sleep(8);
            }
            Wait(client, 2);
            Console.WriteLine("BURST 发完了。");
        }

        // ---- 主动 ping:FORMAT_DATA_REQUEST 是唯一「对端必有回应」的报文 ----
        // 收到 CB_RESPONSE_FAIL 也算回应:说明字节能到 rdpclip、它是活的,问题只在上层格式表;
        // 一条都不回,才是通道层(或服务端整路剪贴板)没通。
        if (ping)
        {
            // 必须等就绪通知落地再打:更早发的话通道还没初始化,服务端不理是必然的,
            // 那种"没回应"证明不了任何事(真机上第一次打靶就栽在这)。
            var readyUntil = DateTime.UtcNow.AddSeconds(15);
            var sawReady = false;
            while (!sawReady && DateTime.UtcNow < readyUntil && client.IsAlive)
            {
                lock (gate)
                    sawReady = clipLines.Any(l => l.Contains("服务端就绪通知"));
                if (!sawReady)
                    Thread.Sleep(100);
            }
            Console.WriteLine();
            if (!mute)
            {
                Console.WriteLine($"PING(就绪={sawReady})发一条 FORMAT_DATA_REQUEST 要 CF_UNICODETEXT(没内容也该回 FAIL)…");
                lock (gate) clipLines.Clear();
                client.SendCliprdrProbe(RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText));
                Thread.Sleep(4000);
            }
            else
            {
                // 静默 + ping 这个组合是为了一条判决性实验:前 4 秒一条都不发,让 rdpclip 安安静静地
                // 待着,看看它到底是「被我们第一条报文弄哑的」还是「本来就聋」。静默模式下第一枪没有意义。
                Console.WriteLine("静默 4 秒:这 4 秒内一条 cliprdr 报文都不发,之后再开口…");
                Thread.Sleep(4000);

                // 第一枪只发一条 ping,前面一个字都没说过。它回 FAIL 就说明通道和 rdpclip
                // 本身完全正常,是初始化那三条(能力集/临时目录/格式表)里有一条把它弄哑了。
                client.MuteCliprdr = false;
                Console.WriteLine("静默后第一枪:只发一条 FORMAT_DATA_REQUEST(此前一个字节都没发)…");
                lock (gate) clipLines.Clear();
                client.SendCliprdrProbe(RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText));
                Thread.Sleep(4000);

                lock (gate)
                {
                    var pureAnswered = clipLines.Any(l =>
                        l.Contains("远端没有给出可用的文本") || l.Contains("取回远端文本"));
                    Console.WriteLine(pureAnswered
                        ? "★ 纯 ping 有回应 —— 通道与 rdpclip 正常,元凶在初始化那三条里"
                        : "[结果] 纯 ping 无回应 —— 它要求先完成初始化,或者连一条都不理");
                    foreach (var line in clipLines)
                        Console.WriteLine($"  · {line}");
                }
            }

            // 第二枪:重放一遍初始化再 ping。
            // 非静默时它是「隔 4 秒重试」;静默时它是「第一次开口」—— 两种情况读法完全不同。
            client.MuteCliprdr = false;
            Console.WriteLine("重放初始化(能力集 + 临时目录 + 格式表)后再 ping 一次…");
            lock (gate) clipLines.Clear();
            client.SendCliprdrProbe(RdpCliprdr.BuildCapabilities(shortNames ? false : true));
            if (!noTempDir)
                client.SendCliprdrProbe(RdpCliprdr.BuildTempDirectory(Path.GetTempPath()));
            client.SendCliprdrProbe(RdpCliprdr.BuildFormatList(shortNames ? false : true,
                new RdpCliprdr.Format(RdpCliprdr.CfUnicodeText, null)));
            client.SendCliprdrProbe(RdpCliprdr.BuildFormatDataRequest(RdpCliprdr.CfUnicodeText));

            var framesBefore = client.FramesReceived;
            var pingUntil = DateTime.UtcNow.AddSeconds(8);
            while (DateTime.UtcNow < pingUntil && client.IsAlive)
                Thread.Sleep(100);
            var framesAfter = client.FramesReceived;

            lock (gate)
            {
                var answered = clipLines.Any(l =>
                    l.Contains("远端没有给出可用的文本") || l.Contains("取回远端文本"));
                Console.WriteLine(answered
                    ? "★ PING 有回应 —— 字节能到 rdpclip,它是活的"
                    : "[结果] PING 没有任何回应 —— 服务端收了不回,或者根本没收到");
                Console.WriteLine($"[下界] ping 之后这 8 秒里,服务端一共发来 {framesAfter - framesBefore} 帧 " +
                    "(0 帧 = 对端一个字节都没回,不是我们解错)");
                foreach (var line in clipLines)
                    Console.WriteLine($"  · {line}");
            }
        }

        // ---- 远端剪贴板由远端自己变一次:按 PrintScreen,只听通道 ----
        // 这是把「服务端整路哑」和「只对我们的报文哑」切开的那一刀:
        // PrintScreen 不打字、不起窗口、不碰输入法、不看谁抢了焦点,可远端剪贴板确实换了内容,
        // 于是 rdpclip 必须往通道上推一条 CB_FORMAT_LIST。推了 —— 服务端到本端这半条路和它自己的
        // 监视链都是活的,病根只能在我们发过去的那几条报文里;一下都不推(连一帧都没有)——
        // 这个会话里的剪贴板重定向本身就是死的,跟我们发什么无关。
        if (printScreen)
        {
            var readyUntilPrnt = DateTime.UtcNow.AddSeconds(15);
            var readyForPrnt = false;
            while (!readyForPrnt && DateTime.UtcNow < readyUntilPrnt && client.IsAlive)
            {
                lock (gate)
                    readyForPrnt = clipLines.Any(l => l.Contains("服务端就绪通知"));
                if (!readyForPrnt)
                    Thread.Sleep(100);
            }

            var canvas = new ProbeCanvas();
            client.Frame += canvas.Apply;
            Wait(client, 3);
            canvas.Save("prnt-before.png");

            Console.WriteLine();
            Console.WriteLine($"PRNT(就绪={readyForPrnt}):往远端按 PrintScreen,整屏进远端剪贴板…");
            lock (gate) clipLines.Clear();
            var prntFramesBefore = client.FramesReceived;
            PrintScreen(client);
            Wait(client, 3);
            PrintScreen(client);        // 第二下:万一第一下被外壳当成热键装载吃掉了
            Wait(client, 8);
            canvas.Save("prnt-after.png");
            var prntFramesAfter = client.FramesReceived;

            lock (gate)
            {
                var pushed = clipLines.Any(l => l.Contains("远端复制"));
                Console.WriteLine(pushed
                    ? "★ 远端剪贴板一变,服务端马上推了 FORMAT_LIST —— 它没哑,病根在我们发的报文那侧"
                    : $"[结果] 按了 PrintScreen,服务端一条 cliprdr 报文都没推" +
                      $"(这 11 秒共收到 {prntFramesAfter - prntFramesBefore} 帧)");
                foreach (var line in clipLines)
                    Console.WriteLine($"  · {line}");
                Console.WriteLine("截图 prnt-before.png / prnt-after.png 是远端当时的真身。");
            }
        }

        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < deadline && client.IsAlive)
            Thread.Sleep(200);

        Console.WriteLine();
        Console.WriteLine(client.IsAlive ? "静置结束,会话仍活着。" : "会话中途断了。");
        lock (gate)
        {
            Console.WriteLine($"通道日志共 {clipLines.Count} 行:");
            foreach (var line in clipLines)
                Console.WriteLine($"  · {line}");
            Console.WriteLine();
            Console.WriteLine(got.Count > 0
                ? $"★ 远端→本机 通了,共拿到 {got.Count} 次文本,最近一次:{Trim(got[^1])}"
                : "[结果] 远端→本机 一条 FORMAT_LIST 都没收到");
        }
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

    private static void ReportRemoteToLocal(List<string> clipLines, List<string> got, string remoteMarker)
    {
        var listed = clipLines.Any(l => l.Contains("远端复制了"));
        var replied = clipLines.Any(l => l.Contains("取回远端文本"));

        if (got.Count > 0)
        {
            var hit = got.Any(t => t.Contains(remoteMarker, StringComparison.OrdinalIgnoreCase));
            Console.WriteLine(hit
                ? $"★ 远端→本机 通了,取回的就是打进去的那行(共 {got.Count} 次)"
                : $"△ 远端→本机 取回了文本,但和打进去的对不上(打的是 {remoteMarker},取回 {Trim(got[0])})");
        }
        else if (listed || replied)
            Console.WriteLine("△ 远端→本机 通道有动静但没拿到可用文本(见上面日志)");
        else
            Console.WriteLine("[结果] 远端→本机 服务端一条 FORMAT_LIST 都没发(③ 之后剪贴板通道完全静默)");

        Console.WriteLine();
        Console.WriteLine($"③ 之间的 cliprdr 日志共 {clipLines.Count} 行:");
        foreach (var line in clipLines)
            Console.WriteLine($"  · {line}");
        Console.WriteLine();
    }

    /// <summary>光标落到文末、另起一行、粘贴。粘出来的东西就是远端剪贴板此刻的真身。</summary>
    private static void RemotePaste(RdpClient client)
    {
        client.SendKey(true, EndKey);
        client.SendKey(false, EndKey);
        Wait(client, 1);
        client.SendKey(true, Return);
        client.SendKey(false, Return);
        Wait(client, 1);
        Combo(client, CtrlL, KeyV);
        Wait(client, 2);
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

    /// <summary>两张画面里有多少个像素不一样(整屏 RGBA 直接比)。</summary>
    private static int ChangedPixels(byte[] before, byte[] now)
    {
        if (before.Length != now.Length)
            return int.MaxValue;          // 整屏换了尺寸,当作全变

        var changed = 0;
        for (var i = 0; i + 3 < before.Length; i += 4)
            if (before[i] != now[i] || before[i + 1] != now[i + 1] || before[i + 2] != now[i + 2])
                changed++;
        return changed;
    }

    /// <summary>按一个单键(按下再松开)。</summary>
    private static void Tap(RdpClient client, int key)
    {
        client.SendKey(true, key);
        Thread.Sleep(50);
        client.SendKey(false, key);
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

    /// <summary>一个字符一个字符地敲。只认小写字母、数字和空格,别的一个字都不发。</summary>
    private static void Type(RdpClient client, string text)
    {
        foreach (var ch in text.ToLowerInvariant())
        {
            var keysym = ch switch
            {
                >= 'a' and <= 'z' => (int)ch,
                >= '0' and <= '9' => (int)ch,
                ' ' => Space,
                _ => -1,
            };
            if (keysym < 0)
                continue;

            client.SendKey(true, keysym);
            Thread.Sleep(35);
            client.SendKey(false, keysym);
            Thread.Sleep(35);
        }
    }

    /// <summary>等一会儿。会话断了就别再干等,不然是白等。</summary>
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

    private static string Trim(string text)
    {
        var oneLine = text.Replace("\r", " ").Replace("\n", " ");
        return oneLine.Length <= 60 ? oneLine : oneLine[..60] + "…";
    }
}
