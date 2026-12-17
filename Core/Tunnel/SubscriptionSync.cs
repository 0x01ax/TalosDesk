using System.IO;
using System.Net.Http;
using System.Text;
using TalosDesk.Hosts;
using TalosDesk.Platform;

namespace TalosDesk.Tunnel;

/// <summary>
/// 订阅同步:拉取 → 解析 → 增量入库 → 记录结果(含失败退避)。
///
/// 【为什么退避而不是死磕】机场地址失效、订阅过期、网络抖动都会失败。
/// 固定间隔重试会在被墙的时候每分钟打一次没意义的请求;按 2 的幂退到 1 小时上限,
/// 既不会放弃,也不会把自己刷成对方眼里的攻击者。
///
/// 【为什么不走我们自己的代理】拉订阅本身要是绕代理,机场域名解析不到的时候反而
/// 永远恢复不了。这里始终独立出去;代理只用于它导进来的节点。
///
/// 【但可以走系统代理】被墙的面板靠用户已经开着的代理/VPN 才能拉到,而那是「这台机器
/// 现在怎么上网」的事实,不是我们的连路设置。所以这里用 UseSystemProxy,
/// 而不是 ProxyStore 里那一条。要不要借道由代理设置页的开关决定(<see cref="AppPreferences.UseSystemProxy"/>)。
///
/// 【用自研 HTTP 而不是系统栈】面板常把订阅挂 CDN(302)、用自签或换过证书的 CDN,
/// 还可能只开 TLS 1.3。内置 TLS + 自研 HTTP 这三件事都能接住,系统栈在 Win10 上
/// 只到 1.2。代价是没有连接复用——订阅一天才拉几次,无所谓。
/// </summary>
public static class SubscriptionSync
{
    private const int MinBackoffMinutes = 2;
    private const int MaxBackoffMinutes = 60;

    // 两条通道各留一个实例:开关是「这台机器怎么上网」的事实,不该每拉一次都重建 handler。
    private static readonly HttpClient ViaSystemProxy = CreateHttp(useSystemProxy: true);
    private static readonly HttpClient Direct = CreateHttp(useSystemProxy: false);

    private static HttpClient CreateHttp(bool useSystemProxy) => new(
        new BuiltInHttpHandler("", allowInsecure: true, useSystemProxy))
    {
        Timeout = TimeSpan.FromSeconds(30),
    };

    /// <summary>按用户在「代理设置」页上的开关选通道,见 <see cref="AppPreferences.UseSystemProxy"/>。</summary>
    private static HttpClient Http => (PlatformServices.UseSystemProxy?.Invoke() ?? true) ? ViaSystemProxy : Direct;

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static int _started;

    /// <summary>同步跑完之后触发(在后台线程上),界面自己切回 UI 线程。</summary>
    public static event Action? Changed;

    /// <summary>启动每分钟一次的巡检。重复调用只生效一次。</summary>
    public static void Start()
    {
        if (Interlocked.Exchange(ref _started, 1) == 1)
            return;

        _ = Task.Run(LoopAsync);
    }

