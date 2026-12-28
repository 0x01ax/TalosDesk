using System.Globalization;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.TalosLink;

/// <summary>手动域名:解析托管在路由器等别处,不替用户提交更新,只由更新器做本地解析校验。</summary>
internal sealed class ManualDdnsProvider : IDdnsProvider
{
    public string Id => TalosDdnsProviders.ManualId;
    public string DisplayName => "手动域名";
    public bool AutoUpdate => false;
    public IReadOnlyList<TalosDdnsField> Fields { get; } = Array.Empty<TalosDdnsField>();

    public Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token) =>
        Task.FromResult(TalosDdnsProviderResult.Success);
}

/// <summary>DuckDNS:子域名 + Token,GET 更新接口返回 OK / KO 纯文本。</summary>
internal sealed class DuckDnsProvider : IDdnsProvider
{
    public string Id => TalosDdnsProviders.DuckDnsId;
    public string DisplayName => "DuckDNS";
    public bool AutoUpdate => true;

    public IReadOnlyList<TalosDdnsField> Fields { get; } = new[]
    {
        new TalosDdnsField("token", "Token", Secret: true),
    };

    public async Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token)
    {
        var secret = request.Credential("token").Trim();
        if (secret.Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("缺少 DuckDNS Token"));

        // DuckDNS 只认子域名前缀(home.duckdns.org → home)。
        var sub = request.Hostname;
        var dot = sub.IndexOf('.');
        if (dot > 0)
            sub = sub[..dot];

        var url = "https://www.duckdns.org/update?domains=" + Uri.EscapeDataString(sub)
            + "&token=" + Uri.EscapeDataString(secret)
            + "&ip=" + Uri.EscapeDataString(request.Ip);
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        var reply = await TalosDdnsHttp.SendAsync(request.Http, message, "DuckDNS", token).ConfigureAwait(false);
        if (!reply.Ok)
            return reply.Failure!;

        var body = reply.Body.Trim();
        if (string.Equals(body, "OK", StringComparison.OrdinalIgnoreCase))
            return TalosDdnsProviderResult.Success;
        return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("DuckDNS 拒绝了更新，请检查子域名和 Token"));
    }
}

/// <summary>
/// Cloudflare:API Token + Zone ID;自动查找已有 A 记录,有则改、无则建。
/// 写入必须 proxied=false(DNS only):远程协助端口不是 HTTP,开了代理只会把流量送进橙云。
/// </summary>
internal sealed class CloudflareDdnsProvider : IDdnsProvider
{
    private const string Service = "Cloudflare";
    private const string ApiBase = "https://api.cloudflare.com/client/v4/zones/";

    public string Id => TalosDdnsProviders.CloudflareId;
    public string DisplayName => "Cloudflare";
    public bool AutoUpdate => true;

    public IReadOnlyList<TalosDdnsField> Fields { get; } = new[]
    {
        new TalosDdnsField("token", "API Token", Secret: true),
        new TalosDdnsField("zoneId", "Zone ID"),
    };

