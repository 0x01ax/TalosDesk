using TalosDesk.Rdp;

namespace RdpCheck;

/// <summary>
/// 最小远端桌面驱动:按坐标点鼠标、敲几个组合键、打字、截图。
///
/// 为什么需要它:176.59 上连着几次实验都读到"服务端一条 cliprdr 都不回",而截图显示
/// 远端桌面上一直挂着「Windows 安全中心 Connect to www.bing.com」凭据框和一个广告弹窗。
/// 剪贴板是独占资源,模态框把前台和剪贴板占住时,rdpclip 会卡在消息循环里 —— 那种"不回话"
/// 是我们的报文造成的,还是这几个框造成的,必须先能把远端桌面清干净再说。
/// UI 自动化那套(Win+E / 地址栏)在有人抢焦点时根本不可靠,直接点坐标才是确定的。
///
/// 用法: rdpcheck --desk &lt;host&gt; &lt;port&gt; &lt;user&gt; &lt;password&gt; 动作...
///   动作: click:X,Y  dclick:X,Y  move:X,Y  key:NAME  type:文本  prnt  shot:文件.png  sleep:毫秒  clipwait:秒
///   key:NAME 支持 esc enter tab space win win_e win_r win_up alt_d alt_f4 ctrl_c ctrl_v ctrl_a ctrl_x
/// </summary>
internal static class RemoteDesk
{
    private const int SuperL = 0xFFEB;
    private const int AltL = 0xFFE9;
    private const int CtrlL = 0xFFE3;
    private const int Return = 0xFF0D;
    private const int Escape = 0xFF1B;
    private const int Tab = 0xFF09;
    private const int Space = 0x20;
    private const int UpKey = 0xFF52;
    private const int DownKey = 0xFF54;
    private const int EndKey = 0xFF57;
    private const int LeftKey = 0xFF51;
    private const int RightKey = 0xFF53;
    private const int F4 = 0xFFBE;
    private const int PrintKey = 0xFF61;
    private const int ShiftL = 0xFFE1;

