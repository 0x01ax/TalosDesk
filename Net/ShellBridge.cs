using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using TalosDesk.Hosts;

namespace TalosDesk.Net;

/// <summary>
/// 本机 shell 的命令桥。
///
/// 【为什么需要它】
/// Windows 默认不带 telnet.exe(要管理员开可选功能),用户在本机 shell 里敲
/// telnet 只会得到 CommandNotFoundException。应用自己带着完整的 Telnet 协议栈
/// (TelnetSession),于是给本机 PowerShell 注入一段启动脚本,装上 telnet 命令:
/// 敲下去通过命名管道把命令送回主窗口,主窗口开一个 Telnet 会话标签 ——
/// 跟主流客户端本地提示符敲 telnet 开session 一个手感,也不依赖用户机器的系统功能。
///
/// 【为什么是命名管道】
/// shell 是应用的子进程,子进程跟父窗口说话最轻的就是本地管道:
/// 不占端口、不轮询、防火墙无感。一次连接一行命令一行回执,用完即断。
/// </summary>
public sealed class ShellBridge : IDisposable
{
    /// <summary>管道名。shell 启动脚本里写死同一个名字。</summary>
    public const string PipeName = "TalosDesk.ShellBridge";

    private readonly Func<string, string> _handle;
    private readonly string _pipeName;
    private readonly Thread _thread;
    private readonly object _sync = new();
    private readonly CancellationTokenSource _cts = new();
    private NamedPipeServerStream? _server;
    private volatile bool _disposed;

    /// <param name="handle">收到一行命令,返回一行回执(ok / err 原因)。在管道线程上调,上层自己 marshal 到 UI。</param>
    /// <param name="pipeName">测试用独立管道名,避免跟正在运行的应用抢名字。</param>
    public ShellBridge(Func<string, string> handle, string pipeName = PipeName)
    {
        _handle = handle;
        _pipeName = pipeName;
        _thread = new Thread(Serve) { IsBackground = true, Name = "ShellBridge" };
        _thread.Start();
    }

