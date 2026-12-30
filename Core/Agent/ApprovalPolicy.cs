using System.Text;
using System.Text.RegularExpressions;

namespace TalosDesk.Agent;

/// <summary>审批三档。措辞面向用户:人工确认 / 智能确认 / 自动执行。</summary>
public enum ApprovalMode
{
    /// <summary>只读工具放行,其余逐条确认。</summary>
    Manual,

    /// <summary>只读与可逆操作放行;不可逆操作、认不出是否只读的命令确认。</summary>
    Smart,

    /// <summary>全部放行,不可逆(含危险命令)仍强制确认。</summary>
    Auto,
}

/// <summary>一次操作的风险档。</summary>
public enum RiskClass
{
    /// <summary>只读:看状态、列清单、截图。任何档位都不拦。</summary>
    ReadOnly,

    /// <summary>可逆:改得回来,或只影响看得见、随时能停的界面状态。</summary>
    Reversible,

    /// <summary>不可逆:删数据、断活链路、系统级动作。任何档位都要人点头。</summary>
    Destructive,
}

/// <summary>结构化风险评估。Reason 直接上审批卡,让用户知道助手凭什么认为它安全/危险。</summary>
public sealed record RiskAssessment(RiskClass Class, string Reason)
{
    public bool IsReadOnly => Class == RiskClass.ReadOnly;
    public bool IsDestructive => Class == RiskClass.Destructive;
}

/// <summary>
/// 审批判定。纯函数,单独钉测试 —— 这是模型碰主机前的最后一道闸,
/// 判错了要么烦死用户(什么都问),要么放跑危险命令。
/// </summary>
public static class ApprovalPolicy
{
    public static ApprovalMode ParseMode(string? mode) => mode switch
    {
        "smart" => ApprovalMode.Smart,
        "auto" => ApprovalMode.Auto,
        _ => ApprovalMode.Manual,
    };

    public static string ModeId(ApprovalMode mode) => mode switch
    {
        ApprovalMode.Smart => "smart",
        ApprovalMode.Auto => "auto",
        _ => "manual",
    };

    /// <summary>这些工具天生只读,任何模式下都不拦。</summary>
    private static readonly HashSet<string> ReadOnlyTools = new(StringComparer.Ordinal)
    {
        "read_terminal", "list_sessions", "sftp_list", "sftp_read", "remote_screenshot",
        "search_knowledge", "list_knowledge", "list_hosts", "get_host", "list_forwards",
        "get_clipboard", "read_app_log", "app_info", "probe_connection", "list_proxies",
        "self_diagnose",
        // 知识库存事实资料,不直接改变系统提示;守则库会注入系统提示,见 ReversibleTools。
        "save_knowledge",
        // 任务待办只改面板清单与本地存档,不碰任何主机状态。
        "update_todos",
    };

    /// <summary>
    /// 可逆的低风险动作:智能档与自动档直接放行,人工档仍逐条确认。
    /// 入选条件 — 要么改得回来(建目录/改名/下载),要么只影响看得见、随时能停的界面状态。
    /// </summary>
    private static readonly HashSet<string> ReversibleTools = new(StringComparer.Ordinal)
    {
        // 屏幕操作 = 替用户动手:敲的东西在屏幕上看得见,随时能停。
        "remote_click", "remote_type", "remote_scroll", "remote_drag",
        // 终端按键同理:发出去的键在终端里看得见,随时能停。
        "send_terminal_keys",
        // 剪贴板推给远程会覆盖远端剪贴板,但再推一次就恢复。
        "set_clipboard", "remote_set_clipboard",
        // 发起连接走应用自己的凭据弹窗;新增隧道/保存主机随时可改回。
        "connect_session", "focus_session", "start_forward", "add_forward", "save_host",
        // 远端文件:建目录、改名、下载到本地都能再改回来。
        "sftp_mkdir", "sftp_rename", "sftp_download",
        // save_lesson 会改变后续每轮注入系统提示的行为守则;可用 manage_lessons 停用撤回,归可逆写。
        "save_lesson",
    };

    /// <summary>不可逆或影响在用链路:所有档位都要人点头。</summary>
    private static readonly HashSet<string> DestructiveTools = new(StringComparer.Ordinal)
    {
        "disconnect_session", "delete_host", "remove_forward", "stop_forward",
        "sftp_write", "sftp_upload", "sftp_delete",
    };

    /// <summary>天然只读的工具(不含命令类,命令要看具体文本)。</summary>
    public static bool IsReadOnlyTool(string name) => ReadOnlyTools.Contains(name);

