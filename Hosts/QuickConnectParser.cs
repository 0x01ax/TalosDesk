using System.Text.RegularExpressions;

namespace TalosDesk.Hosts;

/// <summary>
/// 快捷连接条输入的一行字,解析成「连哪台、用什么端口、什么用户」。
///
/// 【为什么要单独一个类型】
/// 解析是纯逻辑:给一行字,得到一个结果。不该跟界面沾在一起 ——
/// 这样它能单测,改了也不会牵动 WPF。
///
/// 【支持的写法】
///   1.2.3.4                 端口默认 22,用户用「上次用过的」
///   1.2.3.4:2222            指定端口
///   root@1.2.3.4            指定用户
///   root@1.2.3.4:2222       两者都指定
///   [2001:db8::1]:2222      IPv6,方括号是必须的
///   2001:db8::1             IPv6,不带端口
///   nscA-01                 主机名 —— 之后由清单去匹配是不是已保存的主机
///
/// 【解析不了就报出来,不要瞎猜】
/// 输入框里可能是一个主机名而不是地址(「nscA-01」),所以「不像地址」不等于非法。
/// 只有明显不对的(端口不是数字、空的)才算失败。
/// </summary>
public sealed record QuickTarget(string Host, int? Port, string? User)
{
    /// <summary>端口:写了就用写的,没写就是 22。</summary>
    public int EffectivePort => Port ?? 22;

    /// <summary>这台是不是看着像个 IP/主机名(而不是别的什么东西)。</summary>
    public bool LooksLikeHost => Host.Length > 0;

    /// <summary>
    /// 能不能当成「连一台新的机器」——也就是没有对应的已保存主机。
    /// 主机名(不含点、不是数字)大概率是清单里的名字,交给清单去匹配。
    /// </summary>
    public bool MightBeSavedName =>
        !Host.Contains('.') && !Host.Contains(':') && !Host.All(char.IsDigit);
}

/// <summary>快捷连接输入的解析器。</summary>
public static class QuickConnectParser
{
    /// <summary>
    /// 解析一行输入。成功返回 true,失败返回 false 并给出原因。
    ///
    /// 失败只有两种:空的,或者端口不是个正整数。其余都算成功 ——
    /// 「nscA-01」这种不是地址的输入,交给后面的清单匹配去处理。
    /// </summary>
    public static bool TryParse(string? text, out QuickTarget target, out string error)
    {
        target = null!;
        error = "";

        var trimmed = (text ?? "").Trim();
        if (trimmed.Length == 0)
        {
            error = "先填一个地址或主机名";
            return false;
        }

        // 里面不能再有空格 —— 「root 1.2.3.4」这种不是我们支持的写法。
        if (trimmed.Contains(' ', StringComparison.Ordinal))
        {
            error = "地址里不能有空格";
            return false;
        }

        string user = "";
        string hostPort = trimmed;

        // 用户名:第一个 @ 之前。但 IPv6 的地址里没有 @,所以取第一个就行。
        var at = trimmed.IndexOf('@');
        if (at > 0)
        {
            user = trimmed[..at];
            hostPort = trimmed[(at + 1)..];

            if (user.Length == 0)
            {
                error = "用户名是空的";
                return false;
            }
        }

        string host;
        int? port = null;

        if (hostPort.StartsWith('['))
        {
            // IPv6 带端口:[2001:db8::1]:2222
            var close = hostPort.IndexOf(']');
            if (close < 0)
            {
                error = "IPv6 地址缺右方括号";
                return false;
            }

            host = hostPort[1..close];
            var rest = hostPort[(close + 1)..];
            if (rest.StartsWith(':'))
            {
                if (!TryParsePort(rest[1..], out var parsed, out error))
                    return false;

                port = parsed;
            }
            else if (rest.Length > 0)
            {
                error = "IPv6 地址后面跟了看不懂的东西";
                return false;
            }
        }
        else
        {
            // 普通情况:最后一个冒号后面是端口。
            //
            // 【坑】IPv6 不带方括号时全是冒号,不能按最后一个冒号切 ——
            // "2001:db8::1" 会被切成 "2001:db8:" 和 "1",后者被当成端口 1。
            // 所以先判断这是不是 IPv6:含两个以上冒号且不含点,就是 IPv6。
            var lastColon = hostPort.LastIndexOf(':');
            var colonCount = hostPort.Count(c => c == ':');
            var isBareIpv6 = colonCount >= 2 && !hostPort.Contains('.');

            if (lastColon > 0 && !isBareIpv6)
            {
                host = hostPort[..lastColon];

                // 【端口解析失败必须整个解析失败】
                //
                // 以前这里把 ParsePort 的返回值扔了,错误信息也被覆盖掉了 ——
                // 结果是「1.2.3.4:abc」被当成合法输入,端口直接丢了,
                // 然后连到 22 端口上去。用户以为自己连的是 abc 那个端口。
                //
                // 端口写错了就该当场报出来,不能猜。
                if (!TryParsePort(hostPort[(lastColon + 1)..], out var parsed, out error))
                    return false;

                port = parsed;
            }
            else
            {
                host = hostPort;
            }
        }

        if (host.Length == 0)
        {
            error = "地址是空的";
            return false;
        }

        target = new QuickTarget(host, port, user.Length == 0 ? null : user);
        return true;
    }

    /// <summary>
    /// 解析端口。失败直接返回 false —— 端口写错了就该当场报出来,
    /// 不能「猜一个」然后照着猜错的端口去连。
    /// </summary>
    private static bool TryParsePort(string text, out int port, out string error)
    {
        port = 0;
        error = "";

        if (text.Length == 0)
        {
            error = "端口是空的";
            return false;
        }

        if (!int.TryParse(text, out port))
        {
            error = "端口得是数字";
            return false;
        }

        if (port is < 1 or > 65535)
        {
            error = "端口超范围了";
            return false;
        }

        return true;
    }

    /// <summary>
    /// 把一行输入还原成「用户@主机:端口」的样子,用来记历史和显示。
    /// </summary>
    public static string Format(QuickTarget target, string fallbackUser)
    {
        var user = string.IsNullOrEmpty(target.User) ? fallbackUser : target.User;
        var port = target.Port is { } p ? $":{p}" : "";
        return string.IsNullOrEmpty(user) ? $"{target.Host}{port}" : $"{user}@{target.Host}{port}";
    }
}
