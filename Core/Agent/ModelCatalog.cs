using System.Collections.Concurrent;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;

namespace TalosDesk.Agent;

/// <summary>
/// 模型目录:运行时向厂商 GET {base}/models 拉真实在服的模型清单,
/// 代码里的预制清单只当没网/没钥匙时的回落。
///
/// 【为什么拉而不是写死】厂商上下架模型很勤(商汤 6.7 下架后接口直接回
/// model is not found),写死在代码里的清单必然过期;接口自己的 /models
/// 才是权威来源。两种协议都有这个端点:OpenAI 兼容走 Bearer,Anthropic
/// 走 x-api-key + anthropic-version,响应形状统一是 {"data":[{"id":...}]}。
///
/// 【缓存】拉一次管十分钟,弹层反复开、厂商反复切都不该打接口;
/// 拉失败时保留旧清单,选择器不至于突然空掉。
/// </summary>
public static class ModelCatalog
{
    /// <summary>一次拉取的新鲜期;期内重复请求直接回缓存。</summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(10);

    /// <summary>拉模型清单的整体超时。走代理时链路上可能多几次握手,给 10 秒不够,放宽到 20。</summary>
    private static readonly TimeSpan FetchTimeout = TimeSpan.FromSeconds(20);

    private static readonly ConcurrentDictionary<string, Entry> Cache = new();

    private sealed class Entry
    {
        /// <summary>同厂商并发拉取的门:最多一个请求在飞,其余等结果。</summary>
        public readonly SemaphoreSlim Gate = new(1, 1);

        public DateTime At;
        public List<string> Models = new();
        public string? Error;
    }

    /// <summary>拉取结果。失败时 Models 带旧清单(可能为空),调用方可直接回落。</summary>
    public sealed record ModelFetchResult(bool Ok, IReadOnlyList<string> Models, string? Error);

    /// <summary>最近一次成功拉到的清单;没成功过回 null。设置页下拉与选择器弹层都吃它。</summary>
    public static IReadOnlyList<string>? Cached(string providerId) =>
        Cache.TryGetValue(providerId, out var entry) && entry.Models.Count > 0
            ? entry.Models
            : null;

    /// <summary>最近一次拉取的错误信息;设置页状态行展示用。</summary>
    public static string? ErrorOf(string providerId) =>
        Cache.TryGetValue(providerId, out var entry) ? entry.Error : null;

    /// <summary>
    /// 拉某厂商的模型清单。新鲜期内且非 force 直接回缓存;
    /// 地址或密钥缺失不算请求失败,回带提示的失败结果。
    /// </summary>
    public static async Task<ModelFetchResult> RefreshAsync(
        string providerId, string baseUrl, string apiKey, ChatFormat format,
        bool force = false, CancellationToken ct = default, string proxyId = "")
    {
        if (string.IsNullOrWhiteSpace(baseUrl) || string.IsNullOrWhiteSpace(apiKey))
            return new ModelFetchResult(false, Array.Empty<string>(), "先填接口地址与 API Key");

        var entry = Cache.GetOrAdd(providerId, _ => new Entry());
        await entry.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (!force && entry.Models.Count > 0 && DateTime.UtcNow - entry.At < FreshFor)
                return new ModelFetchResult(true, entry.Models, null);

            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + "/models");
                if (format == ChatFormat.Anthropic)
                {
                    request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                    request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                }
                else
                {
                    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                }

                using var response = await ApiTransport.For(proxyId, FetchTimeout).SendAsync(request, ct).ConfigureAwait(false);
                var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                    return Fail(entry, $"接口返回 {(int)response.StatusCode}");

                var models = ParseModelIds(body);
                if (models.Count == 0)
                    return Fail(entry, "接口没返回模型清单");

                entry.At = DateTime.UtcNow;
                entry.Models = models;
                entry.Error = null;
                return new ModelFetchResult(true, models, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException)
            {
                return Fail(entry, ex is TaskCanceledException ? "拉模型清单超时" : "拉模型清单失败");
            }
        }
        finally
        {
            entry.Gate.Release();
        }
    }

    private static ModelFetchResult Fail(Entry entry, string error)
    {
        entry.Error = error;
        return new ModelFetchResult(false, entry.Models, error);
    }

    /// <summary>
    /// 解析 {"data":[{"id":"..."}]}。两种协议的 /models 都是这个形状;
    /// 去空、去重、按名字排序,让两次拉到的清单顺序稳定。
    /// </summary>
    internal static List<string> ParseModelIds(string json)
    {
        var ids = new List<string>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object
            || !doc.RootElement.TryGetProperty("data", out var data)
            || data.ValueKind != JsonValueKind.Array)
            return ids;

        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("id", out var id)
                || id.ValueKind != JsonValueKind.String)
                continue;

            var value = id.GetString();
            if (!string.IsNullOrWhiteSpace(value) && !ids.Contains(value))
                ids.Add(value);
        }

        ids.Sort(StringComparer.Ordinal);
        return ids;
    }

    /// <summary>清缓存。测试用。</summary>
    internal static void Reset() => Cache.Clear();
}