    private void Serve()
    {
        try
        {
            ServeAsync(_cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // 正常释放取消。
        }
        catch (ObjectDisposedException)
        {
            // 正常释放关闭句柄。
        }
        catch (Exception ex)
        {
            // 后台线程任何未处理异常都会直接终止整个进程(含测试主机),收尾兜底绝不外抛。
            if (!_disposed)
                AppLog.Write($"[shell桥] 退出异常: {ex.GetType().Name} {ex.Message}");
        }
    }

    private async Task ServeAsync(CancellationToken token)
    {
        NamedPipeServerStream server;
        try
        {
            // 【★ 显式 4096 缓冲】默认 0 缓冲是「写读 rendezvous」:写方要等读方收走才返回,
            // 配上 StreamWriter 分块写 + 对端 StreamReader 预读,调度一交错就两边互等 WriteFile。
            // 给真缓冲后小报文写入立即落缓冲,这类死锁从构造上消失。
            // Asynchronous 让 WaitForConnectionAsync 在取消令牌触发时能真正取消 ConnectNamedPipe。
            server = new NamedPipeServerStream(_pipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 4096, 4096);
        }
        catch (Exception ex)
        {
            // 名字被占(另一个实例先起了桥):shell 命令会送到先起的那个窗口,不算坏。
            AppLog.Write($"[shell桥] 管道起不来: {ex.Message}");
            return;
        }

        lock (_sync)
        {
            // 管道还没建好就被 Dispose:直接关掉,避免泄漏管道句柄。
            if (_disposed)
            {
                server.Dispose();
                return;
            }
            _server = server;
        }

        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await server.WaitForConnectionAsync(token);
                    // leaveOpen:reader Dispose 不连带关管道,收尾统一走 Disconnect。
                    using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, leaveOpen: true);

                    var line = await reader.ReadLineAsync(token);
                    string ack;
                    try
                    {
                        ack = line is null ? "err 空命令" : _handle(line);
                    }
                    catch (Exception ex)
                    {
                        ack = "err " + ex.Message;
                    }

                    // 回执整行一次写,不分块。
                    var ackBytes = Encoding.UTF8.GetBytes(ack + "\n");
                    await server.WriteAsync(ackBytes, token);
                    await server.FlushAsync(token);
                    // 等客户端把回执读走再断,不然它 ReadLine 会撞上半截管道。
                    // WaitForPipeDrain 只有 Windows 实现(Linux 上命名管道走域套接字,不需要扫尾)。
                    if (OperatingSystem.IsWindows())
                        server.WaitForPipeDrain();
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    return;
                }
                catch (ObjectDisposedException)
                {
                    return;
                }
                catch (IOException)
                {
                    // 客户端中途挂了或桥被释放,回到循环头由取消令牌决定去留。
                }
                catch (Exception ex)
                {
                    if (token.IsCancellationRequested)
                        return;
                    AppLog.Write($"[shell桥] {ex.Message}");
                }
                finally
                {
                    DisconnectQuietly(server);
                }
            }
        }
        finally
        {
            DisconnectQuietly(server);
            try { server.Dispose(); } catch { }
        }
    }

    private static void DisconnectQuietly(NamedPipeServerStream server)
    {
        try
        {
            if (server.IsConnected)
                server.Disconnect();
        }
        catch (ObjectDisposedException)
        {
            // Dispose 与 Serve 的 finally 并发时句柄已关闭,属正常收尾。
        }
        catch (IOException)
        {
            // 客户端先断开导致管道状态失效。
        }
        catch (InvalidOperationException)
        {
            // 连接已不在,无需重复断。
        }
    }

    public void Dispose()
    {
        NamedPipeServerStream? server;
        lock (_sync)
        {
            if (_disposed)
                return;
            _disposed = true;
            server = _server;
        }
        try
        {
            _cts.Cancel();
            server?.Dispose();
        }
        catch (ObjectDisposedException)
        {
        }

        // 等管道线程退出收尾,避免 Dispose 后后台仍在访问已释放句柄;限时防回调卡 UI 时拖死关闭。
        if (!ReferenceEquals(Thread.CurrentThread, _thread) && _thread.IsAlive)
            _thread.Join(TimeSpan.FromSeconds(2));
    }

    /// <summary>测试用:确认管道服务线程已退出。</summary>
    internal Thread ServeThread => _thread;

    /// <summary>
    /// 解析 shell 送来的命令。目前只有 telnet:
    /// 「telnet 主机 [端口]」或「telnet 主机:端口」,端口默认 23。
    /// 纯函数,单独可测。
    /// </summary>
    public static bool TryParseTelnet(string line, out string host, out int port)
    {
        host = "";
        port = 23;

        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2 || parts[0] != "telnet")
            return false;

        host = parts[1];
        if (parts.Length > 2 && !int.TryParse(parts[2], out port))
            return false;

        // 主机:端口 连写也认,跟快速连接栏一个习惯。
        var colon = host.LastIndexOf(':');
        if (colon > 0 && int.TryParse(host[(colon + 1)..], out var joined))
        {
            host = host[..colon];
            port = joined;
        }

        if (port is < 1 or > 65535)
            return false;

        // 空主机、拆完端口还剩冒号的(「:23」这类)都不认。
        return host.Length > 0 && !host.Contains(':');
    }

    /// <summary>
    /// shell 命令 → 一台临时设备(不落盘),主窗口拿它走 ConnectDevice 开标签。
    ///
    /// 【一个 CLI 操作所有协议】
    /// ssh / rdp / vnc 的地址写法统一走一套(用户@主机:端口、协议前缀、IPv6 方括号),
    /// 解析直接复用 QuickConnectParser —— 各处各写一套的话,习惯早晚会漂移。
    /// ssh 额外认 -p / -l 两个旗标,跟系统 ssh 的手感对齐;
    /// com / serial 是串口名 + 可选波特率。
    ///
    /// 【裸命令走弹窗】只敲协议名不带参数时返回 null + 空 error ——
    /// 空 error 是「去弹窗填参数」的暗号(MainWindow 见它开 ManualConnectDialog),
    /// 跟真解析失败(error 非空)区分开。
    /// </summary>
    public static DeviceRecord? ParseCommand(string line, out string error)
    {
        error = "";
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
        {
            error = "空命令";
            return null;
        }

        var verb = parts[0].ToLowerInvariant();
        var rest = string.Join(' ', parts.Skip(1));

        // 裸命令:不报用法错,交给弹窗路(见类型注释)。
        if (parts.Length == 1 && BareProtocol(line) is not null)
            return null;

        switch (verb)
        {
            case "telnet":
                if (!TryParseTelnet(line, out var host, out var port))
                {
                    error = "用法: telnet <主机> [端口],默认 23";
                    return null;
                }

                return new DeviceRecord { Protocol = HostProtocol.Telnet, Host = host, Port = port };

            case "ssh":
                var address = ApplySshFlags(rest, out error);
                return address is null ? null : ParseAddress(address, HostProtocol.Ssh, out error);

            case "rdp":
                // shell 里允许裸 IP:用户名/密码交给连接前弹窗补(ConnectDevice 见空用户名就弹)。
                return ParseAddress(rest, HostProtocol.Rdp, out error, allowMissingUser: true);

            case "vnc":
                return ParseAddress(rest, HostProtocol.Vnc, out error);

            case "com":
            case "serial":
                return ParseSerial(rest, out error);

            default:
                error = $"不认识的命令: {verb}(支持 ssh / telnet / rdp / vnc / com)";
                return null;
        }
    }

    /// <summary>
    /// 裸命令(只有一个协议名、不带参数)→ 弹窗要预置的协议。
    /// shell 里只敲 ssh 就是「我要连 SSH,参数弹窗填」:MainWindow 拿它开
    /// ManualConnectDialog 并预选对应协议页。带参数返回 null,走 ParseCommand。
    /// </summary>
    public static HostProtocol? BareProtocol(string line)
    {
        var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 1)
            return null;

        return parts[0].ToLowerInvariant() switch
        {
            "ssh" => HostProtocol.Ssh,
            "telnet" => HostProtocol.Telnet,
            "rdp" => HostProtocol.Rdp,
            "vnc" => HostProtocol.Vnc,
            "com" or "serial" => HostProtocol.Serial,
            _ => null,
        };
    }

    private static DeviceRecord? ParseAddress(string address, HostProtocol protocol, out string error,
        bool allowMissingUser = false)
    {
        var record = QuickConnectParser.Parse(address, protocol, out error);
        if (record is null)
            return null;

        if (!allowMissingUser)
        {
            var problem = QuickConnectParser.ConnectError(record);
            if (problem is not null)
            {
                error = problem;
                return null;
            }
        }

        return record;
    }

    /// <summary>
    /// ssh 的 -p 端口 / -l 用户:折进地址串再交给统一解析。
    /// 地址里已经写了用户/端口时旗标不覆盖 —— 显式写在地址里的优先。
    /// </summary>
    private static string? ApplySshFlags(string rest, out string error)
    {
        error = "";
        var tokens = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        string? port = null;
        string? user = null;
        var address = new List<string>();

        for (var i = 0; i < tokens.Length; i++)
        {
            var t = tokens[i];
            if (t == "-p" && i + 1 < tokens.Length)
                port = tokens[++i];
            else if (t.StartsWith("-p") && t.Length > 2)
                port = t[2..];
            else if (t == "-l" && i + 1 < tokens.Length)
                user = tokens[++i];
            else if (t.StartsWith("-l") && t.Length > 2)
                user = t[2..];
            else
                address.Add(t);
        }

        if (address.Count != 1)
        {
            error = "用法: ssh [-p 端口] [-l 用户] <[用户@]主机[:端口]>";
            return null;
        }

        if (port is not null && (!int.TryParse(port, out var p) || p is < 1 or > 65535))
        {
            error = "端口需要是 1-65535 之间的数字";
            return null;
        }

        var text = address[0];
        if (user is not null && !text.Contains('@'))
            text = user + "@" + text;

        // IPv6 方括号里的冒号不算端口标记。
        var hasPort = text.StartsWith('[') ? text.EndsWith(']') == false : text.Contains(':');
        if (port is not null && !hasPort)
            text += ":" + port;

        return text;
    }

    private static DeviceRecord? ParseSerial(string rest, out string error)
    {
        error = "";
        var tokens = rest.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0
            || tokens[0].Length < 4
            || !tokens[0][..3].Equals("COM", StringComparison.OrdinalIgnoreCase)
            || !tokens[0][3..].All(char.IsAsciiDigit))
        {
            error = "用法: com <COM口> [波特率],如 com COM3 9600";
            return null;
        }

        var baud = 9600;
        if (tokens.Length > 1 && (!int.TryParse(tokens[1], out baud) || baud <= 0))
        {
            error = "波特率要是正整数,如 9600 / 115200";
            return null;
        }

        return new DeviceRecord { Protocol = HostProtocol.Serial, Host = tokens[0], Port = 0, BaudRate = baud };
    }

    /// <summary>
    /// 注入脚本的落盘位置,跟日志同一个应用数据目录。
    /// 【仅 Windows】脚本是 PowerShell 写的(Linux 版不向 shell 注入任何脚本)。
    /// </summary>