    private static async Task LoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (true)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync().ConfigureAwait(false))
                    return;

                await RunDueAsync(CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // 巡检线程不能因为一次意外就静默死掉,否则用户以为定时刷新还开着。
                AppLog.Write($"订阅巡检异常: {ex.Message}");
            }
        }
    }

    /// <summary>把所有到点的、开着定时同步的订阅跑一遍。</summary>
    public static async Task RunDueAsync(CancellationToken ct)
    {
        var now = DateTime.Now;
        var due = SubscriptionStore.Instance.Sources
            .Where(s => s.AutoSync && s.Url.Length > 0 && (s.NextAttempt is null || s.NextAttempt <= now))
            .ToList();

        foreach (var source in due)
        {
            ct.ThrowIfCancellationRequested();
            await RefreshAsync(source, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 刷新一个订阅并把结果写回它自己。<paramref name="preview"/> 不为 null 时
    /// 不自动入库,交给界面做勾选(「导入订阅」走这条路)。
    /// </summary>
    public static async Task<SubscriptionImportResult> RefreshAsync(
        SubscriptionSource source,
        CancellationToken ct,
        Action<SubscriptionImportPlan>? preview = null)
    {
        await Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<SubscriptionEntry> entries;
            try
            {
                entries = await FetchEntriesAsync(source.Url, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is InvalidOperationException or HttpRequestException)
            {
                RecordFailure(source, Describe(ex));
                return new SubscriptionImportResult(0, 0, 0);
            }

            var plan = SubscriptionImporter.Plan(entries, ProxyStore.Instance.Proxies);

            if (preview is not null)
            {
                preview(plan);
                RecordSuccess(source, $"预览 {entries.Count} 条:{plan.Summary}");
                return new SubscriptionImportResult(0, 0, 0);
            }

            // 定时同步与「立即刷新」都按订阅语义处理:新增的也进来,过期的就地更新。
            // 用户在预览对话框里可以只挑一部分,那条路不会走到这里。
            var chosen = plan.New.Concat(plan.Refreshed).ToList();
            var result = SubscriptionImporter.Apply(chosen, source.Id, source.DisplayName);

            var vanished = SubscriptionImporter.Vanished(source.Id, entries);
            var summary = $"新增 {result.Added} · 更新 {result.Updated}";
            if (plan.Unsupported.Count > 0)
                summary += $" · 不可用 {plan.Unsupported.Count}";
            if (vanished.Count > 0)
                summary += $" · 订阅里少了 {vanished.Count} 条(已保留)";

            RecordSuccess(source, summary);
            AppLog.Write($"订阅「{source.DisplayName}」同步完成:{summary}");
            return result;
        }
        finally
        {
            Gate.Release();
        }
    }

    /// <summary>界面勾选之后把选中的条目入库,并把来源记在这个订阅名下。</summary>
    public static SubscriptionImportResult ApplyPicked(
        SubscriptionSource source,
        IEnumerable<SubscriptionEntry> picked)
    {
        var result = SubscriptionImporter.Apply(picked, source.Id, source.DisplayName);
        RecordSuccess(source, $"导入 {result.Added} 条(更新 {result.Updated})");
        return result;
    }

    /// <summary>
    /// 拉一份订阅并解析成节点列表。失败一律抛 <see cref="InvalidOperationException"/>,
    /// 消息直接能给人看 —— 对话框把它原样显示出来,不让用户对着一串英文异常发呆。
    /// </summary>
    public static async Task<List<SubscriptionEntry>> FetchEntriesAsync(string url, CancellationToken ct)
    {
        var text = await FetchAsync(url, ct).ConfigureAwait(false);
        var entries = SubscriptionParser.Parse(text);
        if (entries.Count == 0)
            throw new InvalidOperationException(
                "订阅内容里没认出任何节点(既不是代理配置,也不是分享链接列表)");
        return entries;
    }

    /// <summary>直接拿一段文本解析(粘贴导入用),解析不出也抛带人话的异常。</summary>
    public static List<SubscriptionEntry> ParseText(string text)
    {
        var entries = SubscriptionParser.Parse(text);
        if (entries.Count == 0)
            throw new InvalidOperationException("这段内容里没认出任何节点");
        return entries;
    }

    private static async Task<string> FetchAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        // 部分机场按 UA 返回不同格式;声明成常见的客户端拿到的才是节点列表而不是网页。
        request.Headers.TryAddWithoutValidation("User-Agent", "clash-verge/v1.6.6");
        request.Headers.TryAddWithoutValidation("Accept", "*/*");

        using var response = await Http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"服务端返回 {(int)response.StatusCode} {response.ReasonPhrase}");

        var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
        if (bytes.Length >= 2 && bytes[0] == 0x1F && bytes[1] == 0x8B)
            return ""; // 上面已声明解压;真走到这里说明服务端返回了裸 gzip,当作空内容

        return Encoding.UTF8.GetString(bytes);
    }

    private static string Describe(Exception ex) => ex switch
    {
        InvalidOperationException => ex.Message,
        TaskCanceledException => "请求超时",
        HttpRequestException http when http.StatusCode is not null => $"服务端返回 {(int)http.StatusCode}",
        HttpRequestException => "连不上订阅地址(DNS / 网络 / 证书)",
        _ => ex.Message,
    };

    private static void RecordSuccess(SubscriptionSource source, string summary)
    {
        source.LastSync = DateTime.Now;
        source.LastSummary = summary;
        source.LastError = "";
        source.FailureCount = 0;
        source.NextAttempt = source.AutoSync ? DateTime.Now.AddMinutes(Math.Max(1, source.IntervalMinutes)) : null;
        SubscriptionStore.Instance.Save();
        Changed?.Invoke();
    }

    private static void RecordFailure(SubscriptionSource source, string reason)
    {
        source.FailureCount++;
        source.LastError = reason;
        source.NextAttempt = DateTime.Now.AddMinutes(BackoffMinutes(source.FailureCount));
        SubscriptionStore.Instance.Save();
        AppLog.Write($"订阅「{source.DisplayName}」刷新失败({source.FailureCount}):{reason}");
        Changed?.Invoke();
    }

    private static int BackoffMinutes(int failures)
    {
        var doubled = MinBackoffMinutes * Math.Pow(2, Math.Min(failures - 1, 8));
        return (int)Math.Clamp(doubled, MinBackoffMinutes, MaxBackoffMinutes);
    }
}