    public static int Run(string host, int port, string user, string password, string[] actions)
    {
        // 密码传 "-" 时从设备清单取(和主探针同一条路)。
        if (password == "-")
        {
            if (!StoredCredential.TryGet(host, out var storedUser, out var storedPassword))
            {
                Console.Error.WriteLine($"设备清单里没有 {host} 的账号密码。");
                return 2;
            }

            if (string.IsNullOrEmpty(user) || user == "-")
                user = storedUser;
            password = storedPassword;
        }

        var clipLines = new List<string>();
        var clipTexts = new List<string>();
        var clipTextsGate = new object();
        var canvas = new ProbeCanvas();

        using var client = RdpClient.Connect(host, port, user, password, line =>
        {
            // cliprdr 与"通道"相关的行都留下:清完桌面顺手看一眼服务端有没有重新开口。
            // rdpdr 也要留:它是「我们主动发的字节服务端收不收」的唯一对照面 ——
            // 只有同一次连接里两条通道的记录摆在一起,「出站通了、cliprdr 不通」才算实测结论。
            // 自愈重绘/能力集/首帧/异常这几类也要留:验证动画收尾残影时,日志里
            // 「补发重绘请求」是唯一能分清「客户端补了刷新」还是「根本没触发自愈」的依据。
            // TALOS_DESK_LOG_ALL=1 时全量打印(排查时序时用)。
            if (Environment.GetEnvironmentVariable("TALOS_DESK_LOG_ALL") == "1" ||
                line.Contains("cliprdr", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("rdpdr", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("补发重绘") ||
                line.Contains("能力集已确认") ||
                line.Contains("gfx 首帧") ||
                line.Contains("RDP 首帧") ||
                line.Contains("异常"))
            {
                var summary = line.Length > 500 ? line[..500] + "（后续报文数据省略）" : line;
                Console.WriteLine($"  [{DateTime.Now:HH:mm:ss.fff}] {summary}");
                clipLines.Add(summary);
            }
        }, driveRedirection: Environment.GetEnvironmentVariable("TALOS_DESK_DRIVE") == "1");
        // 默认不把本机磁盘暴露给远端;确需运行只读取证脚本时才显式打开。

        // 同上:把服务端落到 cliprdr 通道上的原始字节(攒分片之前)打出来。
        // 远端 Ctrl+C 之后到底有没有 FORMAT_LIST 落进来,看这一行才算数。
        // 但 drdynvc 上每帧都有成百上千条 GFX 分片,全量 dump 会把日志撑到几十 MB ——
        // 验证自愈时默认关,要看通道原始字节时再开 TALOS_DESK_DUMP=1。
        client.DumpChannelData = Environment.GetEnvironmentVariable("TALOS_DESK_DUMP") == "1";
        client.ClipboardFromRemote += text =>
        {
            lock (clipTextsGate) clipTexts.Add(text);
        };

        client.Frame += canvas.Apply;
        Console.WriteLine($"会话已建立({client.Width}x{client.Height}),等首帧…");

        var until = DateTime.UtcNow.AddSeconds(15);
        while (canvas.Width == 0 && DateTime.UtcNow < until && client.IsAlive)
            Thread.Sleep(100);
        Thread.Sleep(2500);      // 首帧往往没贴满,静一下再截图

        foreach (var raw in actions)
        {
            if (!client.IsAlive)
            {
                Console.WriteLine("会话断了,剩下的动作不做了。");
                break;
            }

            var action = raw.Trim();
            var colon = action.IndexOf(':');
            var verb = (colon < 0 ? action : action[..colon]).ToLowerInvariant();
            var arg = colon < 0 ? "" : action[(colon + 1)..];

            switch (verb)
            {
                case "click":
                    Tap(client, Point(arg), 1);
                    Console.WriteLine($"点击 {arg}");
                    break;

                case "dclick":
                    Tap(client, Point(arg), 1);
                    Thread.Sleep(120);
                    Tap(client, Point(arg), 1);
                    Console.WriteLine($"双击 {arg}");
                    break;

                case "move":
                {
                    var (x, y) = Point(arg);
                    client.SendPointer(x, y, 0);
                    Console.WriteLine($"移动 {arg}");
                    break;
                }

                case "rclick":
                    Tap(client, Point(arg), 4);
                    Console.WriteLine($"右键 {arg}");
                    break;

                case "key":
                    Press(client, arg.ToLowerInvariant());
                    Console.WriteLine($"按键 {arg}");
                    break;

                case "type":
                    Type(client, arg);
                    Console.WriteLine($"打字 {arg}");
                    break;

                case "unicode64":
                    // 原生命令行会拆开内嵌引号，先编码参数再还原完整输入。
                    arg = System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(arg));
                    goto case "unicode";

                case "unicode":
                    // 保留大小写与字符，避免编码命令被扫描码打字路径改写。
                    foreach (var character in arg)
                    {
                        client.SendText(character.ToString());
                        Thread.Sleep(15);
                    }
                    Console.WriteLine($"Unicode 输入 {arg.Length} 字符");
                    break;

                case "burst":
                {
                    // 往 cliprdr 通道灌 N 条能力集报文,只为了让服务端 rdpclip 进程的 I/O 读计数动起来。
                    // 灌之前、灌之后各读一次计数:跳了 = 字节确实落到 rdpclip 手里(问题在内容语义);
                    // 没跳 = 通道管理器压根没投递(问题在更底层)。能力集是这批报文里唯一无副作用的一条。
                    var n = int.TryParse(arg, out var v) ? v : 200;
                    for (var i = 0; i < n && client.IsAlive; i++)
                    {
                        client.SendCliprdrProbe(RdpCliprdr.BuildCapabilities(true));
                        Thread.Sleep(10);
                    }
                    Console.WriteLine($"往 cliprdr 通道灌了 {n} 条能力集报文");
                    break;
                }

                case "burstch":
                {
                    // 同一个意思,但把报文投到指定的通道号上:burstch:<通道号>:<条数>。
                    // 用来穷举服务端到底从哪个号码收 cliprdr 客户端数据(见 RdpClient.SendChannelProbe)。
                    var parts = arg.Split(':');
                    var ch = ushort.Parse(parts[0]);
                    var cnt = parts.Length > 1 && int.TryParse(parts[1], out var c) ? c : 200;
                    for (var i = 0; i < cnt && client.IsAlive; i++)
                    {
                        client.SendChannelProbe(ch, RdpCliprdr.BuildCapabilities(true));
                        Thread.Sleep(10);
                    }
                    Console.WriteLine($"往通道 {ch} 灌了 {cnt} 条 cliprdr 能力集报文");
                    break;
                }

                case "offer64":
                    // PowerShell 5.1 的原生命令参数会改写内嵌引号，编码传递再还原原文。
                    client.OfferClipboard(System.Text.Encoding.Unicode.GetString(Convert.FromBase64String(arg)), null);
                    Console.WriteLine("已提供编码部署命令");
                    break;

                case "offer":
                    // 把一段文本当成本机剪贴板内容报给远端(走正式那条 OfferClipboard,
                    // 会在 cliprdr 通道上发一张非空的 FORMAT_LIST)。紧接着远端 Ctrl+V 就应该
                    // 把它粘出来 —— 而 rdpclip 要粘这个,必须先**读到**我们的格式表、再主动发
                    // FORMAT_DATA_REQUEST 来取内容。所以这一条能一击定性:
                    //   看到入站 FORMAT_DATA_REQUEST = 收的方向本来是通的,前面「服务端全聋」判错了;
                    //   一个入站报文都没有  = 它连我们的格式表都没读到。
                    client.OfferClipboard(arg, null);
                    Console.WriteLine($"已向远端报本机文本格式表:{arg}");
                    break;

                case "offerfile":
                case "offerfiles":
                    var transfers = (verb == "offerfiles" ? arg.Split('|') : [arg]).Select(Path.GetFullPath).ToArray();
                    foreach (var transfer in transfers)
                        if (!File.Exists(transfer)) throw new FileNotFoundException("部署文件不存在", transfer);
                    client.OfferClipboard("", transfers);
                    Console.WriteLine($"已提供部署文件 {string.Join(", ", transfers.Select(Path.GetFileName))}");
                    break;

                case "clipclear":
                    lock (clipTextsGate) clipTexts.Clear();
                    break;

                case "prnt":
                    client.SendKey(true, ShiftL);
                    client.SendKey(true, PrintKey);
                    client.SendKey(false, PrintKey);
                    client.SendKey(false, ShiftL);
                    Console.WriteLine("PrintScreen(整屏进远端剪贴板)");
                    break;

                case "shot":
                    canvas.Save(arg);
                    Console.WriteLine($"截图已存 {arg}");
                    break;

                case "talosreport":
                {
                    string? report = null;
                    var deadline = DateTime.UtcNow.AddSeconds(10);
                    while (report is null && DateTime.UtcNow < deadline && client.IsAlive)
                    {
                        lock (clipTextsGate) report = clipTexts.LastOrDefault(t => t.StartsWith("taloslink-live59-report", StringComparison.Ordinal));
                        if (report is null) Thread.Sleep(100);
                    }
                    if (report is null) throw new InvalidOperationException("未收到 TalosLink 实测报告");
                    File.WriteAllText(arg, report, System.Text.Encoding.UTF8);
                    Console.WriteLine(report);
                    if (!report.Contains("windows-native-live=PASS", StringComparison.Ordinal) || !report.Contains("probe-exit=0", StringComparison.Ordinal))
                        throw new InvalidOperationException("TalosLink 实测未通过，查看已保存报告");
                    break;
                }

                case "clipwait":
                {
                    // 等远端剪贴板文本落到本端(远端刚执行过 "... | clip" 之类),把末次全文打出来。
                    var wait = int.TryParse(arg, out var w) ? w : 3;
                    var untilClip = DateTime.UtcNow.AddSeconds(wait);
                    while (DateTime.UtcNow < untilClip && client.IsAlive)
                    {
                        lock (clipTextsGate)
                        {
                            if (clipTexts.Count > 0)
                                break;
                        }
                        Thread.Sleep(100);
                    }

                    string[] snapshot;
                    lock (clipTextsGate)
                    {
                        snapshot = clipTexts.ToArray();
                        clipTexts.Clear();
                    }

                    if (snapshot.Length == 0)
                    {
                        Console.WriteLine("clipwait: 未收到远端剪贴板文本");
                    }
                    else
                    {
                        var last = snapshot[^1];
                        Console.WriteLine($"clipwait: 收到 {snapshot.Length} 次,末次 {last.Length} 字:");
                        Console.WriteLine("----8<----");
                        Console.WriteLine(last);
                        Console.WriteLine("---->8----");
                    }
                    break;
                }

                case "resize":
                {
                    var (width, height) = Point(arg);
                    client.Resize(width, height);
                    Console.WriteLine($"请求远端尺寸 {width}x{height}");
                    break;
                }

                case "sleep":
                    Thread.Sleep(int.Parse(arg));
                    break;

                default:
                    Console.WriteLine($"不认识的动作:{raw}");
                    break;
            }

            Thread.Sleep(700);   // 每步之间留够远端反应时间,免得动作糊在一起
        }

        client.ReportPerformance(force: true);
        Console.WriteLine($"验证结束:会话存活={client.IsAlive} 画面={canvas.Width}x{canvas.Height}");
        if (!client.IsAlive || canvas.Width == 0)
            return 1;

        Console.WriteLine();
        Console.WriteLine(clipLines.Count == 0
            ? "全程服务端没往 cliprdr 发过任何报文。"
            : $"服务端 cliprdr 报文 {clipLines.Count} 条(见上面时间戳)。");
        return 0;
    }

    private static (int X, int Y) Point(string arg)
    {
        var parts = arg.Split(',');
        return (int.Parse(parts[0]), int.Parse(parts[1]));
    }

    private static void Tap(RdpClient client, (int X, int Y) at, int button)
    {
        client.SendPointer(at.X, at.Y, 0);
        Thread.Sleep(60);
        client.SendPointer(at.X, at.Y, button);
        Thread.Sleep(60);
        client.SendPointer(at.X, at.Y, 0);
    }

    private static void Combo(RdpClient client, int modifier, int key)
    {
        client.SendKey(true, modifier);
        client.SendKey(true, key);
        client.SendKey(false, key);
        client.SendKey(false, modifier);
    }

    private static void Press(RdpClient client, string name)
    {
        switch (name)
        {
            case "esc": client.SendKey(true, Escape); client.SendKey(false, Escape); break;
            case "enter": case "return": client.SendKey(true, Return); client.SendKey(false, Return); break;
            case "tab": client.SendKey(true, Tab); client.SendKey(false, Tab); break;
            case "space": client.SendKey(true, Space); client.SendKey(false, Space); break;
            case "win": client.SendKey(true, SuperL); client.SendKey(false, SuperL); break;
            case "end": client.SendKey(true, EndKey); client.SendKey(false, EndKey); break;
            case "left": client.SendKey(true, LeftKey); client.SendKey(false, LeftKey); break;
            case "right": client.SendKey(true, RightKey); client.SendKey(false, RightKey); break;
            // 方向键单独也能按:在远端 PowerShell 里 Up 就是调出上一句命令,
            // 用它重复取数就不用再打一遍字(打一次字就可能被输入法合成掉一次)。
            case "up": client.SendKey(true, UpKey); client.SendKey(false, UpKey); break;
            case "down": client.SendKey(true, DownKey); client.SendKey(false, DownKey); break;
            case "ctrl_space": Combo(client, CtrlL, Space); break;
            // 单按 Shift 是微软拼音「中/英」切换的默认热键;Ctrl+Space 在这台靶机上没反应,
            // 输入法停在「中」时打出去的命令会被拼音合成吃掉(实测 get-process rdpclip 变成
            // get-process任大炮clip),整条取证结论就跟着作废。留这一条把输入法按回英文。
            case "shift": client.SendKey(true, ShiftL); client.SendKey(false, ShiftL); break;
            case "win_space": Combo(client, SuperL, 0x20); break;
            case "win_d": Combo(client, SuperL, 0x64); break;
            case "win_e": Combo(client, SuperL, 0x65); break;
            case "win_r": Combo(client, SuperL, 0x72); break;
            case "win_up": Combo(client, SuperL, UpKey); break;
            case "alt_d": Combo(client, AltL, 0x64); break;
            case "alt_f4": Combo(client, AltL, F4); break;
            case "ctrl_c": Combo(client, CtrlL, 0x63); break;
            case "ctrl_v": Combo(client, CtrlL, 0x76); break;
            case "ctrl_a": Combo(client, CtrlL, 0x61); break;
            case "ctrl_x": Combo(client, CtrlL, 0x78); break;
            default: Console.WriteLine($"不认识按键名:{name}"); break;
        }
    }

    /// <summary>
    /// 需要按住 Shift 才打得出来的符号:值 = 它对应的「不加 Shift」那个键的 keysym。
    ///
    /// 为什么非补这一段不可:RdpKeymap 只映射了主键盘不需要 Shift 的那几个符号
    /// (分号 等号 逗号 减号 点 斜杠 反引号 方括号 反斜杠 单引号),其余全走 default 被丢掉。
    /// 于是打字时双引号、下划线、左右圆括号、竖线这些字符「外表完整地发出去了、
    /// 实际上一个扫描码都没发」:tasklist 的筛选参数被截成半截,路径里的 ensp_mcp 变成
    /// enspmcp 让远端报「文件不存在」——两条都把取证结论带沟里去了。
    /// 这里按 US 布局给每个符号补上对应的 Shift 组合。
    /// </summary>
    private static readonly Dictionary<char, int> Shifted = new()
    {
        ['!'] = 0x31, ['@'] = 0x32, ['#'] = 0x33, ['$'] = 0x34, ['%'] = 0x35,
        ['^'] = 0x36, ['&'] = 0x37, ['*'] = 0x38, ['('] = 0x39, [')'] = 0x30,
        ['_'] = 0x2D, ['+'] = 0x3D, ['{'] = 0x5B, ['}'] = 0x5D, ['|'] = 0x5C,
        [':'] = 0x3B, ['"'] = 0x27, ['<'] = 0x2C, ['>'] = 0x2E, ['?'] = 0x2F,
        ['~'] = 0x60,
    };

    /// <summary>字母、数字、空格和符号都能打了;大写仍先折成小写,免得远端 CapsLock 状态影响结果。</summary>
    private static void Type(RdpClient client, string text)
    {
        foreach (var ch in text.ToLowerInvariant())
        {
            // 需要 Shift 的符号走组合键,不进下面那张 keysym 表。
            if (Shifted.TryGetValue(ch, out var shifted))
            {
                Combo(client, ShiftL, shifted);
                Thread.Sleep(45);
                continue;
            }
            int keysym = ch switch
            {
                ' ' => Space,
                '\\' => 0x5C,
                '.' => 0x2E,
                '/' => 0x2F,
                '-' => 0x2D,
                // 下面这几个是 RdpKeymap 里本来就有、不需要 Shift 的符号。之前没列进表,
                // 它们会和 0x22/0x5F 一样被静默丢掉 —— 列全才能保证「打出去的 = 想打的」。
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
            Thread.Sleep(45);
        }
    }
}