    /// <summary>执行 shell 命令的工具:共用命令白名单、危险模式、裁判与审批卡原文展示。</summary>
    public static bool IsShellCommandTool(string name) => name is "run_command" or "exec_command";

    /// <summary>
    /// 同一步里可以并行跑的工具:只读且不共享可变状态。
    /// sftp_read 内部有锁,并发安全;list_* / read_terminal 读 UI 线程状态,不并行。
    /// </summary>
    public static bool IsParallelSafeTool(string name) => name is
        "sftp_read" or "search_knowledge" or "read_app_log" or "app_info" or "probe_connection";

    /// <summary>
    /// 这次调用要不要人确认。
    /// 先定风险档(Assess),再按档位策略:
    /// 人工档 = 只读以外全问;智能档 = 只问不可逆与「认不出是不是只读」的命令;
    /// 自动档 = 只问不可逆。危险命令在任何档位都强制确认。
    /// </summary>
    public static bool NeedsApproval(ApprovalMode mode, string toolName, string? payload) => mode switch
    {
        // 人工档:命令逐条看原文,其余非只读工具照问。
        ApprovalMode.Manual => IsShellCommandTool(toolName) || !Assess(toolName, payload).IsReadOnly,
        ApprovalMode.Smart => SmartNeedsHuman(toolName, payload),
        ApprovalMode.Auto => Assess(toolName, payload).IsDestructive,
        _ => true,
    };

    /// <summary>
    /// 智能档判定:只读与可逆的界面/应用内操作放行;不可逆操作与
    /// 白名单认不出的 shell 命令交给人或模型裁判。
    /// 命令类的「可逆写」也不自动放行 —— 白名单没认出它是写,不等于它安全,
    /// 让裁判看过语义再决定(见 CommandJudge)。
    /// </summary>
    private static bool SmartNeedsHuman(string toolName, string? payload)
    {
        var risk = Assess(toolName, payload);
        return risk.Class switch
        {
            RiskClass.ReadOnly => false,
            RiskClass.Reversible => IsShellCommandTool(toolName),
            _ => true,
        };
    }

    /// <summary>
    /// 风险定档。命令类看白名单与危险正则;其余工具查表,
    /// 表外的按不可逆处理(fail-closed:不认识的工具不该被自动放行)。
    /// </summary>
    public static RiskAssessment Assess(string toolName, string? payload)
    {
        if (IsShellCommandTool(toolName))
        {
            var command = payload ?? "";
            if (IsDangerous(command))
                return new RiskAssessment(RiskClass.Destructive, "命中危险命令");
            return IsReadOnlyCommand(command)
                ? new RiskAssessment(RiskClass.ReadOnly, "只读命令")
                : new RiskAssessment(RiskClass.Reversible, "未识别为只读的命令");
        }

        if (toolName == "manage_lessons")
            return AssessManageLessons(payload);

        if (ReadOnlyTools.Contains(toolName))
            return new RiskAssessment(RiskClass.ReadOnly, "只读");

        // 往终端敲字就是替人下命令:内容里有危险命令,风险等同于直接执行。
        if (toolName == "remote_type" && IsDangerous(payload ?? ""))
            return new RiskAssessment(RiskClass.Destructive, "输入内容含危险命令");

        // 组合键要按具体键位定档:Ctrl+Alt+Del 一下就把现场锁死了。
        if (toolName == "remote_key")
            return IsDangerousKeyCombo(payload)
                ? new RiskAssessment(RiskClass.Destructive, "系统级组合键")
                : new RiskAssessment(RiskClass.Reversible, "普通按键");

        if (DestructiveTools.Contains(toolName))
            return new RiskAssessment(RiskClass.Destructive, "不可逆操作");

        if (ReversibleTools.Contains(toolName))
            return new RiskAssessment(RiskClass.Reversible, "可逆操作");

        return new RiskAssessment(RiskClass.Destructive, "未登记的工具");
    }