    public async Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token)
    {
        var secret = request.Credential("token").Trim();
        var zoneId = request.Credential("zoneId").Trim();
        if (secret.Length == 0 || zoneId.Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("缺少 Cloudflare API Token 或 Zone ID"));

        var hostname = request.Hostname;
        var recordsUrl = ApiBase + Uri.EscapeDataString(zoneId) + "/dns_records";

        string recordId;
        using (var query = new HttpRequestMessage(HttpMethod.Get, recordsUrl + "?type=A&name=" + Uri.EscapeDataString(hostname) + "&per_page=100"))
        {
            query.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
            var reply = await TalosDdnsHttp.SendAsync(request.Http, query, Service, token).ConfigureAwait(false);
            if (!reply.Ok)
                return reply.Failure!;
            if (!TryParseRecordList(reply.Body, hostname, out recordId, out var parseError))
                return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, parseError);
        }

        // proxied=false 是硬要求:远程协助端口非 HTTP,必须 DNS only。
        var payload = JsonSerializer.Serialize(new CloudflareRecordPayload("A", hostname, request.Ip, 60, false));
        var method = recordId.Length > 0 ? HttpMethod.Put : HttpMethod.Post;
        var writeUrl = recordId.Length > 0 ? recordsUrl + "/" + Uri.EscapeDataString(recordId) : recordsUrl;
        using (var write = new HttpRequestMessage(method, writeUrl))
        {
            write.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", secret);
            write.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            var reply = await TalosDdnsHttp.SendAsync(request.Http, write, Service, token).ConfigureAwait(false);
            if (!reply.Ok)
                return reply.Failure!;
            if (!TryCheckWrite(reply.Body, out var writeError))
                return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, writeError);
        }

        return TalosDdnsProviderResult.Success;
    }

    private sealed record CloudflareRecordPayload(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("content")] string Content,
        [property: JsonPropertyName("ttl")] int Ttl,
        [property: JsonPropertyName("proxied")] bool Proxied);

    /// <summary>解析记录列表:只认 type=A 且 name 完全一致的那条,取它的 id(没有则空串)。</summary>
    internal static bool TryParseRecordList(string body, string hostname, out string recordId, out string error)
    {
        recordId = "";
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = Loc.T("Cloudflare 返回了无法解析的响应");
                return false;
            }

            if (root.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.False)
            {
                error = Loc.T($"Cloudflare 拒绝了请求：{ExtractError(root)}");
                return false;
            }

            if (root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in result.EnumerateArray())
                {
                    if (!string.Equals(TalosDdnsHttp.ReadString(item, "type"), "A", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var name = TalosDdnsHttp.ReadString(item, "name").TrimEnd('.').ToLowerInvariant();
                    if (!string.Equals(name, hostname, StringComparison.Ordinal))
                        continue;
                    var id = TalosDdnsHttp.ReadString(item, "id");
                    if (id.Length > 0)
                    {
                        recordId = id;
                        break;
                    }
                }
            }

            return true;
        }
        catch (JsonException)
        {
            error = Loc.T("Cloudflare 返回了无法解析的响应");
            return false;
        }
    }

    /// <summary>写记录响应校验:必须 success=true,否则带出 errors[0].message。</summary>
    internal static bool TryCheckWrite(string body, out string error)
    {
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("success", out var success)
                || success.ValueKind != JsonValueKind.True)
            {
                error = Loc.T($"Cloudflare 拒绝了请求：{ExtractError(root)}");
                return false;
            }

            return true;
        }
        catch (JsonException)
        {
            error = Loc.T("Cloudflare 返回了无法解析的响应");
            return false;
        }
    }

    private static string ExtractError(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("errors", out var errors)
            && errors.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in errors.EnumerateArray())
            {
                var message = TalosDdnsHttp.ReadString(item, "message");
                if (message.Length > 0)
                    return message;
            }
        }

        return Loc.T("未知错误");
    }
}

/// <summary>
/// 阿里云 DNS(Alidns,2015-01-09):RPC 风格 GET,公共参数 + HMAC-SHA1 签名。
/// 先按 SubDomain 查记录(结果需按 RR+主域精确比对,该接口是模糊匹配),
/// 有则 UpdateDomainRecord,无则 GetMainDomainName 拆主域后 AddDomainRecord。
/// </summary>
internal sealed class AliyunDdnsProvider : IDdnsProvider
{
    private const string Service = "阿里云 DNS";
    private const string Endpoint = "https://alidns.aliyuncs.com/";

    public string Id => TalosDdnsProviders.AliyunId;
    public string DisplayName => "阿里云 DNS";
    public bool AutoUpdate => true;

    public IReadOnlyList<TalosDdnsField> Fields { get; } = new[]
    {
        new TalosDdnsField("accessKeyId", "AccessKey ID"),
        new TalosDdnsField("accessKeySecret", "AccessKey Secret", Secret: true),
    };

