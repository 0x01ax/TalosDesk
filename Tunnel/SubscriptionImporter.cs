using TalosDesk.Hosts;

namespace TalosDesk.Tunnel;

/// <summary>
/// 一次订阅导入的预演结果:哪些是新的、哪些是已导入但服务端改了参数的、哪些原样不动、哪些用不了。
///
/// 【为什么先预演】订阅动辄几十上百条节点。直接覆盖入库会让用户手里正在用的那条
/// 悄悄换了地址;而全都不动,机场换密码之后又得手工一条条重录。
/// 预演把决定权交回给用户:预览里看得见「新增 12 / 更新 3 / 不变 40 / 不可用 5」。
/// </summary>
public sealed class SubscriptionImportPlan
{
    public List<SubscriptionEntry> New { get; } = new();
    public List<SubscriptionEntry> Refreshed { get; } = new();
    public List<SubscriptionEntry> Unchanged { get; } = new();
    public List<SubscriptionEntry> Unsupported { get; } = new();

    public int ImportableCount => New.Count + Refreshed.Count;

    /// <summary>一句话摘要,卡片与对话框共用。</summary>
    public string Summary =>
        $"新增 {New.Count} · 更新 {Refreshed.Count} · 不变 {Unchanged.Count} · 不可用 {Unsupported.Count}";
}

/// <summary>入库之后回给调用方的计数,用于提示与日志。</summary>
public sealed record SubscriptionImportResult(int Added, int Updated, int Skipped)
{
    public int Touched => Added + Updated;
}

/// <summary>
/// 把 <see cref="SubscriptionEntry"/> 落成代理设置清单里的记录。
///
/// 【认同一节点的方式】只用 <see cref="TunnelNode.Identity"/>(协议 + 地址 + 端口 + 口令指纹),
/// 不用订阅里给的名字:机场改名字比改端口频繁得多,拿名字当主键会每次刷新都造一堆重复记录。
/// </summary>
public static class SubscriptionImporter
{
    private const string TunnelPrefix = "T:";
    private const string PlainPrefix = "P:";

    /// <summary>预演:拿解析结果和现有清单比一遍,不写盘。</summary>
    public static SubscriptionImportPlan Plan(
        IEnumerable<SubscriptionEntry> entries,
        IReadOnlyCollection<ProxyRecord> existing)
    {
        var index = new Dictionary<string, ProxyRecord>(StringComparer.Ordinal);
        foreach (var record in existing)
        {
            var key = IdentityOf(record);
            if (key.Length > 0)
                index.TryAdd(key, record);
        }

        var plan = new SubscriptionImportPlan();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in entries)
        {
            if (!entry.Usable)
            {
                plan.Unsupported.Add(entry);
                continue;
            }

            var key = IdentityOf(entry);
            if (key.Length == 0 || !seen.Add(key))
                continue; // 订阅里同一节点写了两遍,只算一次

            if (!index.TryGetValue(key, out var match))
                plan.New.Add(entry);
            else if (Differs(match, entry))
                plan.Refreshed.Add(entry);
            else
                plan.Unchanged.Add(entry);
        }

