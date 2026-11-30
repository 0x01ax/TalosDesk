using System.Text.RegularExpressions;

namespace TalosDesk.Agent;

/// <summary>审批三档。措辞面向用户:人工确认 / 智能确认 / 自动执行。</summary>
public enum ApprovalMode
{
    /// <summary>写操作逐条确认,只读工具放行。</summary>
    Manual,

    /// <summary>只读命令、屏幕操作与发起连接自动放行;写命令与断开会话确认。</summary>
    Smart,

    /// <summary>全部放行,危险模式仍强制确认。</summary>
    Auto,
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
    public static bool IsReadOnlyTool(string name) => name is
        "read_terminal" or "list_sessions" or "sftp_list" or "sftp_read"
        or "remote_screenshot" or "search_knowledge" or "list_knowledge"
        or "list_hosts" or "get_host" or "list_forwards"
        or "get_clipboard" or "read_app_log" or "app_info" or "probe_connection"
        // 自我升级的沉淀只写本地知识库/守则库,不碰任何远端状态,
        // 风险等同写日志 —— 放行才能让助手在自动档下自主沉淀经验。
        or "save_knowledge" or "save_lesson";

    /// <summary>
    /// 同一步里可以并行跑的工具:只读且不共享可变状态。
    /// sftp_read 内部有锁,并发安全;sftp_list/read_terminal/list_* 没锁或读 UI 线程状态,不并行。
    /// </summary>
    public static bool IsParallelSafeTool(string name) => name is
        "sftp_read" or "search_knowledge" or "read_app_log" or "app_info" or "probe_connection";

    /// <summary>
    /// 这次调用要不要人确认。payload 是命令文本或写入内容(危险模式用它判)。
    /// </summary>
    public static bool NeedsApproval(ApprovalMode mode, string toolName, string? payload)
    {
        if (IsReadOnlyTool(toolName))
            return false;

        // SFTP 是结构化文件操作,不套 shell 危险正则;除列目录/读文本外,三档一律人工确认。
        if (toolName.StartsWith("sftp_", StringComparison.Ordinal))
            return true;

        return mode switch
        {
            ApprovalMode.Manual => true,
            ApprovalMode.Smart => NeedsApprovalSmart(toolName, payload),
            ApprovalMode.Auto => IsDangerous(payload ?? ""),
            _ => true,
        };
    }

    /// <summary>
    /// 助手代替用户的手操作已有屏幕:敲的东西屏幕上看得见、随时能停;
    /// 发起连接走应用自己的凭据弹窗,最坏不过多开一个标签。
    /// 智能档放过这些;人工档照旧逐条确认。
    /// </summary>
    public static bool IsLightTouchTool(string name) => name is
        "remote_key" or "remote_type" or "remote_click" or "connect_session"
        or "remote_scroll" or "remote_drag" or "focus_session" or "start_forward"
        or "set_clipboard" or "remote_set_clipboard";

    /// <summary>
    /// 智能档判定:只读命令与轻操作放行;写命令、断开会话、不认识的工具都要确认。
    /// 断开不可撤销,智能档也拦一道。
    /// </summary>
    private static bool NeedsApprovalSmart(string toolName, string? payload) => toolName switch
    {
        "run_command" => !IsReadOnlyCommand(payload ?? ""),
        "disconnect_session" => true,
        // 删主机/删规则/停隧道都不可撤销或影响在用的链路,智能档也拦一道。
        "delete_host" or "remove_forward" or "stop_forward" => true,
        _ => !IsLightTouchTool(toolName),
    };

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
    /// 硬写信号「信封」:重定向/命令替换/反引号、任一段的写开关、危险模式。
    /// 模型裁判的放行只在这个信封内生效 —— 裁判说只读但带硬信号,一律不信。
    /// </summary>
    public static bool HasHardWriteSignal(string command)
    {
        var text = command.Trim();
        if (text.Length == 0)
            return true;
        if (text.Contains('>') || text.Contains('`') || text.Contains("$("))
            return true;
        if (IsDangerous(text))
            return true;
        foreach (var part in Segments(text))
            if (HasWriteSwitch(part))
                return true;
        return false;
    }

    /// <summary>管道/连接分段,剥掉 sudo 前缀(sudo 本身不读不写,看它包的那条)。</summary>
    private static IEnumerable<string> Segments(string text)
    {
        foreach (var segment in text.Split(new[] { "&&", "||", ";", "|" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var part = segment.Trim();
            if (part.StartsWith("sudo ", StringComparison.OrdinalIgnoreCase))
                part = part["sudo ".Length..].Trim();
            if (part.Length > 0)
                yield return part;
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
        new Regex(@"\b(format|fdisk|parted)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled),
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
    };

    /// <summary>命中任一危险模式就强制确认,自动执行模式也不例外。</summary>
    public static bool IsDangerous(string text) =>
        text.Length > 0 && DangerousPatterns.Any(p => p.IsMatch(text));
}