    public async Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token)
    {
        var keyId = request.Credential("accessKeyId").Trim();
        var secret = request.Credential("accessKeySecret").Trim();
        if (keyId.Length == 0 || secret.Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("缺少阿里云 AccessKey"));

        var hostname = request.Hostname;
        var describe = await CallAsync(request.Http, keyId, secret, "DescribeSubDomainRecords", new Dictionary<string, string>
        {
            ["SubDomain"] = hostname,
            ["Type"] = "A",
            ["PageSize"] = "100",
            ["PageNumber"] = "1",
        }, token).ConfigureAwait(false);
        if (!describe.Ok)
            return describe.Failure!;
        if (!TryFindRecord(describe.Body, hostname, out var recordId, out var rr, out var value, out var parseError))
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, parseError);

        if (recordId.Length > 0)
        {
            if (value == request.Ip)
                return TalosDdnsProviderResult.Success;

            var update = await CallAsync(request.Http, keyId, secret, "UpdateDomainRecord", new Dictionary<string, string>
            {
                ["RecordId"] = recordId,
                ["RR"] = rr,
                ["Type"] = "A",
                ["Value"] = request.Ip,
                ["TTL"] = "600",
            }, token).ConfigureAwait(false);
            return update.Ok ? TalosDdnsProviderResult.Success : update.Failure!;
        }

        // 没有现成 A 记录:先拆出主域与主机记录再创建。
        var main = await CallAsync(request.Http, keyId, secret, "GetMainDomainName", new Dictionary<string, string>
        {
            ["SubDomain"] = hostname,
        }, token).ConfigureAwait(false);
        if (!main.Ok)
            return main.Failure!;

        var domainName = "";
        var mainRr = "";
        try
        {
            using var doc = JsonDocument.Parse(main.Body);
            domainName = TalosDdnsHttp.ReadString(doc.RootElement, "DomainName");
            mainRr = TalosDdnsHttp.ReadString(doc.RootElement, "RR");
        }
        catch (JsonException)
        {
            // 下面统一按「无法解析主域」返回
        }

        if (domainName.Length == 0 || mainRr.Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T($"无法解析域名 {hostname} 的主域"));

        var add = await CallAsync(request.Http, keyId, secret, "AddDomainRecord", new Dictionary<string, string>
        {
            ["DomainName"] = domainName,
            ["RR"] = mainRr,
            ["Type"] = "A",
            ["Value"] = request.Ip,
            ["TTL"] = "600",
        }, token).ConfigureAwait(false);
        return add.Ok ? TalosDdnsProviderResult.Success : add.Failure!;
    }

    /// <summary>阿里云 RPC 签名用的 URL 编码:在标准转义上补做 RFC 3986 的三处替换。</summary>
    internal static string PercentEncode(string value) =>
        Uri.EscapeDataString(value).Replace("+", "%20").Replace("*", "%2A").Replace("%7E", "~");

    /// <summary>按阿里云 RPC 规则签一个 GET 请求:HMAC-SHA1(secret + "&", "GET&%2F&" + 编码后的规范化查询串)。</summary>
    internal static string Sign(string accessKeySecret, string canonicalQuery)
    {
        var stringToSign = "GET&%2F&" + PercentEncode(canonicalQuery);
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(accessKeySecret + "&"));
        return Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes(stringToSign)));
    }

    private static async Task<TalosHttpReply> CallAsync(
        HttpClient http,
        string keyId,
        string secret,
        string action,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken token)
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["Action"] = action,
            ["Format"] = "JSON",
            ["Version"] = "2015-01-09",
            ["AccessKeyId"] = keyId,
            ["SignatureMethod"] = "HMAC-SHA1",
            ["SignatureVersion"] = "1.0",
            ["SignatureNonce"] = Guid.NewGuid().ToString("N"),
            ["Timestamp"] = DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        };
        foreach (var (key, value) in parameters)
            all[key] = value;

        var canonical = new StringBuilder();
        foreach (var (key, value) in all)
        {
            if (canonical.Length > 0)
                canonical.Append('&');
            canonical.Append(PercentEncode(key)).Append('=').Append(PercentEncode(value));
        }

        var signature = Sign(secret, canonical.ToString());
        var url = Endpoint + "?Signature=" + PercentEncode(signature) + "&" + canonical;
        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        var reply = await TalosDdnsHttp.SendAsync(http, message, Loc.T(Service), token).ConfigureAwait(false);
        if (!reply.Ok && reply.Body.Length > 0)
        {
            // 阿里云把业务错误放在 400/403 的 JSON 体里(Code/Message),用它把鉴权类从「请求无效」里分出来。
            var reclassified = ClassifyError(reply.Status, reply.Body);
            if (reclassified is not null)
                return reply with { Failure = reclassified };
        }

        return reply;
    }

    internal static TalosDdnsProviderResult? ClassifyError(int status, string body)
    {
        string code;
        string message;
        try
        {
            using var doc = JsonDocument.Parse(body);
            code = TalosDdnsHttp.ReadString(doc.RootElement, "Code");
            message = TalosDdnsHttp.ReadString(doc.RootElement, "Message");
        }
        catch (JsonException)
        {
            return null;
        }

        if (code.Length == 0 && message.Length == 0)
            return null;

        var failure = status >= 500 ? TalosDdnsFailure.Transient : TalosDdnsFailure.Invalid;
        if (IsTransientCode(code))
            failure = TalosDdnsFailure.Transient;
        else if (IsAuthCode(code))
            failure = TalosDdnsFailure.Auth;

        var detail = code.Length > 0 && message.Length > 0
            ? code + "：" + message
            : (code.Length > 0 ? code : message);
        return TalosDdnsProviderResult.Fail(failure, Loc.T($"阿里云 DNS 返回错误：{detail}"));
    }

    internal static bool IsTransientCode(string code) =>
        code.Contains("Throttling", StringComparison.OrdinalIgnoreCase)
        || code.Contains("ServiceUnavailable", StringComparison.OrdinalIgnoreCase)
        || code.Contains("InternalError", StringComparison.OrdinalIgnoreCase);

    internal static bool IsAuthCode(string code) =>
        code.Contains("Forbidden", StringComparison.OrdinalIgnoreCase)
        || code.Contains("AccessKey", StringComparison.OrdinalIgnoreCase)
        || code.Contains("Signature", StringComparison.OrdinalIgnoreCase)
        || code.Contains("Auth", StringComparison.OrdinalIgnoreCase)
        || code.Contains("NoPermission", StringComparison.OrdinalIgnoreCase);

    /// <summary>在 DescribeSubDomainRecords 的结果里按 RR + DomainName 精确匹配 A 记录(接口是模糊匹配)。</summary>
    internal static bool TryFindRecord(
        string body,
        string hostname,
        out string recordId,
        out string rr,
        out string value,
        out string error)
    {
        recordId = "";
        rr = "";
        value = "";
        error = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = Loc.T("阿里云 DNS 返回了无法解析的响应");
                return false;
            }

            if (root.TryGetProperty("DomainRecords", out var container)
                && container.ValueKind == JsonValueKind.Object
                && container.TryGetProperty("Record", out var records)
                && records.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in records.EnumerateArray())
                {
                    if (!string.Equals(TalosDdnsHttp.ReadString(item, "Type"), "A", StringComparison.OrdinalIgnoreCase))
                        continue;
                    var domainName = TalosDdnsHttp.ReadString(item, "DomainName").TrimEnd('.').ToLowerInvariant();
                    var host = TalosDdnsHttp.ReadString(item, "RR").TrimEnd('.').ToLowerInvariant();
                    var full = host.Length == 0 || host == "@" ? domainName : host + "." + domainName;
                    if (!string.Equals(full, hostname, StringComparison.Ordinal))
                        continue;

                    recordId = TalosDdnsHttp.ReadString(item, "RecordId");
                    rr = TalosDdnsHttp.ReadString(item, "RR");
                    value = TalosDdnsHttp.ReadString(item, "Value");
                    if (recordId.Length > 0)
                        break;
                }
            }

            return true;
        }
        catch (JsonException)
        {
            error = Loc.T("阿里云 DNS 返回了无法解析的响应");
            return false;
        }
    }
}

