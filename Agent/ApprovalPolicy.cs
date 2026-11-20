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
        or "remote_screenshot" or "search_knowledge";

    /// <summary>
    /// 这次调用要不要人确认。payload 是命令文本或写入内容(危险模式用它判)。
    /// </summary>
    public static bool NeedsApproval(ApprovalMode mode, string toolName, string? payload)
    {
        if (IsReadOnlyTool(toolName))
            return false;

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
        "remote_key" or "remote_type" or "remote_click" or "connect_session";

    /// <summary>
    /// 智能档判定:只读命令与轻操作放行;写命令、断开会话、不认识的工具都要确认。
    /// 断开不可撤销,智能档也拦一道。
    /// </summary>
    private static bool NeedsApprovalSmart(string toolName, string? payload) => toolName switch
    {
        "run_command" => !IsReadOnlyCommand(payload ?? ""),
        "disconnect_session" => true,
        _ => !IsLightTouchTool(toolName),
    };

    // ---- 只读命令判定 ----

    private static readonly HashSet<string> ReadOnlyVerbs = new(StringComparer.OrdinalIgnoreCase)
    {
        "ls", "dir", "cat", "type", "head", "tail", "less", "more", "tac", "nl",
        "ps", "top", "htop", "df", "du", "free", "uptime", "whoami", "id", "hostname",
        "uname", "pwd", "echo", "ip", "ifconfig", "ipconfig", "ping", "traceroute",
        "tracert", "nslookup", "dig", "netstat", "ss", "arp", "route",
        "grep", "egrep", "fgrep", "find", "which", "where", "whereis", "env", "printenv",
        "date", "cal", "w", "who", "last", "history", "lsblk", "lscpu", "lsmod", "lsof",
        "vmstat", "iostat", "sar", "dmesg", "journalctl", "systeminfo", "tasklist",
        "ver", "vol", "tree", "findstr", "getmac", "hostnamectl", "timedatectl",
        // 文本管道:只读 stdin 写 stdout,不落盘(sed 原地改另有护栏)。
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
        "show", "display", "get-", "select-", "test-path", "get-childitem",
    };

    /// <summary>两个词才算只读的前缀(systemctl 本身可写,只有 status 子命令只读)。</summary>
    private static readonly string[] ReadOnlyPhrases =
    {
        "systemctl status", "systemctl list", "systemctl is-",
        "git status", "git log", "git diff", "git show", "git branch", "git remote -v",
        "docker ps", "docker images", "docker logs", "kubectl get", "kubectl describe",
    };

    /// <summary>
    /// 命令是不是只读:每个管道/连接段都以白名单动词开头,且全文没有重定向写符号。
    /// 宁可误判成「要确认」,不可把写命令放过去。
    /// </summary>
    public static bool IsReadOnlyCommand(string command)
    {
        var text = command.Trim();
        if (text.Length == 0)
            return false;

        // 重定向、命令替换、反引号都可能落盘,一律不认只读。
        if (text.Contains('>') || text.Contains('`') || text.Contains("$("))
            return false;

        foreach (var segment in text.Split(new[] { "&&", "||", ";", "|" }, StringSplitOptions.RemoveEmptyEntries))
        {
            var part = segment.Trim();
            if (part.Length == 0)
                return false;

            // sudo 本身不读不写:只看它包的那条命令(写动词照样被下面的判定拦下)。
            if (part.StartsWith("sudo ", StringComparison.OrdinalIgnoreCase))
                part = part["sudo ".Length..].Trim();
            if (part.Length == 0)
                return false;

            // sed 只有不原地改才算只读:-i / --in-place 会落盘。
            if (part.StartsWith("sed ", StringComparison.OrdinalIgnoreCase)
                && (part.Contains(" -i") || part.Contains("--in-place")))
                return false;

            if (ReadOnlyPhrases.Any(p => part.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                continue;

            var verb = part.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)[0];
            // 带 - 尾巴的条目(get-/select-)是前缀:PowerShell 的 Get-* 系都是读。
            if (!ReadOnlyVerbs.Contains(verb)
                && !ReadOnlyVerbs.Any(v => v.EndsWith('-') && verb.StartsWith(v, StringComparison.OrdinalIgnoreCase)))
                return false;
        }

        return true;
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