#if !TALOS_LINUX
    public static string ProfilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TalosDesk", "shell-profile.ps1");

    /// <summary>
    /// 把启动脚本写盘(每次启动覆盖,跟版本走)。写不进就拉倒 ——
    /// shell 会退回不带命令的裸启动,核心体验不受影响。
    /// </summary>
    public static void EnsureProfile(string? path = null)
    {
        try
        {
            var target = path ?? ProfilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            // 带 BOM:Windows PowerShell 5.1 无 BOM 时按 ANSI 读,中文提示会乱码。
            File.WriteAllText(target, ProfileText, new UTF8Encoding(true));
        }
        catch (Exception ex)
        {
            AppLog.Write($"[shell桥] 启动脚本写不进: {ex.Message}");
        }
    }
#endif

    /// <summary>
    /// 本机 PowerShell 的启动脚本:装上 ssh / telnet / rdp / vnc / com 五个命令。
    /// 函数不自己讲协议 —— 把命令送回主窗口,用应用自己的协议栈开标签:
    /// 一个 CLI 就能操作所有协议的连接,不依赖系统装没装客户端。
    /// 想绕过内置命令用系统自带的,敲全名 ssh.exe 即可(PowerShell 函数优先于 exe)。
    ///
    /// 【不包 #if !TALOS_LINUX】这段是原样字符串,里面有多行以 # 开头的 PowerShell 注释;
    /// 非活动预处理区里的 # 行会被当成预处理指令报 CS1024。它只是字面量不依赖 Windows,
    /// Linux 上多编译一个没人用的常量无影响。
    /// </summary>
    private const string ProfileText = """
        # TalosDesk 本机 shell 启动脚本:补上系统没有/不好用的连接命令。
        # 命令送回 TalosDesk 主窗口,用应用自己的协议栈开会话标签。
        # 敲 talos 看全部用法;想用系统自带的 ssh.exe 就敲全名。
        function Send-TalosShellCommand {
            param([string]$Line, [string]$Name)
            try {
                $pipe = New-Object System.IO.Pipes.NamedPipeClientStream('.', 'TalosDesk.ShellBridge', [System.IO.Pipes.PipeDirection]::InOut, [System.IO.Pipes.PipeOptions]::None, [System.Security.Principal.TokenImpersonationLevel]::Anonymous, [System.IO.HandleInheritability]::None)
                $pipe.Connect(2000)
                # 命令整行一次写;回执按行读。缓冲在服务端建管时给足,不会互等。
                $bytes = [System.Text.Encoding]::UTF8.GetBytes("$Line`n")
                $pipe.Write($bytes, 0, $bytes.Length)
                $pipe.Flush()
                $reader = New-Object System.IO.StreamReader($pipe)
                $ack = $reader.ReadLine()
                $pipe.Dispose()
                if ($ack -like 'err *') {
                    Write-Host "${Name}: $($ack.Substring(4))" -ForegroundColor Red
                }
            }
            catch {
                Write-Host "${Name}: 联系不上 TalosDesk 主窗口(应用没在运行?)" -ForegroundColor Red
            }
        }
        function telnet {
            param(
                [Parameter(Position = 0)][string]$Target,
                [Parameter(Position = 1)][int]$Port = 23
            )
            if (-not $Target) {
                Send-TalosShellCommand 'telnet' 'telnet'
                return
            }
            if ($Target -eq '/?' -or $Target -eq '-?') {
                Write-Host '用法: telnet <主机> [端口] —— 开 Telnet 会话标签,默认端口 23;只敲 telnet 弹窗填参数'
                return
            }
            Send-TalosShellCommand "telnet $Target $Port" 'telnet'
        }
        function ssh {
            param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
            if (-not $Rest) {
                Send-TalosShellCommand 'ssh' 'ssh'
                return
            }
            if ($Rest[0] -eq '/?' -or $Rest[0] -eq '-?') {
                Write-Host '用法: ssh [-p 端口] [-l 用户] <[用户@]主机[:端口]> —— 开 SSH 会话标签;只敲 ssh 弹窗填参数'
                return
            }
            Send-TalosShellCommand ("ssh " + ($Rest -join ' ')) 'ssh'
        }
        function rdp {
            param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
            if (-not $Rest) {
                Send-TalosShellCommand 'rdp' 'rdp'
                return
            }
            if ($Rest[0] -eq '/?' -or $Rest[0] -eq '-?') {
                Write-Host '用法: rdp <[用户@]主机[:端口]> —— 开 RDP 图形标签,只输 IP 时弹窗补用户名/密码;只敲 rdp 弹窗填参数'
                return
            }
            Send-TalosShellCommand ("rdp " + ($Rest -join ' ')) 'rdp'
        }
        function vnc {
            param([Parameter(ValueFromRemainingArguments = $true)][string[]]$Rest)
            if (-not $Rest) {
                Send-TalosShellCommand 'vnc' 'vnc'
                return
            }
            if ($Rest[0] -eq '/?' -or $Rest[0] -eq '-?') {
                Write-Host '用法: vnc <主机[:端口]> —— 开 VNC 图形标签,默认端口 5900;只敲 vnc 弹窗填参数'
                return
            }
            Send-TalosShellCommand ("vnc " + ($Rest -join ' ')) 'vnc'
        }
        function com {
            param(
                [Parameter(Position = 0)][string]$PortName,
                [Parameter(Position = 1)][int]$Baud = 9600
            )
            if (-not $PortName) {
                Send-TalosShellCommand 'com' 'com'
                return
            }
            if ($PortName -eq '/?' -or $PortName -eq '-?') {
                Write-Host '用法: com <COM口> [波特率] —— 开串口标签,如 com COM3 115200;只敲 com 弹窗填参数'
                return
            }
            Send-TalosShellCommand "com $PortName $Baud" 'com'
        }
        function talos {
            Write-Host 'TalosDesk 内置连接命令(都在本应用里开标签):'
            Write-Host '  ssh [-p 端口] [-l 用户] <[用户@]主机[:端口]>'
            Write-Host '  telnet <主机> [端口]'
            Write-Host '  rdp <[用户@]主机[:端口]>'
            Write-Host '  vnc <主机[:端口]>'
            Write-Host '  com <COM口> [波特率]'
            Write-Host '  只敲协议名(ssh/telnet/rdp/vnc/com)弹窗填连接参数'
        }
        # 彩色提示符:用户@主机 青色、路径 蓝色、> 用默认前景色。
        #
        # 为什么用 Write-Host 分段上色、prompt 只返回一个空格:
        # PSReadLine 拿返回串的字符数算光标位置。把 ANSI 转义塞进返回值,
        # 它会把这些不可见字节也当成占位字符,命令行一长光标就飘、退格也错位。
        # 颜色交给 Write-Host 直接写控制台,返回值只留光标前的那一个空格。
        #
        # 家目录显示成 ~:跟 Linux 提示符一个口径,长路径不至于把一行挤满。
        function global:prompt {
            $path = $PWD.Path
            if ($env:USERPROFILE -and $path.StartsWith($env:USERPROFILE, [System.StringComparison]::OrdinalIgnoreCase)) {
                $path = '~' + $path.Substring($env:USERPROFILE.Length)
            }
            Write-Host "$env:USERNAME@$env:COMPUTERNAME" -NoNewline -ForegroundColor Cyan
            Write-Host ":$path" -NoNewline -ForegroundColor Blue
            Write-Host '>' -NoNewline
            ' '
        }
        """;
}