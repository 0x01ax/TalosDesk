namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 运维高频同义/等价说法表。检索召回增强:
/// 用户说「重启」也该命中写着 reboot 的资料,说「内存」也该命中 memory。
///
/// 只增不改 —— 命中某组就把组内其余说辞补进查询词,原查询词照常参与打分,
/// 因此只可能提升召回,不会挤掉原本能命中的结果。
/// </summary>
public static class Synonyms
{
    private static readonly string[][] Groups =
    {
        new[] { "重启", "重新启动", "restart", "reboot" },
        new[] { "端口", "port" },
        new[] { "内存", "memory", "mem" },
        new[] { "磁盘", "硬盘", "disk" },
        new[] { "日志", "log" },
        new[] { "代理", "proxy" },
        new[] { "密码", "口令", "password" },
        new[] { "密钥", "私钥", "key" },
        new[] { "证书", "certificate", "cert" },
        new[] { "连接", "连接不上", "connect" },
        new[] { "超时", "timeout" },
        new[] { "转发", "映射", "forward" },
        new[] { "上传", "upload" },
        new[] { "下载", "download" },
    };

    /// <summary>查询命中某组就返回该组其余说辞;一个组都没命中就返回空。</summary>
    public static IReadOnlyList<string> Expand(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return Array.Empty<string>();

        var extra = new List<string>();
        foreach (var group in Groups)
        {
            if (!group.Any(g => query.Contains(g, StringComparison.OrdinalIgnoreCase)))
                continue;
            foreach (var term in group)
            {
                if (!query.Contains(term, StringComparison.OrdinalIgnoreCase))
                    extra.Add(term);
            }
        }
        return extra;
    }
}