        return plan;
    }

    /// <summary>
    /// 入库。只写 <paramref name="chosen"/> 里点过勾的条目。
    /// 记录 Id 保持不变 —— 设备上挂着的 ProxyId 不能因为一次刷新就断掉。
    /// </summary>
    public static SubscriptionImportResult Apply(
        IEnumerable<SubscriptionEntry> chosen,
        string sourceId,
        string sourceName) =>
        ApplyTo(chosen, ProxyStore.Instance.Proxies, ProxyStore.Instance.Upsert, sourceId, sourceName);

    /// <summary>
    /// 入库本体,清单与落盘动作都从外面给 —— 单测能拿一个内存列表跑完整流程,
    /// 不必写进 %APPDATA% 里那份真清单。
    /// </summary>
    internal static SubscriptionImportResult ApplyTo(
        IEnumerable<SubscriptionEntry> chosen,
        IReadOnlyList<ProxyRecord> existing,
        Action<ProxyRecord> save,
        string sourceId,
        string sourceName)
    {
        var index = new Dictionary<string, ProxyRecord>(StringComparer.Ordinal);
        foreach (var record in existing)
        {
            var key = IdentityOf(record);
            if (key.Length > 0)
                index.TryAdd(key, record);
        }

        var added = 0;
        var updated = 0;
        var skipped = 0;

        foreach (var entry in chosen)
        {
            if (!entry.Usable)
            {
                skipped++;
                continue;
            }

            var key = IdentityOf(entry);
            if (index.TryGetValue(key, out var match))
            {
                Refresh(match, entry);
                save(match);
                updated++;
                continue;
            }

            var fresh = NewRecord(entry, sourceId, sourceName);
            save(fresh);
            if (key.Length > 0)
                index[key] = fresh;
            added++;
        }

        return new SubscriptionImportResult(added, updated, skipped);
    }

    /// <summary>
    /// 某个订阅上次导进来、这次订阅里已经消失的节点。只报告不删除 ——
    /// 用户可能刚刚把它当成唯一能用的出口,自动删掉比留一条失效记录糟得多。
    /// </summary>
    public static List<ProxyRecord> Vanished(string sourceId, IEnumerable<SubscriptionEntry> entries) =>
        Vanished(sourceId, entries, ProxyStore.Instance.Proxies);

    internal static List<ProxyRecord> Vanished(
        string sourceId,
        IEnumerable<SubscriptionEntry> entries,
        IReadOnlyList<ProxyRecord> existing)
    {
        var alive = new HashSet<string>(
            entries.Where(e => e.Usable).Select(IdentityOf),
            StringComparer.Ordinal);

        return existing
            .Where(p => p.Node is not null && p.Node.SourceId == sourceId && !alive.Contains(IdentityOf(p)))
            .ToList();
    }

    /// <summary>一条记录的比对键;不产生索引值的记录(跳板机)返回空串。</summary>
    public static string IdentityOf(ProxyRecord record)
    {
        if (record.Kind == ProxyKind.Tunnel && record.Node is not null)
            return TunnelPrefix + record.Node.Identity;

        if (record.Kind is ProxyKind.Socks5 or ProxyKind.Http)
            return PlainPrefix + $"{record.Kind}|{record.Host.ToLowerInvariant()}|{record.Port}|{record.User}";

        return "";
    }

    private static string IdentityOf(SubscriptionEntry entry)
    {
        if (entry.Node is not null)
            return TunnelPrefix + entry.Node.Identity;

        if (entry.Proxy is not null)
            return PlainPrefix + $"{entry.Proxy.Kind}|{entry.Proxy.Host.ToLowerInvariant()}|" +
                   $"{entry.Proxy.Port}|{entry.Proxy.User}";

        return "";
    }

    private static ProxyRecord NewRecord(SubscriptionEntry entry, string sourceId, string sourceName)
    {
        if (entry.Proxy is not null)
        {
            var proxy = entry.Proxy.Clone();
            proxy.Note = Note(sourceName);
            proxy.ImportName = entry.Name;
            return proxy;
        }

        var node = entry.Node!.Clone();
        node.SourceId = sourceId;

        return new ProxyRecord
        {
            Name = entry.Name,
            ImportName = entry.Name,
            Kind = ProxyKind.Tunnel,
            Node = node,
            Note = Note(sourceName),
        };
    }

    /// <summary>没有订阅源名(手工粘贴一次性导入)时不写备注 —— 空白备注比「来自订阅「」」诚实。</summary>
    private static string Note(string sourceName) =>
        string.IsNullOrWhiteSpace(sourceName) ? "" : $"来自订阅「{sourceName}」";

    /// <summary>服务端这次给的参数和手里那份不一样吗(不算名字)。</summary>
    private static bool Differs(ProxyRecord record, SubscriptionEntry entry)
    {
        if (entry.Node is not null)
        {
            var current = record.Node;
            var next = entry.Node;
            if (current is null)
                return true;

            return current.Protocol != next.Protocol
                || !Same(current.Server, next.Server)
                || current.Port != next.Port
                || !Same(current.Method, next.Method)
                || !Same(current.Uuid, next.Uuid)
                || current.AlterId != next.AlterId
                || current.UseTls != next.UseTls
                || !Same(current.Sni, next.Sni)
                || !Same(current.Alpn, next.Alpn)
                || current.AllowInsecure != next.AllowInsecure
                || !Same(current.PinSha256, next.PinSha256)
                || current.Transport != next.Transport
                || !Same(current.Path, next.Path)
                || !Same(current.HostHeader, next.HostHeader)
                || !Same(current.ServiceName, next.ServiceName)
                || !Same(current.RealityShortId, next.RealityShortId)
                || !Same(current.ClientFingerprint, next.ClientFingerprint)
                || !Same(Key64(current.RealityPublicKey), Key64(next.RealityPublicKey))
                || !Same(current.ReadPassword(), next.ReadPassword());
        }

        if (entry.Proxy is not null)
        {
            return record.Kind != entry.Proxy.Kind
                || !Same(record.Host, entry.Proxy.Host)
                || record.Port != entry.Proxy.Port
                || !Same(record.User, entry.Proxy.User)
                || !Same(record.ReadPassword(), entry.Proxy.ReadPassword());
        }

        return false;
    }

    private static bool Same(string? left, string? right) =>
        string.Equals(left ?? "", right ?? "", StringComparison.Ordinal);

    /// <summary>公钥是字节,不是字符串;直接比内容,避免引用相等导致的「看着一样却总刷新」。</summary>
    private static string Key64(byte[]? key) => key is null ? "" : Convert.ToBase64String(key);

    /// <summary>
    /// 用订阅里的新参数刷新一条已有记录。名字只在用户没改过的情况下跟着换 ——
    /// 用户把它改成「机房 A 出口」之后,机场改个名不该把这个名字冲掉。
    /// </summary>
    private static void Refresh(ProxyRecord record, SubscriptionEntry entry)
    {
        var renamed = Renamed(record);
        if (!renamed)
            record.Name = entry.Name;

        // 这次的名字存下来,下次刷新就能看出用户后来又改没改。
        record.ImportName = entry.Name;

        if (entry.Proxy is not null)
        {
            var next = entry.Proxy;
            record.Host = next.Host;
            record.Port = next.Port;
            record.User = next.User;
            record.PasswordCipher = next.PasswordCipher;
            return;
        }

        var node = entry.Node!.Clone();
        node.Name = renamed ? record.Node?.Name ?? entry.Name : entry.Name;

        // 节点自身的 Id 也保留:诊断日志里可能已经在引用它。
        node.Id = record.Node?.Id ?? node.Id;
        node.SourceId = record.Node?.SourceId ?? "";
        record.Node = node;
    }

    /// <summary>
    /// 用户是否手工改过名字(当前名字和上次从订阅拿到的名字不一致)。
    ///
    /// 【为什么看 <see cref="ProxyRecord.ImportName"/>】隧道节点里还留着 Node.Name
    /// 可当参照,普通 SOCKS5 / HTTP 记录没有 —— 统一用一个字段,两条路才都不会丢用户改名。
    /// 升级前导入的老记录没有这个字段,回落到 Node.Name。
    /// </summary>
    private static bool Renamed(ProxyRecord record)
    {
        var imported = string.IsNullOrWhiteSpace(record.ImportName) ? record.Node?.Name ?? "" : record.ImportName;
        return !string.IsNullOrWhiteSpace(record.Name)
               && !string.IsNullOrWhiteSpace(imported)
               && !string.Equals(record.Name, imported, StringComparison.Ordinal);
    }
}
