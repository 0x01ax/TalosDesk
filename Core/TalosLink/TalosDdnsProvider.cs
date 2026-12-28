using System.Net.Http;
using System.Text.Json;

namespace TalosDesk.TalosLink;

/// <summary>服务商凭据字段描述:弹窗按这个列表动态生成输入框,后续新增服务商只需加一条实现。</summary>
public sealed record TalosDdnsField(string Key, string Label, bool Secret = false, string Placeholder = "");

public enum TalosDdnsFailure
{
    None,
    /// <summary>鉴权或权限错误:重试也不会好,直接显示原因。</summary>
    Auth,
    /// <summary>参数或请求被服务商拒绝(域名不存在、记录格式不对):不重试。</summary>
    Invalid,
    /// <summary>网络错误、超时、限流或 5xx:可以退避重试。</summary>
    Transient,
}

public sealed record TalosDdnsProviderResult(bool Ok, TalosDdnsFailure Failure, string Message)
{
    public static TalosDdnsProviderResult Success { get; } = new(true, TalosDdnsFailure.None, "");

    public static TalosDdnsProviderResult Fail(TalosDdnsFailure failure, string message) => new(false, failure, message);
}

public sealed record TalosDdnsUpdateRequest(
    string Hostname,
    string Ip,
    IReadOnlyDictionary<string, string> Credentials,
    HttpClient Http)
{
    public string Credential(string key) =>
        Credentials.TryGetValue(key, out var value) ? value ?? "" : "";
}

/// <summary>DDNS 服务商:把域名对应的 A 记录更新到当前公网 IP。</summary>
public interface IDdnsProvider
{
    string Id { get; }

    /// <summary>界面显示名(中文原文,UI 侧过 <see cref="Loc.T"/>)。</summary>
    string DisplayName { get; }

    /// <summary>是否替用户自动提交更新。手动域名托管在路由器等别处,只做解析校验。</summary>
    bool AutoUpdate { get; }

    IReadOnlyList<TalosDdnsField> Fields { get; }

    Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token);
}

/// <summary>DDNS 服务商注册表:Id 是落盘值,认不出的按手动域名处理。</summary>
public static class TalosDdnsProviders
{
    public const string ManualId = "manual";
    public const string DuckDnsId = "duckdns";
    public const string CloudflareId = "cloudflare";
    public const string AliyunId = "aliyun";
    public const string DnspodId = "dnspod";
    public const string CustomId = "custom";

    public static IReadOnlyList<IDdnsProvider> All { get; } = new IDdnsProvider[]
    {
        new ManualDdnsProvider(),
        new DuckDnsProvider(),
        new CloudflareDdnsProvider(),
        new AliyunDdnsProvider(),
        new DnspodDdnsProvider(),
        new CustomUrlDdnsProvider(),
    };

    public static IDdnsProvider? Find(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
            return null;
        var value = id.Trim();
        foreach (var provider in All)
        {
            if (string.Equals(provider.Id, value, StringComparison.OrdinalIgnoreCase))
                return provider;
        }

        return null;
    }

    public static IDdnsProvider Get(string? id) => Find(id) ?? All[0];

    public static bool IsKnown(string? id) => Find(id) is not null;
}

/// <summary>一次 HTTP 请求的结果:Ok 时 Failure 为 null;失败时已归类。</summary>
internal sealed record TalosHttpReply(int Status, string Body, TalosDdnsProviderResult? Failure)
{
    public bool Ok => Failure is null;
}

/// <summary>服务商请求的公共收发:把网络异常与 HTTP 状态码归类成「可重试 / 不可重试」。</summary>
internal static class TalosDdnsHttp
{
    public static async Task<TalosHttpReply> SendAsync(HttpClient http, HttpRequestMessage message, string service, CancellationToken token)
    {
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, token).ConfigureAwait(false);
            var body = response.Content is null ? "" : await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
                return new TalosHttpReply(status, body, null);
            return new TalosHttpReply(status, body, Classify(service, status, body));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new TalosHttpReply(0, "", TalosDdnsProviderResult.Fail(TalosDdnsFailure.Transient, Loc.T($"{service} 请求超时")));
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            return new TalosHttpReply(0, "", TalosDdnsProviderResult.Fail(TalosDdnsFailure.Transient, Loc.T($"{service} 请求失败：{ex.Message}")));
        }
    }

    /// <summary>按状态码归类非 2xx 响应:401/403 鉴权失败,429 与 5xx 可重试,其余当请求无效。</summary>
    public static TalosDdnsProviderResult Classify(string service, int status, string body)
    {
        var failure = status switch
        {
            401 or 403 => TalosDdnsFailure.Auth,
            429 or >= 500 => TalosDdnsFailure.Transient,
            _ => TalosDdnsFailure.Invalid,
        };
        var reason = failure switch
        {
            TalosDdnsFailure.Auth => Loc.T($"{service} 鉴权失败（HTTP {status}）"),
            TalosDdnsFailure.Transient => Loc.T($"{service} 暂时不可用（HTTP {status}）"),
            _ => Loc.T($"{service} 拒绝了请求（HTTP {status}）"),
        };
        var detail = Snippet(body);
        return TalosDdnsProviderResult.Fail(failure, detail.Length > 0 ? reason + "：" + detail : reason);
    }

    /// <summary>把响应体压成单行短文本,用于错误原因展示(不含任何凭据)。</summary>
    public static string Snippet(string? body)
    {
        var text = (body ?? "").Trim().Replace('\r', ' ').Replace('\n', ' ');
        if (text.Length == 0)
            return "";
        return text.Length <= 120 ? text : text[..120] + "…";
    }

    /// <summary>从 JSON 对象里取字符串字段:类型不对(数字/对象/null)时返回空串,不抛异常。</summary>
    public static string ReadString(JsonElement element, string property)
    {
        if (element.ValueKind != JsonValueKind.Object)
            return "";
        if (!element.TryGetProperty(property, out var value))
            return "";
        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? "",
            JsonValueKind.Number => value.GetRawText(),
            _ => "",
        };
    }
}
