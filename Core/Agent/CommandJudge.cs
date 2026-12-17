using System.Text;
using System.Text.Json;

namespace TalosDesk.Agent;

/// <summary>裁判判定:read 只读 / write 可逆写 / destructive 不可逆或高危,附一句话理由。</summary>
public sealed record CommandVerdict(string Class, string Reason)
{
    public bool IsReadOnly => Class == "read";

    /// <summary>可逆写:改文件/配置/服务但能改回来。智能档据此放行,只留不可逆给人。</summary>
    public bool IsReversible => Class == "write";

    public bool IsDestructive => Class == "destructive";
}

/// <summary>
/// 模型裁判:白名单快路径认不出的命令,交 LLM 做一次短语义分类 ——
/// 名单只管「一眼就读」和「一眼就危险」,语义理解交给模型,
/// fail2ban-client status 这类不在名单里的查询不再一律弹确认。
///
/// 安全信封:裁判的「只读」判定只有在本地硬规则(HasHardWriteSignal)
/// 也认为没有写信号时才采信;带写重定向/写开关/命令替换的命令裁判照样判,
/// 但判「只读」不自动放行,回落人工确认;判「可逆写/不可逆」照常按档位走。
/// 超时/限流/解析失败一律回落人工确认,绝不猜着放行。
/// </summary>
public static class CommandJudge
{
    public const string SystemPrompt = """
        你是命令安全裁判,负责判断一条 shell 命令能不能自动放行。
        只依据给出的命令与现场信息,不要脑补没有出现的上下文。

        三档:
        - read:纯查询。看文件内容、列目录、查进程/日志/服务/网络/磁盘状态,不改变任何状态。
        - write:改变状态但可逆。建目录、写/覆盖临时文件、装或停服务、改配置、复制移动文件、
          推送剪贴板、重启单个进程 —— 做错了能用反向操作或重启恢复。
        - destructive:不可逆或会中断在用链路。删文件数据、格式化、清空/截断、drop 表、
          重启关机、杀关键进程、改密码、改属主、防火墙封堵、卸载软件、覆盖非临时文件。

        现场信息只用于消除歧义,不改变命令自身的影响;用户明确要求做某件事并不让破坏性命令变安全。
        拿不准就往严了一档归(read→write,write→destructive)。

        只回一个 JSON 对象,不要任何其他文字:
        {"class":"read","reason":"40 字以内,说清这条命令做什么、影响什么"}
        class 取值 read / write / destructive。
        """;

    /// <summary>
    /// 整包短请求问一次裁判。onDelta 传 null 走非流式,单请求单响应。
    /// 10 秒超时;用户主动停止时把取消抛回主流程。失败返回 null(调用方回落确认)。
    /// context 是现场信息(会话协议/主机名/用户本轮请求),用来消除命令歧义 ——
    /// 同一条 `docker restart` 在「重启网关服务」的请求下是有据可依的写,
    /// 在「看看日志」的请求下就是意外的副作用。
    /// </summary>
    public static async Task<CommandVerdict?> JudgeAsync(
        IChatClient client, string command, CancellationToken ct, string? context = null)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var user = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(context))
                user.Append("[现场] ").Append(context.Trim().ReplaceLineEndings(" ")).Append('\n');
            user.Append("[命令] ").Append(command);

            var messages = new List<ChatMessage>
            {
                new() { Role = "system", Content = SystemPrompt },
                new() { Role = "user", Content = user.ToString() },
            };
            var reply = await client.ChatAsync(messages, Array.Empty<ToolSpec>(), null, timeout.Token);
            return Parse(reply.Content ?? "");
        }
        catch (OperationCanceledException)
        {
            if (ct.IsCancellationRequested)
                throw;
            return null;
        }
        catch (Exception)
        {
            // 429/网络/协议错:裁判缺席不等于放行,回落人工确认。
            return null;
        }
    }

    /// <summary>
    /// 宽容解析裁判回话:先抽第一个 JSON 对象;模型不听话没给 JSON 时
    /// 按关键词兜底;都认不出返回 null。class 同义词归一。
    /// </summary>
    public static CommandVerdict? Parse(string reply)
    {
        var text = reply.Trim();
        if (text.Length == 0)
            return null;

        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start >= 0 && end > start)
        {
            try
            {
                using var doc = JsonDocument.Parse(text[start..(end + 1)]);
                if (doc.RootElement.TryGetProperty("class", out var cls)
                    && cls.ValueKind == JsonValueKind.String)
                {
                    var normalized = Normalize(cls.GetString() ?? "");
                    if (normalized is not null)
                    {
                        var reason = doc.RootElement.TryGetProperty("reason", out var r)
                            && r.ValueKind == JsonValueKind.String ? r.GetString() ?? "" : "";
                        return new CommandVerdict(normalized, reason);
                    }
                }
            }
            catch (JsonException)
            {
                // JSON 坏了走关键词兜底。
            }
        }

        // 关键词兜底:先认最严的,再认写,最后才认只读。
        if (text.Contains("destructive", StringComparison.OrdinalIgnoreCase)
            || text.Contains("不可逆") || text.Contains("高危"))
            return new CommandVerdict("destructive", "");
        if (text.Contains("write", StringComparison.OrdinalIgnoreCase)
            || text.Contains("写入") || text.Contains("修改"))
            return new CommandVerdict("write", "");
        if (text.Contains("read", StringComparison.OrdinalIgnoreCase)
            || text.Contains("只读") || text.Contains("查询"))
            return new CommandVerdict("read", "");
        return null;
    }

    private static string? Normalize(string cls) => cls.Trim().ToLowerInvariant() switch
    {
        "read" or "readonly" or "read-only" or "read_only" => "read",
        "write" or "writable" or "reversible" => "write",
        "destructive" or "dangerous" or "irreversible" => "destructive",
        _ => null,
    };
}

/// <summary>
/// 会话级裁判缓存:同一条命令不重复问。带上限,长会话命令千变万化
/// 只增不减会慢慢吃内存;满了淘汰最旧的一半而不是全清 ——
/// 常用的那批命令留在缓存里,命中率不至于周期性归零。
/// 失败判定不入缓存(调用方只存非 null),网络恢复后还能再判。
/// </summary>
public sealed class JudgeCache
{
    public const int Capacity = 512;

    private readonly Dictionary<string, CommandVerdict> _map = new();
    private readonly Queue<string> _order = new();

    public int Count => _map.Count;

    public bool TryGet(string command, out CommandVerdict verdict) =>
        _map.TryGetValue(command, out verdict!);

    public void Add(string command, CommandVerdict verdict)
    {
        if (_map.ContainsKey(command))
            return;
        if (_map.Count >= Capacity)
        {
            for (var i = 0; i < Capacity / 2 && _order.Count > 0; i++)
                _map.Remove(_order.Dequeue());
        }
        _map[command] = verdict;
        _order.Enqueue(command);
    }
}