    /// <summary>守则管理按动作定档:list 只读;enable/disable 可逆撤回;缺 action 或乱填一律失败关闭。</summary>
    private static RiskAssessment AssessManageLessons(string? payload)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(
                string.IsNullOrWhiteSpace(payload) ? "{}" : payload);
            var action = doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
                && doc.RootElement.TryGetProperty("action", out var a)
                ? a.GetString()?.Trim().ToLowerInvariant()
                : null;
            return action switch
            {
                "list" => new RiskAssessment(RiskClass.ReadOnly, "只读列出守则"),
                "disable" or "enable" => new RiskAssessment(RiskClass.Reversible, "启停守则,可随时改回"),
                _ => new RiskAssessment(RiskClass.Destructive, "未识别的守则管理动作"),
            };
        }
        catch (System.Text.Json.JsonException)
        {
            return new RiskAssessment(RiskClass.Destructive, "参数无法解析,按不可逆处理");
        }
    }

    /// <summary>
    /// 系统级组合键:交给远端等于按电源/锁屏/任务管理器,一步就丢现场。
    /// 其余字母键、方向键都可逆,不拦。
    /// </summary>
    private static bool IsDangerousKeyCombo(string? payload)
    {
        var text = (payload ?? "").ToLowerInvariant();
        return text.Contains("ctrl+alt+del") || text.Contains("ctrl-alt-del")
            || text.Contains("ctrl+alt+delete")
            || text.Contains("alt+f4") || text.Contains("win+l") || text.Contains("win+r")
            || text.Contains("meta+l") || text.Contains("meta+r");
    }

    // ---- 只读命令判定 ----

    private static readonly HashSet<string> ReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "cat", "type", "head", "tail", "less", "more", "tac", "nl",
        "ps", "top", "htop", "df", "du", "free", "uptime", "whoami", "id", "hostname",
        "uname", "pwd", "echo", "ipconfig", "ping", "traceroute",
        "tracert", "nslookup", "dig", "netstat", "ss", "arp",
        "grep", "egrep", "fgrep", "find", "which", "where", "whereis", "env", "printenv",
        "date", "cal", "w", "who", "last", "history", "lsblk", "lscpu", "lsmod", "lsof",
        "vmstat", "iostat", "sar", "dmesg", "journalctl", "systeminfo", "tasklist",
        "ver", "vol", "tree", "findstr", "getmac",
        // 文本管道:只读 stdin 写 stdout,不落盘(sed -i、sort -o 这类写开关另有护栏)。
        "awk", "sed", "wc", "sort", "uniq", "cut", "tr", "join", "paste", "comm", "diff",
        "strings", "stat", "printf", "basename", "dirname", "realpath", "readlink",
        "md5sum", "sha256sum", "zcat", "zgrep",
        // 登录/审计类:Linux 排查与串口控制台常用。
        "lastb", "lastlog", "ac", "utmpdump",
        // 串口/网络设备管道过滤词(Cisco 的 show | include 这类)。
        "include", "exclude", "begin",
        // Windows/PowerShell 只读补遗(Format-Volume 这类写动词不在里面,仍会被危险模式拦)。
        "query", "qwinsta", "measure-object", "out-string", "sort-object", "group-object",
        "format-table", "format-list", "format-wide", "where-",
        "show", "display", "get-", "select-", "test-", "get-childitem",
        "compare-object", "convertto-json", "convertfrom-json", "resolve-dnsname",
        // 硬件/安全状态只读补遗。ip/route/ifconfig/hostnamectl/timedatectl 带写子命令
        // (link set/route add/set-hostname),不放单词白名单,走短语级判定。
        "getenforce", "sestatus", "aa-status", "findmnt", "blkid", "file", "groups",
        "nproc", "arch", "lsmem", "lspci", "lsusb", "lsattr", "getfacl", "atq",
        "cksum", "sum", "expand", "unexpand", "fold", "fmt", "pr", "tsort", "shuf", "rev", "seq",
    };

    /// <summary>两个词才算只读的前缀(systemctl 本身可写,只有 status 子命令只读)。</summary>
    private static readonly string[] ReadOnlyPhrases =
    {
        "systemctl status", "systemctl list", "systemctl is-", "systemctl cat", "systemctl show",
        "git status", "git log", "git diff", "git show", "git branch", "git remote", "git tag",
        "git stash list", "git config --get", "git config --list", "git ls-files", "git blame", "git shortlog",
        "docker ps", "docker images", "docker logs", "docker inspect", "docker stats",
        "docker top", "docker info", "docker version", "docker port", "docker diff",
        "kubectl get", "kubectl describe", "kubectl logs", "kubectl top", "kubectl version",
        "kubectl api-resources", "kubectl config view", "kubectl config get-contexts", "kubectl explain",
        // 防火墙/封禁:查状态、列规则是排查刚需,只读放行;unban/flush/-F 这类写不在短语里,照旧确认。
        "fail2ban-client status", "fail2ban-client get", "fail2ban-client banned",
        "iptables -L", "iptables -S", "iptables -nL", "iptables -vL", "iptables --list", "iptables --list-rules",
        "ip6tables -L", "ip6tables -S", "ip6tables -nL", "ip6tables --list",
        "nft list", "ufw status", "firewall-cmd --list", "firewall-cmd --get", "firewall-cmd --query", "firewall-cmd --state",
        // ip/route/ifconfig 带写子命令(link set/route add),只认查询形态。
        "ip addr", "ip a", "ip address", "ip route", "ip r", "ip rule", "ip neigh",
        "ip link show", "ip -s link", "ip -br", "ip netns list", "ip maddr",
        "route -n", "route print", "route get", "ifconfig -a",
        "bridge link", "bridge fdb", "bridge vlan",
        "tc qdisc show", "tc class show", "tc filter show", "tc -s qdisc",
        "hostnamectl status", "timedatectl status", "timedatectl show", "timedatectl list-timezones",
        "localectl status", "loginctl list", "loginctl show", "loginctl session-status",
        "swapon -s", "swapon --show", "crontab -l",
        // 包管理查询:列清单/看详情只读;install/remove 不在短语里。
        "npm ls", "npm list", "npm view", "npm info", "npm config get", "npm root",
        "pip list", "pip show", "pip freeze", "pip check",
        "apt list", "apt show", "apt-cache", "yum list", "yum info", "yum history",
        "dnf list", "dnf info", "rpm -q", "dpkg -l", "dpkg -s", "dpkg -L", "pacman -Q",
        // 数据库/缓存状态查询。
        "redis-cli info", "redis-cli ping", "redis-cli get", "redis-cli dbsize", "redis-cli exists",
        "redis-cli ttl", "redis-cli type", "redis-cli keys", "redis-cli scan", "redis-cli llen",
        "redis-cli hgetall", "redis-cli smembers", "redis-cli config get",
        "mysqladmin status", "mysqladmin ping", "mysqladmin processlist", "mysqladmin version",
    };

    /// <summary>
    /// 白名单动词里的「写开关」:find -delete/-exec、sort -o、dmesg -c、history -c/-w、sed -i
    /// 都会落盘或清缓冲,带这些开关就不认只读。宁可误判成「要确认」。
    /// </summary>
    private static bool HasWriteSwitch(string part)
    {
        var verb = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
        return verb.ToLowerInvariant() switch
        {
            "find" => part.Contains("-delete") || part.Contains("-exec") || part.Contains("-ok") || part.Contains("-fprint"),
            "sort" => part.Contains(" -o") || part.Contains("--output"),
            "dmesg" => part.Contains(" -c") || part.Contains(" -C") || part.Contains("--clear") || part.Contains("--read-clear"),
            "history" => part.Contains(" -c") || part.Contains(" -d") || part.Contains(" -w"),
            "sed" => part.Contains(" -i") || part.Contains("--in-place"),
            _ => false,
        };
    }

    /// <summary>
    /// 硬写信号「信封」:写文件的重定向、命令替换/反引号、任一段的写开关、危险模式。
    /// 丢输出的重定向(2&gt;/dev/null、2&gt;&amp;1)不算信号 —— 它们不写任何文件。
    /// 带硬信号的命令模型裁判照样可以判,但判「只读」不采信(见 AgentPanel.Chat.cs)。
    /// </summary>
    public static bool HasHardWriteSignal(string command)
    {
        var text = command.Trim();
        if (text.Length == 0)
            return true;
        if (text.Contains('`') || text.Contains("$("))
            return true;
        if (!RedirectsAreHarmless(text))
            return true;
        if (IsDangerous(text))
            return true;
        foreach (var part in Segments(text))
            if (HasWriteSwitch(part))
                return true;
        return false;
    }

    /// <summary>
    /// 扫一遍命令里的 &gt;:全部是丢弃到空设备(/dev/null、NUL)或 fd 复制/关闭
    /// (2&gt;&amp;1、&gt;&amp;2、2&gt;&amp;-)就算无害;只要有一个重定向到真实文件就返回 false。
    /// </summary>
    private static bool RedirectsAreHarmless(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '>')
                continue;
            var j = i + 1;
            // fd 复制/关闭:>&1、2>&1、2>&-。
            if (j < text.Length && text[j] == '&')
            {
                j++;
                if (j >= text.Length || (text[j] != '-' && !char.IsDigit(text[j])))
                    return false;
                while (j < text.Length && char.IsDigit(text[j]))
                    j++;
                i = j - 1;
                continue;
            }
            // 追加重定向按同样规则只看目标。
            if (j < text.Length && text[j] == '>')
                j++;
            while (j < text.Length && char.IsWhiteSpace(text[j]))
                j++;
            var start = j;
            while (j < text.Length && !char.IsWhiteSpace(text[j]) && ";|&<>".IndexOf(text[j]) < 0)
                j++;
            if (!IsNullSink(text[start..j]))
                return false;
            i = j - 1;
        }
        return true;
    }

    private static bool IsNullSink(string target)
    {
        var trimmed = target.Trim().Trim('"', '\'');
        return trimmed.Equals("/dev/null", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("nul", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 管道/连接分段,剥掉 sudo 前缀(sudo 本身不读不写,看它包的那条)。
    /// 引号里的 | ; &amp;&amp; 是参数不是分隔符(grep -E "^(Storage|SystemMaxUse)" ...),不切。
    /// </summary>
    private static List<string> Segments(string text)
    {
        var parts = new List<string>();
        var sb = new StringBuilder();
        char quote = '\0';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (quote != '\0')
            {
                sb.Append(c);
                if (c == quote)
                    quote = '\0';
                continue;
            }
            if (c is '\'' or '"')
            {
                quote = c;
                sb.Append(c);
                continue;
            }
            var isSep = c is ';' or '|' or '\n'
                || (c == '&' && i + 1 < text.Length && text[i + 1] == '&');
            if (!isSep)
            {
                sb.Append(c);
                continue;
            }
            if (c == '&')
                i++; // 吃掉 && 的第二个 &
            Flush();
        }
        Flush();
        return parts;

        void Flush()
        {
            var part = sb.ToString().Trim();
            sb.Clear();
            if (part.StartsWith("sudo ", StringComparison.OrdinalIgnoreCase))
                part = part["sudo ".Length..].Trim();
            if (part.Length > 0)
                parts.Add(part);
        }
    }

    /// <summary>
    /// 命令是不是只读:无硬写信号,且每个管道/连接段都以白名单动词或短语开头。
    /// 这是零成本快路径;名单外的命令交给模型裁判语义判定(见 CommandJudge)。
    /// 宁可误判成「要确认」,不可把写命令放过去。
    /// </summary>
    public static bool IsReadOnlyCommand(string command)
    {
        var text = command.Trim();
        if (text.Length == 0 || HasHardWriteSignal(text))
            return false;

        var any = false;
        foreach (var part in Segments(text))
        {
            any = true;
            if (ReadOnlyPhrases.Any(p => part.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                continue;

            var verb = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            // 带 - 尾巴的条目(get-/select-)是前缀:PowerShell 的 Get-* 系都是读。
            if (!ReadOnlyVerbs.Contains(verb)
                && !ReadOnlyVerbs.Any(v => v.EndsWith('-') && verb.StartsWith(v, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return any;
    }

    // ---- 危险模式 ----

    private static readonly Regex[] DangerousPatterns = new[]
    {
        // rm 带 -rf / -fr(含拆开写的 -r -f)
        new Regex(@"\brm\s+(-[a-z]*r[a-z]*f|-[a-z]*f[a-z]*r|-[a-z]+\s+-[a-z]+)", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\bmkfs(\.\w+)?\s", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\bdd\s+[^|;]*of=/dev/", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\b(reboot|shutdown|halt|poweroff)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\binit\s+[06]\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 裸的 format 是磁盘格式化;PowerShell 的 Format-Table / Format-List 是只读排版,
        // 后面紧跟 - 的一律让给 Format-Volume 那条专门规则管。
        new Regex(@"\bformat\b(?!-)|\b(fdisk|parted)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\b(del|rd|rmdir)\s+/[sq]", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"Remove-Item[^|;]*-Recurse", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\b(Format-Volume|Stop-Computer|Restart-Computer|Clear-Disk|Initialize-Disk)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\b(userdel|net\s+user)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\breg\s+(delete|add)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\bdrop\s+(database|table)\b|\btruncate\s+table\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"chmod\s+(-R\s+)?777\s+/", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@":\(\)\s*\{", RegexOptions.Compiled),
        new Regex(@"\bkill\s+-9\s+1\b", RegexOptions.Compiled),
        new Regex(@">\s*/dev/sd", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 直接重定向进系统目录:一条 echo 就能让机器下次起不来,不可逆。
        new Regex(@">>?\s*/(etc|boot|usr|bin|sbin|lib|lib64|opt|var/lib)/",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // 管道直接把下载内容交给解释器执行(curl x | bash 这一类):执行什么完全不可预知。
        new Regex(@"\|\s*(sudo\s+)?(ba|z|k|da)?sh\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
        new Regex(@"\|\s*(python[23]?|perl|ruby|node|powershell|pwsh|iex)\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled),
        // PowerShell 把字符串当代码跑:下载即执行常写成 iex(new-object net.webclient)...
        new Regex(@"\b(iex|invoke-expression)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
    };

    /// <summary>命中任一危险模式就强制确认,自动执行模式也不例外。</summary>
    public static bool IsDangerous(string text) =>
        text.Length > 0 && DangerousPatterns.Any(p => p.IsMatch(text));
}