/// <summary>
/// 腾讯云 DNSPod:Token(ID + Token)走 form-urlencoded POST。
/// 先 Domain.List 里最长后缀匹配出主域与子域名,再 Record.List 查记录(空列表时状态码为 10),
/// 有则 Record.Modify、无则 Record.Create。
/// </summary>
internal sealed class DnspodDdnsProvider : IDdnsProvider
{
    private const string Service = "腾讯云 DNSPod";

    public string Id => TalosDdnsProviders.DnspodId;
    public string DisplayName => "腾讯云 DNSPod";
    public bool AutoUpdate => true;

    public IReadOnlyList<TalosDdnsField> Fields { get; } = new[]
    {
        new TalosDdnsField("tokenId", "Token ID"),
        new TalosDdnsField("token", "Token", Secret: true),
    };

    public async Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token)
    {
        var tokenId = request.Credential("tokenId").Trim();
        var secret = request.Credential("token").Trim();
        if (tokenId.Length == 0 || secret.Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("缺少 DNSPod Token"));

        var hostname = request.Hostname;

        var domains = await RequestAsync(request.Http, tokenId, secret, "Domain.List", new Dictionary<string, string>(), token).ConfigureAwait(false);
        if (!domains.Ok)
            return domains.Failure!;
        if (StatusError(domains.Body) is { } domainStatus)
            return domainStatus;
        if (!TryMatchDomain(domains.Body, hostname, out var domain, out var sub))
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T($"DNSPod 账号下未找到域名 {hostname}"));

        var records = await RequestAsync(request.Http, tokenId, secret, "Record.List", new Dictionary<string, string>
        {
            ["domain"] = domain,
            ["sub_domain"] = sub,
            ["record_type"] = "A",
        }, token).ConfigureAwait(false);
        if (!records.Ok)
            return records.Failure!;

        var recordId = "";
        var recordValue = "";
        var noRecords = false;
        if (TryReadStatus(records.Body, out var code, out var message))
        {
            if (code == "10")
                noRecords = true;
            else if (code != "1")
                return ClassifyStatus(code, message);
            else
                TryFindRecord(records.Body, sub, out recordId, out recordValue);
        }
        else
        {
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("腾讯云 DNSPod 返回了无法解析的响应"));
        }

        if (noRecords || recordId.Length == 0)
        {
            return await WriteAsync(request, tokenId, secret, "Record.Create", new Dictionary<string, string>
            {
                ["domain"] = domain,
                ["sub_domain"] = sub,
                ["record_type"] = "A",
                ["record_line_id"] = "0",
                ["value"] = request.Ip,
            }, token).ConfigureAwait(false);
        }

        if (recordValue == request.Ip)
            return TalosDdnsProviderResult.Success;

        return await WriteAsync(request, tokenId, secret, "Record.Modify", new Dictionary<string, string>
        {
            ["domain"] = domain,
            ["record_id"] = recordId,
            ["sub_domain"] = sub,
            ["record_type"] = "A",
            ["record_line_id"] = "0",
            ["value"] = request.Ip,
        }, token).ConfigureAwait(false);
    }

    private static async Task<TalosDdnsProviderResult> WriteAsync(
        TalosDdnsUpdateRequest request,
        string tokenId,
        string secret,
        string action,
        Dictionary<string, string> parameters,
        CancellationToken token)
    {
        var reply = await RequestAsync(request.Http, tokenId, secret, action, parameters, token).ConfigureAwait(false);
        if (!reply.Ok)
            return reply.Failure!;
        return StatusError(reply.Body) ?? TalosDdnsProviderResult.Success;
    }

    private static async Task<TalosHttpReply> RequestAsync(
        HttpClient http,
        string tokenId,
        string secret,
        string action,
        IReadOnlyDictionary<string, string> parameters,
        CancellationToken token)
    {
        var form = new List<KeyValuePair<string, string>>
        {
            new("login_token", tokenId + "," + secret),
            new("format", "json"),
            new("lang", "cn"),
            new("error_on_empty", "no"),
        };
        foreach (var (key, value) in parameters)
            form.Add(new(key, value));

        using var message = new HttpRequestMessage(HttpMethod.Post, "https://dnsapi.cn/" + action)
        {
            Content = new FormUrlEncodedContent(form),
        };
        var reply = await TalosDdnsHttp.SendAsync(http, message, Loc.T(Service), token).ConfigureAwait(false);
        if (!reply.Ok && reply.Body.Length > 0 && TryReadStatus(reply.Body, out var code, out var statusText))
        {
            // DNSPod 的鉴权/限流错误带 JSON status,比单看 HTTP 状态码准。
            return reply with { Failure = ClassifyStatus(code, statusText) };
        }

        return reply;
    }

    internal static bool TryReadStatus(string body, out string code, out string message)
    {
        code = "";
        message = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.Object)
                return false;
            code = TalosDdnsHttp.ReadString(status, "code");
            message = TalosDdnsHttp.ReadString(status, "message");
            return code.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static TalosDdnsProviderResult ClassifyStatus(string code, string message)
    {
        var failure = code switch
        {
            "-1" => TalosDdnsFailure.Auth,
            "-4" => TalosDdnsFailure.Transient,
            _ => TalosDdnsFailure.Invalid,
        };
        var detail = message.Length > 0 ? message : code;
        return TalosDdnsProviderResult.Fail(failure, Loc.T($"腾讯云 DNSPod 返回错误：{detail}"));
    }

    private static TalosDdnsProviderResult? StatusError(string body)
    {
        if (!TryReadStatus(body, out var code, out var message))
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("腾讯云 DNSPod 返回了无法解析的响应"));
        return code == "1" ? null : ClassifyStatus(code, message);
    }

    /// <summary>在 Domain.List 的结果里按最长后缀匹配出主域与主机记录;域名等于主域时主机记录为 "@"。</summary>
    internal static bool TryMatchDomain(string body, string hostname, out string domain, out string sub)
    {
        domain = "";
        sub = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("domains", out var domains)
                || domains.ValueKind != JsonValueKind.Array)
                return false;

            foreach (var item in domains.EnumerateArray())
            {
                var name = TalosDdnsHttp.ReadString(item, "name").TrimEnd('.').ToLowerInvariant();
                if (name.Length == 0)
                    continue;

                string candidate;
                if (string.Equals(hostname, name, StringComparison.Ordinal))
                    candidate = "@";
                else if (hostname.Length > name.Length + 1 && hostname.EndsWith("." + name, StringComparison.Ordinal))
                    candidate = hostname[..^(name.Length + 1)];
                else
                    continue;

                if (name.Length > domain.Length)
                {
                    domain = name;
                    sub = candidate;
                }
            }

            return domain.Length > 0 && sub.Length > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    internal static bool TryFindRecord(string body, string sub, out string recordId, out string value)
    {
        recordId = "";
        value = "";
        try
        {
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("records", out var records)
                || records.ValueKind != JsonValueKind.Array)
                return false;

            var fallbackId = "";
            var fallbackValue = "";
            foreach (var item in records.EnumerateArray())
            {
                if (!string.Equals(TalosDdnsHttp.ReadString(item, "type"), "A", StringComparison.OrdinalIgnoreCase))
                    continue;
                var id = TalosDdnsHttp.ReadString(item, "id");
                if (id.Length == 0)
                    continue;
                var name = TalosDdnsHttp.ReadString(item, "name");
                var itemValue = TalosDdnsHttp.ReadString(item, "value");
                if (string.Equals(name, sub, StringComparison.OrdinalIgnoreCase))
                {
                    recordId = id;
                    value = itemValue;
                    return true;
                }

                if (fallbackId.Length == 0)
                {
                    fallbackId = id;
                    fallbackValue = itemValue;
                }
            }

            if (fallbackId.Length > 0)
            {
                recordId = fallbackId;
                value = fallbackValue;
                return true;
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

/// <summary>
/// 自定义 URL:GET 模板支持 {ip}、{domain}、{host}、{token} 占位符,覆盖自建 DDNS。
/// 期望响应非空时要求响应体包含该关键字(忽略大小写)。
/// </summary>
internal sealed class CustomUrlDdnsProvider : IDdnsProvider
{
    public string Id => TalosDdnsProviders.CustomId;
    public string DisplayName => "自定义 URL";
    public bool AutoUpdate => true;

    public IReadOnlyList<TalosDdnsField> Fields { get; } = new[]
    {
        new TalosDdnsField("url", "更新 URL", Placeholder: "https://example.com/ddns?ip={ip}&host={host}&token={token}"),
        new TalosDdnsField("token", "Token", Secret: true),
        new TalosDdnsField("expect", "期望响应"),
    };

    public async Task<TalosDdnsProviderResult> UpdateAsync(TalosDdnsUpdateRequest request, CancellationToken token)
    {
        var template = request.Credential("url");
        if (template.Trim().Length == 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("缺少更新 URL"));

        var url = BuildUrl(template, request.Hostname, request.Ip, request.Credential("token"));
        if (url is null)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T("更新 URL 需要是 http 或 https 地址"));

        using var message = new HttpRequestMessage(HttpMethod.Get, url);
        var reply = await TalosDdnsHttp.SendAsync(request.Http, message, Loc.T("自定义 URL"), token).ConfigureAwait(false);
        if (!reply.Ok)
            return reply.Failure!;

        var expect = request.Credential("expect").Trim();
        if (expect.Length > 0 && reply.Body.IndexOf(expect, StringComparison.OrdinalIgnoreCase) < 0)
            return TalosDdnsProviderResult.Fail(TalosDdnsFailure.Invalid, Loc.T($"响应未包含期望内容：{expect}"));

        return TalosDdnsProviderResult.Success;
    }

    /// <summary>
    /// 展开模板占位符并校验是 http/https 绝对地址:{ip}=公网 IP、{host}=完整域名、
    /// {domain}=去掉最左一段的主域、{token}=凭据;替换值做 URL 转义。
    /// </summary>
    internal static string? BuildUrl(string template, string hostname, string ip, string token)
    {
        var text = (template ?? "").Trim();
        if (text.Length == 0)
            return null;

        var dot = hostname.IndexOf('.');
        var domain = dot > 0 ? hostname[(dot + 1)..] : hostname;
        var url = text
            .Replace("{ip}", Uri.EscapeDataString(ip), StringComparison.Ordinal)
            .Replace("{host}", Uri.EscapeDataString(hostname), StringComparison.Ordinal)
            .Replace("{domain}", Uri.EscapeDataString(domain), StringComparison.Ordinal)
            .Replace("{token}", Uri.EscapeDataString(token.Trim()), StringComparison.Ordinal);

        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            return null;
        return url;
    }
}
