using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using TalosDesk.Platform;
using TalosDesk.TalosLink;
using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// TalosLink DDNS 的单元测试:域名/端口规范化、加密存储、公网 IP 检测(含 CGNAT)、
/// 六个服务商的请求与响应解析(假 HttpMessageHandler,不发真实请求)、更新状态机,
/// 以及共享卡片/弹窗的界面断言。
/// </summary>
public class TalosDdnsTests
{
    // ---------- 配置规范化 ----------

    [Theory]
    [InlineData("home.example.com", "home.example.com")]
    [InlineData("  Home.Example.COM.  ", "home.example.com")]
    [InlineData("home.duckdns.org", "home.duckdns.org")]
    [InlineData("a-b.c-d.org", "a-b.c-d.org")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData("localhost", "")]
    [InlineData("http://home.example.com", "")]
    [InlineData("https://home.example.com", "")]
    [InlineData("home.example.com/path", "")]
    [InlineData("home.example.com:36971", "")]
    [InlineData("home.example.com?x=1", "")]
    [InlineData("home.example.com#frag", "")]
    [InlineData("user@home.example.com", "")]
    [InlineData("home example.com", "")]
    [InlineData("-bad.example.com", "")]
    [InlineData("bad-.example.com", "")]
    [InlineData("home..example.com", "")]
    [InlineData(".home.example.com", "")]
    [InlineData("192.168.1.5", "")]
    [InlineData("home.123", "")]
    public void HostnameNormalization(string input, string expected) =>
        Assert.Equal(expected, TalosDdnsConfig.NormalizeHostname(input));

    [Theory]
    [InlineData("36971", true, 36971)]
    [InlineData(" 1 ", true, 1)]
    [InlineData("65535", true, 65535)]
    [InlineData("0", false, 0)]
    [InlineData("65536", false, 0)]
    [InlineData("-1", false, 0)]
    [InlineData("+80", false, 0)]
    [InlineData("80.5", false, 0)]
    [InlineData("abc", false, 0)]
    [InlineData("", false, 0)]
    [InlineData(null, false, 0)]
    public void PortValidation(string? input, bool ok, int expected)
    {
        Assert.Equal(ok, TalosDdnsConfig.TryParsePort(input, out var port));
        if (ok)
            Assert.Equal(expected, port);
    }

    // ---------- 加密存储 ----------

    [Fact]
    public void StoreRoundTripsEncryptedAndSanitized()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-ddns-" + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, TalosDdnsStore.FileName);
        var protector = new FakeProtector();
        var at = new DateTimeOffset(2026, 12, 28, 10, 20, 30, TimeSpan.FromHours(8));
        var config = new TalosDdnsConfig
        {
            Enabled = true,
            ProviderId = TalosDdnsProviders.CloudflareId,
            Hostname = " Home.Example.COM. ",
            ExternalPort = 40000,
            Credentials = new Dictionary<string, string>
            {
                ["token"] = " cf-secret-token ",
                ["zoneId"] = "zone-identifier-9",
                ["empty"] = "  ",
            },
            LastPublicIp = "203.0.113.7",
            LastUpdatedAt = at,
        };

        try
        {
            TalosDdnsStore.SaveTo(path, config, protector);

            // 落盘内容被整体加密:域名、令牌、公网 IP 都不以明文出现,也不残留临时文件。
            var raw = File.ReadAllText(path);
            Assert.DoesNotContain("cf-secret-token", raw);
            Assert.DoesNotContain("zone-identifier-9", raw);
            Assert.DoesNotContain("home.example.com", raw, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("203.0.113.7", raw);
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));

            var loaded = TalosDdnsStore.LoadFrom(path, protector);
            Assert.True(loaded.Enabled);
            Assert.Equal(TalosDdnsProviders.CloudflareId, loaded.ProviderId);
            Assert.Equal("home.example.com", loaded.Hostname);
            Assert.Equal(40000, loaded.ExternalPort);
            Assert.Equal("cf-secret-token", loaded.GetCredential("token"));
            Assert.Equal("zone-identifier-9", loaded.GetCredential("zoneId"));
            Assert.False(loaded.Credentials.ContainsKey("empty"));
            Assert.Equal("203.0.113.7", loaded.LastPublicIp);
            Assert.Equal(at, loaded.LastUpdatedAt);
            Assert.True(loaded.Configured);

            // 覆盖写入走原子替换,旧临时文件不残留,内容整体更新。
            TalosDdnsStore.SaveTo(path, loaded with { Enabled = false, Hostname = "other.example.org" }, protector);
            var second = TalosDdnsStore.LoadFrom(path, protector);
            Assert.False(second.Enabled);
            Assert.Equal("other.example.org", second.Hostname);
            Assert.Equal("cf-secret-token", second.GetCredential("token"));
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            if (Directory.Exists(dir))
                Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void StoreFallsBackToDefaultOnMissingOrCorruptFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "talosdesk-ddns-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, TalosDdnsStore.FileName);
        var protector = new FakeProtector();
        try
        {
            var missing = TalosDdnsStore.LoadFrom(path, protector);
            Assert.False(missing.Configured);
            Assert.False(missing.Enabled);
            Assert.Equal(TalosDdnsProviders.ManualId, missing.ProviderId);
            Assert.Equal(TalosDdnsConfig.DefaultExternalPort, missing.ExternalPort);

            File.WriteAllText(path, "not-a-valid-cipher");
            var corrupt = TalosDdnsStore.LoadFrom(path, protector);
            Assert.False(corrupt.Configured);
            Assert.Equal(TalosDdnsConfig.DefaultExternalPort, corrupt.ExternalPort);
            Assert.Empty(corrupt.Credentials);
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void SanitizeRepairsUnknownProviderPortAndIp()
    {
        var dirty = new TalosDdnsConfig
        {
            ProviderId = "unknown-provider",
            Hostname = "BAD//host",
            ExternalPort = 70000,
            Credentials = new Dictionary<string, string> { [" token "] = " v ", [""] = "x" },
            LastPublicIp = " 8.8.8.8 ",
        };

        var clean = TalosDdnsStore.Sanitize(dirty);
        Assert.Equal(TalosDdnsProviders.ManualId, clean.ProviderId);
        Assert.Equal("", clean.Hostname);
        Assert.False(clean.Configured);
        Assert.Equal(TalosDdnsConfig.DefaultExternalPort, clean.ExternalPort);
        Assert.Equal("v", clean.GetCredential("token"));
        Assert.Single(clean.Credentials);
        Assert.Equal("8.8.8.8", clean.LastPublicIp);

        Assert.Equal("", TalosDdnsStore.Sanitize(dirty with { LastPublicIp = "2001:db8::1" }).LastPublicIp);
        Assert.Equal("", TalosDdnsStore.Sanitize(dirty with { LastPublicIp = "8.8.8" }).LastPublicIp);
        Assert.Equal(TalosDdnsConfig.DefaultExternalPort, TalosDdnsStore.Sanitize(dirty with { ExternalPort = 0 }).ExternalPort);
        Assert.Equal(TalosDdnsProviders.ManualId, TalosDdnsProviders.Get("unknown").Id);
    }

    // ---------- 公网 IP 检测 ----------

    [Fact]
    public async Task IpDetectorFallsBackAcrossEndpoints()
    {
        var fake = new FakeHttp(req => req.Url.Contains("first.test")
            ? TextResponse("service down", HttpStatusCode.ServiceUnavailable)
            : TextResponse(" 203.0.113.7 \n"));
        using var http = new HttpClient(fake);
        var detector = new TalosDdnsIpDetector(http, [new Uri("https://first.test/ip"), new Uri("https://second.test/ip")], TimeSpan.FromSeconds(2));

        var result = await detector.DetectAsync();

        Assert.True(result.Ok);
        Assert.Equal(TalosDdnsIpKind.Public, result.Kind);
        Assert.Equal("203.0.113.7", result.Ip);
        Assert.Equal("", result.Message);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Contains("first.test", fake.Requests[0].Url);
        Assert.Contains("second.test", fake.Requests[1].Url);
    }

    [Fact]
    public async Task IpDetectorTimesOutSlowEndpointAndUsesNext()
    {
        var fake = new FakeHttp(async (req, token) =>
        {
            if (req.Url.Contains("slow.test"))
                await Task.Delay(Timeout.Infinite, token);
            return TextResponse("198.51.100.9");
        });
        using var http = new HttpClient(fake);
        var detector = new TalosDdnsIpDetector(http, [new Uri("https://slow.test"), new Uri("https://fast.test")], TimeSpan.FromMilliseconds(80));

        var result = await detector.DetectAsync();

        Assert.True(result.Ok);
        Assert.Equal("198.51.100.9", result.Ip);
        Assert.Equal(2, fake.Requests.Count);
    }

    [Fact]
    public async Task IpDetectorFlagsCarrierGradeNatAndPrivateAddresses()
    {
        var nat = await DetectOnce("100.64.10.20");
        Assert.Equal(TalosDdnsIpKind.CarrierNat, nat.Kind);
        Assert.False(nat.Ok);
        Assert.Equal("100.64.10.20", nat.Ip);
        Assert.Contains("NAT", nat.Message);

        var priv = await DetectOnce("192.168.1.50");
        Assert.Equal(TalosDdnsIpKind.Failed, priv.Kind);
        Assert.Equal("", priv.Ip);
        Assert.Contains("192.168.1.50", priv.Message);
    }

    [Theory]
    [InlineData("1.2.3")]
    [InlineData("1.2.3.4:80")]
    [InlineData("2001:db8::1")]
    [InlineData("abc")]
    [InlineData("")]
    public async Task IpDetectorRejectsNonStrictIpv4(string text)
    {
        var result = await DetectOnce(text);
        Assert.Equal(TalosDdnsIpKind.Failed, result.Kind);
        Assert.Equal("", result.Ip);
        Assert.False(string.IsNullOrEmpty(result.Message));
    }

    [Fact]
    public async Task IpDetectorReportWithoutEndpointsFails()
    {
        using var http = new HttpClient(new FakeHttp(_ => TextResponse("8.8.8.8")));
        var detector = new TalosDdnsIpDetector(http, [new Uri("https://only.test")], TimeSpan.FromSeconds(2));
        var result = await detector.DetectAsync();
        Assert.True(result.Ok);
        Assert.Equal("8.8.8.8", result.Ip);
        Assert.True(TalosDdnsIpDetector.ParseIpv4(" 8.8.8.8 ") is not null);
        Assert.Null(TalosDdnsIpDetector.ParseIpv4("1.2.3"));
        Assert.Null(TalosDdnsIpDetector.ParseIpv4("2001:db8::1"));
    }

    [Theory]
    [InlineData("100.64.0.0", true)]
    [InlineData("100.127.255.255", true)]
    [InlineData("100.63.255.255", false)]
    [InlineData("100.128.0.0", false)]
    [InlineData("203.0.113.1", false)]
    [InlineData("192.168.1.1", false)]
    public void CarrierGradeNatRange(string ip, bool expected) =>
        Assert.Equal(expected, TalosDdnsIpDetector.IsCarrierGradeNat(IPAddress.Parse(ip)));

    [Theory]
    [InlineData("8.8.8.8", true)]
    [InlineData("203.0.113.7", true)]
    [InlineData("172.32.0.1", true)]
    [InlineData("10.0.0.1", false)]
    [InlineData("100.64.0.1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("169.254.1.1", false)]
    [InlineData("172.16.0.1", false)]
    [InlineData("172.31.255.255", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("224.0.0.1", false)]
    [InlineData("255.255.255.255", false)]
    [InlineData("0.0.0.0", false)]
    public void PublicUnicastClassification(string ip, bool expected) =>
        Assert.Equal(expected, TalosDdnsIpDetector.IsPublicUnicast(IPAddress.Parse(ip)));

    // ---------- 服务商目录与 HTTP 归类 ----------

    [Fact]
    public void ProviderCatalogHasAllSixAndFindsCaseInsensitive()
    {
        Assert.Equal(6, TalosDdnsProviders.All.Count);
        Assert.Equal(
            new[] { "manual", "duckdns", "cloudflare", "aliyun", "dnspod", "custom" },
            TalosDdnsProviders.All.Select(p => p.Id).ToArray());
        Assert.Equal(TalosDdnsProviders.CloudflareId, TalosDdnsProviders.Find(" CloudFlare ")!.Id);
        Assert.Null(TalosDdnsProviders.Find("nope"));
        Assert.Null(TalosDdnsProviders.Find(""));
        Assert.Equal(TalosDdnsProviders.ManualId, TalosDdnsProviders.Get("nope").Id);
        Assert.False(TalosDdnsProviders.Get(TalosDdnsProviders.ManualId).AutoUpdate);
        Assert.True(TalosDdnsProviders.Get(TalosDdnsProviders.DuckDnsId).AutoUpdate);
        Assert.True(TalosDdnsProviders.Get(TalosDdnsProviders.DuckDnsId).Fields.Single().Secret);
        Assert.Empty(TalosDdnsProviders.Get(TalosDdnsProviders.ManualId).Fields);
    }

    [Fact]
    public void HttpClassificationMapsStatusCodes()
    {
        Assert.Equal(TalosDdnsFailure.Auth, TalosDdnsHttp.Classify("Svc", 401, "").Failure);
        Assert.Equal(TalosDdnsFailure.Auth, TalosDdnsHttp.Classify("Svc", 403, "").Failure);
        Assert.Equal(TalosDdnsFailure.Transient, TalosDdnsHttp.Classify("Svc", 429, "").Failure);
        Assert.Equal(TalosDdnsFailure.Transient, TalosDdnsHttp.Classify("Svc", 502, "").Failure);
        var invalid = TalosDdnsHttp.Classify("Svc", 400, "bad request body");
        Assert.Equal(TalosDdnsFailure.Invalid, invalid.Failure);
        Assert.Contains("bad request body", invalid.Message);
        Assert.Equal(121, TalosDdnsHttp.Snippet(new string('x', 200)).Length);
        Assert.Equal("", TalosDdnsHttp.Snippet(null));
    }

    // ---------- DuckDNS ----------

    [Fact]
    public async Task DuckDnsBuildsUpdateAndDetectsRejection()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.DuckDnsId);
        var fake = new FakeHttp(_ => TextResponse("OK"));
        var ok = await RunProvider(provider, fake, "home.duckdns.org", "203.0.113.7", new() { ["token"] = "tok-1" });
        Assert.True(ok.Ok);
        var request = Assert.Single(fake.Requests);
        Assert.Equal("GET", request.Method);
        Assert.Contains("duckdns.org/update", request.Url);
        Assert.Contains("domains=home", request.Url);
        Assert.Contains("token=tok-1", request.Url);
        Assert.Contains("ip=203.0.113.7", request.Url);
        Assert.DoesNotContain("duckdns.org", request.Url.Replace("www.duckdns.org", ""));

        var rejected = await RunProvider(provider, new FakeHttp(_ => TextResponse("KO")), "home.duckdns.org", "203.0.113.7", new() { ["token"] = "tok-1" });
        Assert.False(rejected.Ok);
        Assert.Equal(TalosDdnsFailure.Invalid, rejected.Failure);

        var noToken = new FakeHttp(_ => TextResponse("OK"));
        var missing = await RunProvider(provider, noToken, "home.duckdns.org", "203.0.113.7", new());
        Assert.False(missing.Ok);
        Assert.Equal(TalosDdnsFailure.Invalid, missing.Failure);
        Assert.Contains("Token", missing.Message);
        Assert.Empty(noToken.Requests);
    }

    // ---------- Cloudflare ----------

    [Fact]
    public async Task CloudflareUpdatesExistingRecordDnsOnly()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.CloudflareId);
        const string list = """{"success":true,"result":[{"id":"other","type":"CNAME","name":"home.example.com"},{"id":"rec-1","type":"A","name":"home.example.com."}]}""";
        var fake = new FakeHttp(req => req.Method == "GET"
            ? JsonResponse(list)
            : JsonResponse("""{"success":true,"result":{"id":"rec-1"}}"""));

        var result = await RunProvider(provider, fake, "home.example.com", "203.0.113.7",
            new() { ["token"] = "cf-token", ["zoneId"] = "zone-1" });

        Assert.True(result.Ok);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Equal("GET", fake.Requests[0].Method);
        Assert.Contains("/zones/zone-1/dns_records?", fake.Requests[0].Url);
        Assert.Contains("type=A", fake.Requests[0].Url);
        Assert.Contains("name=home.example.com", fake.Requests[0].Url);
        Assert.Equal("Bearer cf-token", fake.Requests[0].Auth);
        Assert.Equal("PUT", fake.Requests[1].Method);
        Assert.Contains("/zones/zone-1/dns_records/rec-1", fake.Requests[1].Url);
        Assert.Equal("Bearer cf-token", fake.Requests[1].Auth);
        using var payload = JsonDocument.Parse(fake.Requests[1].Body);
        Assert.Equal("A", payload.RootElement.GetProperty("type").GetString());
        Assert.Equal("home.example.com", payload.RootElement.GetProperty("name").GetString());
        Assert.Equal("203.0.113.7", payload.RootElement.GetProperty("content").GetString());
        Assert.False(payload.RootElement.GetProperty("proxied").GetBoolean());
        Assert.Equal(60, payload.RootElement.GetProperty("ttl").GetInt32());
    }

    [Fact]
    public async Task CloudflareCreatesRecordWhenMissingAndSurfacesErrors()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.CloudflareId);
        var creds = new Dictionary<string, string> { ["token"] = "cf-token", ["zoneId"] = "zone-1" };

        var created = new FakeHttp(req => req.Method == "GET"
            ? JsonResponse("""{"success":true,"result":[]}""")
            : JsonResponse("""{"success":true,"result":{"id":"new"}}"""));
        var ok = await RunProvider(provider, created, "home.example.com", "203.0.113.7", creds);
        Assert.True(ok.Ok);
        Assert.Equal("POST", created.Requests[1].Method);
        Assert.EndsWith("/zones/zone-1/dns_records", created.Requests[1].Url);

        var error = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"success":false,"errors":[{"message":"Invalid zone"}]}""")),
            "home.example.com", "203.0.113.7", creds);
        Assert.False(error.Ok);
        Assert.Equal(TalosDdnsFailure.Invalid, error.Failure);
        Assert.Contains("Invalid zone", error.Message);

        var unauthorized = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"success":false,"errors":[]}""", HttpStatusCode.Forbidden)),
            "home.example.com", "203.0.113.7", creds);
        Assert.False(unauthorized.Ok);
        Assert.Equal(TalosDdnsFailure.Auth, unauthorized.Failure);

        var missing = await RunProvider(provider, new FakeHttp(_ => JsonResponse("{}")), "home.example.com", "203.0.113.7", new() { ["token"] = "cf-token" });
        Assert.False(missing.Ok);
        Assert.Equal(TalosDdnsFailure.Invalid, missing.Failure);
        Assert.Contains("Zone ID", missing.Message);
    }

    [Fact]
    public void CloudflareRecordListRequiresExactTypeAndName()
    {
        const string body = """{"success":true,"result":[{"id":"a","type":"AAAA","name":"home.example.com"},{"id":"b","type":"A","name":"other.example.com"},{"id":"c","type":"A","name":"Home.Example.com"}]}""";
        Assert.True(CloudflareDdnsProvider.TryParseRecordList(body, "home.example.com", out var id, out var error));
        Assert.Equal("c", id);
        Assert.Equal("", error);

        Assert.False(CloudflareDdnsProvider.TryParseRecordList("not json", "home.example.com", out _, out var parseError));
        Assert.NotEmpty(parseError);
        Assert.False(CloudflareDdnsProvider.TryCheckWrite("""{"success":false,"errors":[{"message":"boom"}]}""", out var writeError));
        Assert.Contains("boom", writeError);
    }

    // ---------- 阿里云 DNS ----------

    [Fact]
    public void AliyunPercentEncodeAndSignature()
    {
        Assert.Equal("a%20b~c", AliyunDdnsProvider.PercentEncode("a b~c"));
        Assert.DoesNotContain("+", AliyunDdnsProvider.PercentEncode("a+b"));
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes("secret&"));
        var expected = Convert.ToBase64String(hmac.ComputeHash(Encoding.UTF8.GetBytes("GET&%2F&" + Uri.EscapeDataString("A=1&B=2"))));
        Assert.Equal(expected, AliyunDdnsProvider.Sign("secret", "A=1&B=2"));
    }

    [Fact]
    public async Task AliyunUpdatesExistingRecord()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.AliyunId);
        var creds = new Dictionary<string, string> { ["accessKeyId"] = "ak-id", ["accessKeySecret"] = "ak-secret" };
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("Action=DescribeSubDomainRecords"))
                return JsonResponse(AliyunRecords("""{"RecordId":"r-9","RR":"home","Type":"A","DomainName":"example.com","Value":"198.51.100.1"}"""));
            return JsonResponse("""{"RecordId":"r-9"}""");
        });

        var result = await RunProvider(provider, fake, "home.example.com", "203.0.113.7", creds);

        Assert.True(result.Ok);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Contains("Action=DescribeSubDomainRecords", fake.Requests[0].Url);
        Assert.Contains("SubDomain=home.example.com", fake.Requests[0].Url);
        Assert.Contains("Signature=", fake.Requests[0].Url);
        Assert.Contains("AccessKeyId=ak-id", fake.Requests[0].Url);
        Assert.Contains("SignatureMethod=HMAC-SHA1", fake.Requests[0].Url);
        Assert.Contains("Action=UpdateDomainRecord", fake.Requests[1].Url);
        Assert.Contains("RecordId=r-9", fake.Requests[1].Url);
        Assert.Contains("Value=203.0.113.7", fake.Requests[1].Url);
        Assert.Contains("RR=home", fake.Requests[1].Url);
        Assert.Contains("Type=A", fake.Requests[1].Url);
    }

    [Fact]
    public async Task AliyunSkipsWriteWhenValueMatchesAndCreatesWhenMissing()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.AliyunId);
        var creds = new Dictionary<string, string> { ["accessKeyId"] = "ak-id", ["accessKeySecret"] = "ak-secret" };

        var same = new FakeHttp(_ => JsonResponse(AliyunRecords("""{"RecordId":"r-9","RR":"home","Type":"A","DomainName":"example.com","Value":"203.0.113.7"}""")));
        var unchanged = await RunProvider(provider, same, "home.example.com", "203.0.113.7", creds);
        Assert.True(unchanged.Ok);
        Assert.Single(same.Requests);

        var create = new FakeHttp(req =>
        {
            if (req.Url.Contains("Action=DescribeSubDomainRecords")) return JsonResponse("""{"DomainRecords":{"Record":[]}}""");
            if (req.Url.Contains("Action=GetMainDomainName")) return JsonResponse("""{"DomainName":"example.com","RR":"home"}""");
            return JsonResponse("""{"RecordId":"r-new"}""");
        });
        var added = await RunProvider(provider, create, "home.example.com", "203.0.113.7", creds);
        Assert.True(added.Ok);
        Assert.Equal(3, create.Requests.Count);
        Assert.Contains("Action=AddDomainRecord", create.Requests[2].Url);
        Assert.Contains("DomainName=example.com", create.Requests[2].Url);
        Assert.Contains("RR=home", create.Requests[2].Url);
        Assert.Contains("Value=203.0.113.7", create.Requests[2].Url);
    }

    [Fact]
    public async Task AliyunClassifiesBusinessErrors()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.AliyunId);
        var creds = new Dictionary<string, string> { ["accessKeyId"] = "ak-id", ["accessKeySecret"] = "ak-secret" };

        var auth = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"Code":"InvalidAccessKeyId.NotFound","Message":"bad key"}""", HttpStatusCode.Forbidden)),
            "home.example.com", "203.0.113.7", creds);
        Assert.False(auth.Ok);
        Assert.Equal(TalosDdnsFailure.Auth, auth.Failure);
        Assert.Contains("InvalidAccessKeyId.NotFound", auth.Message);

        var throttled = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"Code":"Throttling.User","Message":"slow down"}""", HttpStatusCode.BadRequest)),
            "home.example.com", "203.0.113.7", creds);
        Assert.Equal(TalosDdnsFailure.Transient, throttled.Failure);

        var invalid = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"Code":"DomainRecordDuplicate","Message":"dup"}""", HttpStatusCode.BadRequest)),
            "home.example.com", "203.0.113.7", creds);
        Assert.Equal(TalosDdnsFailure.Invalid, invalid.Failure);

        var missing = await RunProvider(provider, new FakeHttp(_ => JsonResponse("{}")), "home.example.com", "203.0.113.7", new());
        Assert.Equal(TalosDdnsFailure.Invalid, missing.Failure);
        Assert.Contains("AccessKey", missing.Message);
    }

    [Fact]
    public void AliyunRecordMatchRequiresExactHost()
    {
        var body = AliyunRecords("""
            {"RecordId":"fuzzy","RR":"home2","Type":"A","DomainName":"example.com","Value":"1.1.1.1"},
            {"RecordId":"aaaa","RR":"home","Type":"AAAA","DomainName":"example.com","Value":"::1"},
            {"RecordId":"target","RR":"home","Type":"A","DomainName":"Example.com.","Value":"2.2.2.2"}
            """);
        Assert.True(AliyunDdnsProvider.TryFindRecord(body, "home.example.com", out var id, out var rr, out var value, out var error));
        Assert.Equal("target", id);
        Assert.Equal("home", rr);
        Assert.Equal("2.2.2.2", value);
        Assert.Equal("", error);

        Assert.True(AliyunDdnsProvider.TryFindRecord(AliyunRecords(""), "home.example.com", out var none, out _, out _, out _));
        Assert.Equal("", none);
        Assert.False(AliyunDdnsProvider.TryFindRecord("not json", "home.example.com", out _, out _, out _, out var parseError));
        Assert.NotEmpty(parseError);
    }

    // ---------- 腾讯云 DNSPod ----------

    [Fact]
    public void DnspodMatchesLongestDomainSuffix()
    {
        const string body = """{"status":{"code":"1","message":"ok"},"domains":[{"name":"example.com"},{"name":"home.example.com"}]}""";
        Assert.True(DnspodDdnsProvider.TryMatchDomain(body, "home.example.com", out var domain, out var sub));
        Assert.Equal("home.example.com", domain);
        Assert.Equal("@", sub);

        Assert.True(DnspodDdnsProvider.TryMatchDomain(body, "a.b.example.com", out var d2, out var s2));
        Assert.Equal("example.com", d2);
        Assert.Equal("a.b", s2);

        Assert.False(DnspodDdnsProvider.TryMatchDomain(body, "other.org", out _, out _));
    }

    [Fact]
    public async Task DnspodModifiesExistingRecordAndCreatesMissing()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.DnspodId);
        var creds = new Dictionary<string, string> { ["tokenId"] = "tid", ["token"] = "tsecret" };

        var fake = new FakeHttp(req =>
        {
            if (req.Url.EndsWith("/Domain.List")) return JsonResponse("""{"status":{"code":"1","message":"ok"},"domains":[{"name":"example.com"}]}""");
            if (req.Url.EndsWith("/Record.List")) return JsonResponse("""{"status":{"code":"1","message":"ok"},"records":[{"id":"7","name":"home","type":"A","value":"198.51.100.1"}]}""");
            if (req.Url.EndsWith("/Record.Modify")) return JsonResponse("""{"status":{"code":"1","message":"ok"}}""");
            return JsonResponse("""{"status":{"code":"0","message":"unexpected"}}""");
        });
        var modified = await RunProvider(provider, fake, "home.example.com", "203.0.113.7", creds);
        Assert.True(modified.Ok);
        Assert.Equal(3, fake.Requests.Count);
        Assert.Equal("POST", fake.Requests[0].Method);
        Assert.Contains("login_token=tid", fake.Requests[0].Body);
        Assert.Contains("tsecret", fake.Requests[0].Body);
        Assert.Contains("sub_domain=home", fake.Requests[1].Body);
        Assert.Contains("record_type=A", fake.Requests[1].Body);
        Assert.Contains("record_id=7", fake.Requests[2].Body);
        Assert.Contains("value=203.0.113.7", fake.Requests[2].Body);

        var create = new FakeHttp(req =>
        {
            if (req.Url.EndsWith("/Domain.List")) return JsonResponse("""{"status":{"code":"1","message":"ok"},"domains":[{"name":"example.com"}]}""");
            if (req.Url.EndsWith("/Record.List")) return JsonResponse("""{"status":{"code":"10","message":"no records"}}""");
            if (req.Url.EndsWith("/Record.Create")) return JsonResponse("""{"status":{"code":"1","message":"ok"}}""");
            return JsonResponse("""{"status":{"code":"0","message":"unexpected"}}""");
        });
        var created = await RunProvider(provider, create, "home.example.com", "203.0.113.7", creds);
        Assert.True(created.Ok);
        Assert.Equal(3, create.Requests.Count);
        Assert.Contains("record_type=A", create.Requests[2].Body);
        Assert.Contains("sub_domain=home", create.Requests[2].Body);
        Assert.Contains("value=203.0.113.7", create.Requests[2].Body);
    }

    [Fact]
    public async Task DnspodClassifiesAuthAndTransientStatus()
    {
        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.DnspodId);
        var creds = new Dictionary<string, string> { ["tokenId"] = "tid", ["token"] = "tsecret" };

        var auth = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"status":{"code":"-1","message":"bad token"}}""")),
            "home.example.com", "203.0.113.7", creds);
        Assert.False(auth.Ok);
        Assert.Equal(TalosDdnsFailure.Auth, auth.Failure);
        Assert.Contains("bad token", auth.Message);

        var transient = await RunProvider(provider, new FakeHttp(_ => JsonResponse("""{"status":{"code":"-4","message":"rate limit"}}""")),
            "home.example.com", "203.0.113.7", creds);
        Assert.Equal(TalosDdnsFailure.Transient, transient.Failure);

        var missing = await RunProvider(provider, new FakeHttp(_ => JsonResponse("{}")), "home.example.com", "203.0.113.7", new() { ["tokenId"] = "tid" });
        Assert.Equal(TalosDdnsFailure.Invalid, missing.Failure);
        Assert.Contains("Token", missing.Message);
    }

    // ---------- 自定义 URL ----------

    [Fact]
    public async Task CustomUrlExpandsPlaceholdersAndChecksExpectedText()
    {
        Assert.Equal(
            "https://dns.example.net/update?ip=203.0.113.7&host=home.example.com&domain=example.com&token=a%20b",
            CustomUrlDdnsProvider.BuildUrl("https://dns.example.net/update?ip={ip}&host={host}&domain={domain}&token={token}",
                "home.example.com", "203.0.113.7", "a b"));
        Assert.Null(CustomUrlDdnsProvider.BuildUrl("ftp://dns.example.net/{ip}", "home.example.com", "203.0.113.7", ""));
        Assert.Null(CustomUrlDdnsProvider.BuildUrl("   ", "home.example.com", "203.0.113.7", ""));

        var provider = TalosDdnsProviders.Get(TalosDdnsProviders.CustomId);
        var creds = new Dictionary<string, string>
        {
            ["url"] = "https://dns.example.net/update?ip={ip}&host={host}",
            ["token"] = "tok",
            ["expect"] = "good",
        };
        var fake = new FakeHttp(_ => TextResponse("all GOOD here"));
        var ok = await RunProvider(provider, fake, "home.example.com", "203.0.113.7", creds);
        Assert.True(ok.Ok);
        Assert.Contains("ip=203.0.113.7", fake.Requests[0].Url);
        Assert.Contains("host=home.example.com", fake.Requests[0].Url);

        var mismatch = await RunProvider(provider, new FakeHttp(_ => TextResponse("badauth")), "home.example.com", "203.0.113.7", creds);
        Assert.False(mismatch.Ok);
        Assert.Equal(TalosDdnsFailure.Invalid, mismatch.Failure);
        Assert.Contains("good", mismatch.Message);

        var noUrl = await RunProvider(provider, new FakeHttp(_ => TextResponse("ok")), "home.example.com", "203.0.113.7", new() { ["token"] = "tok" });
        Assert.Equal(TalosDdnsFailure.Invalid, noUrl.Failure);
        Assert.False((await RunProvider(provider, new FakeHttp(_ => TextResponse("ok")), "home.example.com", "203.0.113.7", new() { ["url"] = "ftp://x/{ip}" })).Ok);
    }

    // ---------- 更新状态机 ----------

    [Fact]
    public async Task UpdaterSkipsProviderWhenIpUnchangedAndDnsMatches()
    {
        var at = DateTimeOffset.Now.AddMinutes(-5);
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), Array.Empty<TimeSpan>(), Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig("203.0.113.7", at));

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Updated, status.State);
        Assert.Equal("203.0.113.7", status.PublicIp);
        Assert.True(status.DnsMatched);
        Assert.Equal(0, duckCalls);
        Assert.Equal(at, status.UpdatedAt);
        Assert.Equal(at, updater.Config.LastUpdatedAt);
        Assert.Equal("203.0.113.7", updater.Config.LastPublicIp);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task UpdaterSubmitsUpdateWhenIpChangesAndPersistsIt()
    {
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), Array.Empty<TimeSpan>(), Array.Empty<TimeSpan>());
        var before = DateTimeOffset.Now.AddMinutes(-5);
        updater.UpdateConfig(DuckConfig("198.51.100.1", before));

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Updated, status.State);
        Assert.Equal(1, duckCalls);
        Assert.Equal(2, fake.Requests.Count);
        Assert.Contains("domains=home", fake.Requests[1].Url);
        Assert.Contains("ip=203.0.113.7", fake.Requests[1].Url);
        Assert.True(status.DnsMatched);
        Assert.True(status.UpdatedAt > before);
        Assert.Equal("203.0.113.7", updater.Config.LastPublicIp);
        Assert.Equal(status.UpdatedAt, updater.Config.LastUpdatedAt);
    }

    [Fact]
    public async Task UpdaterResubmitsWhenIpUnchangedButDnsStale()
    {
        var duckCalls = 0;
        var resolveCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        Func<string, CancellationToken, Task<IPAddress[]>> resolve = (_, _) =>
        {
            var call = Interlocked.Increment(ref resolveCalls);
            return Task.FromResult(call == 1
                ? new[] { IPAddress.Parse("198.51.100.99") }
                : new[] { IPAddress.Parse("203.0.113.7") });
        };
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            resolve, Array.Empty<TimeSpan>(), Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig("203.0.113.7", DateTimeOffset.Now.AddMinutes(-5)));

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Updated, status.State);
        Assert.Equal(1, duckCalls);
        Assert.Equal(2, resolveCalls);
    }

    [Fact]
    public async Task UpdaterDoesNotRetryAuthFailure()
    {
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("unauthorized", HttpStatusCode.Unauthorized);
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1) }, Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Failed, status.State);
        Assert.Equal(1, duckCalls);
        Assert.Equal("203.0.113.7", status.PublicIp);
        Assert.Contains("401", status.Message);
    }

    [Fact]
    public async Task UpdaterRetriesTransientTwiceThenFails()
    {
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("busy", HttpStatusCode.ServiceUnavailable);
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1) }, Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Failed, status.State);
        Assert.Equal(3, duckCalls);
        Assert.Contains("503", status.Message);
    }

    [Fact]
    public async Task UpdaterRecoversWhenTransientRetrySucceeds()
    {
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("203.0.113.7");
            var call = Interlocked.Increment(ref duckCalls);
            return call == 1 ? TextResponse("busy", HttpStatusCode.ServiceUnavailable) : TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1) }, Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Updated, status.State);
        Assert.Equal(2, duckCalls);
    }

    [Fact]
    public async Task UpdaterWaitsForDnsAndRecoversOnRecheck()
    {
        var states = new List<TalosDdnsState>();
        var resolveCalls = 0;
        var fake = new FakeHttp(req => req.Url.Contains("ip.test") ? TextResponse("203.0.113.7") : TextResponse("OK"));
        using var http = new HttpClient(fake);
        Func<string, CancellationToken, Task<IPAddress[]>> resolve = (_, _) =>
        {
            var call = Interlocked.Increment(ref resolveCalls);
            return Task.FromResult(call < 2
                ? new[] { IPAddress.Parse("198.51.100.1") }
                : new[] { IPAddress.Parse("203.0.113.7") });
        };
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            resolve, Array.Empty<TimeSpan>(), new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1) });
        updater.StatusChanged += s => { lock (states) states.Add(s.State); };
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Updated, status.State);
        Assert.True(status.DnsMatched);
        Assert.Equal(2, resolveCalls);
        lock (states)
        {
            Assert.Contains(TalosDdnsState.Updating, states);
            Assert.Contains(TalosDdnsState.WaitingDns, states);
            Assert.Equal(TalosDdnsState.Updated, states[^1]);
        }
    }

    [Fact]
    public async Task UpdaterStaysWaitingWhenDnsNeverMatches()
    {
        var resolveCalls = 0;
        var fake = new FakeHttp(req => req.Url.Contains("ip.test") ? TextResponse("203.0.113.7") : TextResponse("OK"));
        using var http = new HttpClient(fake);
        Func<string, CancellationToken, Task<IPAddress[]>> resolve = (_, _) =>
        {
            Interlocked.Increment(ref resolveCalls);
            return Task.FromResult(new[] { IPAddress.Parse("198.51.100.1") });
        };
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            resolve, Array.Empty<TimeSpan>(), new[] { TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(1) });
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.WaitingDns, status.State);
        Assert.False(status.DnsMatched);
        Assert.Equal(4, resolveCalls);
        Assert.NotEqual("", status.Message);
    }

    [Fact]
    public async Task ManualDomainValidatesOnlyResolution()
    {
        var manual = new TalosDdnsConfig { Enabled = true, ProviderId = TalosDdnsProviders.ManualId, Hostname = "home.example.com" };

        var fake = new FakeHttp(_ => TextResponse("203.0.113.7"));
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), Array.Empty<TimeSpan>(), Array.Empty<TimeSpan>());
        updater.UpdateConfig(manual);
        var ok = await updater.RefreshAsync();
        Assert.Equal(TalosDdnsState.Updated, ok.State);
        Assert.True(ok.DnsMatched);
        Assert.Single(fake.Requests);
        Assert.Equal("203.0.113.7", updater.Config.LastPublicIp);

        var fake2 = new FakeHttp(_ => TextResponse("203.0.113.7"));
        using var http2 = new HttpClient(fake2);
        using var updater2 = new TalosDdnsUpdater(http2, new TalosDdnsIpDetector(http2, [new Uri("https://ip.test/")]),
            ResolveTo("198.51.100.1"), Array.Empty<TimeSpan>(), new[] { TimeSpan.FromMilliseconds(1) });
        updater2.UpdateConfig(manual);
        var failed = await updater2.RefreshAsync();
        Assert.Equal(TalosDdnsState.Failed, failed.State);
        Assert.False(failed.DnsMatched);
        Assert.Single(fake2.Requests);
    }

    [Fact]
    public async Task UpdaterStopsOnCarrierNatWithoutTouchingProvider()
    {
        var duckCalls = 0;
        var fake = new FakeHttp(req =>
        {
            if (req.Url.Contains("ip.test")) return TextResponse("100.64.0.9");
            Interlocked.Increment(ref duckCalls);
            return TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]), ResolveTo("203.0.113.7"));
        updater.UpdateConfig(DuckConfig());

        var status = await updater.RefreshAsync();

        Assert.Equal(TalosDdnsState.Failed, status.State);
        Assert.Equal("100.64.0.9", status.PublicIp);
        Assert.Contains("NAT", status.Message);
        Assert.Equal(0, duckCalls);
        Assert.Single(fake.Requests);
    }

    [Fact]
    public async Task UpdaterReportsNotConfiguredForEmptyHostname()
    {
        using var updater = new TalosDdnsUpdater();
        Assert.Equal(TalosDdnsState.NotConfigured, updater.Status.State);
        var events = new List<TalosDdnsStatus>();
        updater.StatusChanged += events.Add;

        var result = await updater.RefreshAsync();
        Assert.Equal(TalosDdnsState.NotConfigured, result.State);
        Assert.NotEmpty(events);

        events.Clear();
        updater.UpdateConfig(new TalosDdnsConfig { Enabled = true, ProviderId = TalosDdnsProviders.DuckDnsId, Hostname = "not a host" });
        Assert.Equal(TalosDdnsState.NotConfigured, updater.Status.State);
        Assert.Equal(TalosDdnsProviders.DuckDnsId, updater.Config.ProviderId);
        Assert.False(updater.Config.Configured);
        Assert.Contains(events, s => s.State == TalosDdnsState.NotConfigured);

        var configuredEvents = 0;
        updater.StatusChanged += s => { if (s.State != TalosDdnsState.NotConfigured) configuredEvents++; };
        updater.UpdateConfig(DuckConfig());
        Assert.True(updater.Config.Configured);
        Assert.Equal(0, configuredEvents);
    }

    [Fact]
    public async Task UpdaterCancelsStaleRunWhenConfigChanges()
    {
        var entered = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blockFirst = 1;
        var fake = new FakeHttp(async (req, token) =>
        {
            if (req.Url.Contains("ip.test"))
            {
                if (Interlocked.Exchange(ref blockFirst, 0) == 1)
                {
                    entered.TrySetResult(true);
                    await Task.Delay(Timeout.Infinite, token);
                }
                return TextResponse("203.0.113.7");
            }
            return TextResponse("OK");
        });
        using var http = new HttpClient(fake);
        using var updater = new TalosDdnsUpdater(http, new TalosDdnsIpDetector(http, [new Uri("https://ip.test/")]),
            ResolveTo("203.0.113.7"), Array.Empty<TimeSpan>(), Array.Empty<TimeSpan>());
        updater.UpdateConfig(DuckConfig());

        var firstRun = updater.RefreshAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        updater.UpdateConfig(DuckConfig() with { Hostname = "next.duckdns.org" });
        var stale = await firstRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotEqual(TalosDdnsState.Updated, stale.State);
        Assert.Equal("next.duckdns.org", updater.Config.Hostname);

        var fresh = await updater.RefreshAsync();
        Assert.Equal(TalosDdnsState.Updated, fresh.State);
        Assert.Equal("next.duckdns.org", updater.Config.Hostname);
    }

    // ---------- 界面 ----------

    [Fact]
    public void ShareCardUsesDdnsEndpointAndLocksWhileSharing() => AvaloniaUi.Run(() =>
    {
        var page = new TalosLinkView();
        try
        {
            var controls = page.GetLogicalDescendants().OfType<Control>().ToArray();
            var allowPublic = Assert.Single(controls.OfType<CheckBox>(), c => c.IsVisible && Equals(c.Content, "允许外网连接"));
            var exitIp = Assert.Single(controls.OfType<ComboBox>());
            var exitAddress = exitIp.SelectedItem as string ?? ((IList<string>)exitIp.ItemsSource!)[0];
            var localEndpoint = TalosLinkView.FormatEndpoint(IPAddress.Parse(exitAddress), 36971);

            // 未配置或未勾选外网:仍输出局域网端点
            Assert.Equal(localEndpoint, page.ResolveShareEndpoint(36971));
            page.Ddns!.UpdateConfig(new TalosDdnsConfig
            {
                Enabled = true,
                ProviderId = TalosDdnsProviders.ManualId,
                Hostname = " Home.Example.com. ",
                ExternalPort = 40000,
            });
            Assert.Equal(localEndpoint, page.ResolveShareEndpoint(36971));

            allowPublic.IsChecked = true;
            Assert.True(page.DdnsSummaryVisible);
            Assert.Equal("home.example.com:40000", page.DdnsSummaryText);
            Assert.Equal("home.example.com:40000", page.ResolveShareEndpoint(36971));

            // 共享中:开关、配置按钮、出口下拉一并锁定;摘要保持可见
            page.ApplySettingsLock(true);
            Assert.False(page.AllowPublicEnabled);
            Assert.False(page.ExitIpEnabled);
            Assert.False(page.DdnsConfigEnabled);
            Assert.True(page.DdnsSummaryVisible);
            page.ApplySettingsLock(false);
            Assert.True(page.AllowPublicEnabled);
            Assert.True(page.ExitIpEnabled);
            Assert.True(page.DdnsConfigEnabled);

            // 复制共享卡片:外网模式输出域名:外部端口
            var card = TalosLinkView.FormatShareCardText(page.ResolveShareEndpoint(36971), "ABCD2345EFGH", "123456");
            Assert.Contains("home.example.com:40000", card);
            Assert.Contains("ABCD-2345-EFGH", card);
            Assert.Contains("123456", card);

            allowPublic.IsChecked = false;
            Assert.Equal(localEndpoint, page.ResolveShareEndpoint(36971));
            Assert.False(page.DdnsSummaryVisible);
        }
        finally
        {
            page.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    });

    [Fact]
    public void DdnsDialogBuildsFieldsFromProviderDescription() => AvaloniaUi.Run(() =>
    {
        using var updater = new TalosDdnsUpdater();
        var dialog = new DdnsDialog(updater);
        try
        {
            Assert.Equal("DDNS 配置", dialog.Title);
            var controls = dialog.GetLogicalDescendants().OfType<Control>().ToArray();
            var providerBox = Assert.Single(controls.OfType<ComboBox>());
            Assert.Equal(6, Assert.IsAssignableFrom<IList<string>>(providerBox.ItemsSource).Count);
            Assert.Equal(0, providerBox.SelectedIndex);
            Assert.Equal(2, controls.OfType<TextBox>().Count());
            Assert.Contains(controls.OfType<TextBox>(), t => t.Text == "36971");
            Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "立即更新"));
            Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "保存并更新"));
            Assert.Single(controls.OfType<Button>(), b => Equals(b.Content, "取消"));

            // 切到 Cloudflare:按字段描述动态补出 API Token(掩码)与 Zone ID 两个输入框
            providerBox.SelectedIndex = 2;
            var boxes = dialog.GetLogicalDescendants().OfType<TextBox>().ToArray();
            Assert.Equal(4, boxes.Length);
            var secret = Assert.Single(boxes, t => t.PasswordChar == '•');
            Assert.Equal("API Token", AutomationProperties.GetName(secret));
            Assert.Contains(boxes, t => AutomationProperties.GetName(t) == "Zone ID");

            // 切回手动域名:动态字段清空
            providerBox.SelectedIndex = 0;
            Assert.Equal(2, dialog.GetLogicalDescendants().OfType<TextBox>().Count());
        }
        finally
        {
            dialog.Close();
        }
    });

    // ---------- 辅助 ----------

    private static async Task<TalosDdnsIpResult> DetectOnce(string responseText)
    {
        using var http = new HttpClient(new FakeHttp(_ => TextResponse(responseText)));
        var detector = new TalosDdnsIpDetector(http, [new Uri("https://ip.test")], TimeSpan.FromSeconds(2));
        return await detector.DetectAsync();
    }

    private static HttpResponseMessage TextResponse(string text, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(text, Encoding.UTF8, "text/plain") };

    private static HttpResponseMessage JsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static string AliyunRecords(string recordJson) =>
        "{\"DomainRecords\":{\"Record\":[" + recordJson + "]}}";

    private static async Task<TalosDdnsProviderResult> RunProvider(
        IDdnsProvider provider, FakeHttp fake, string hostname, string ip, Dictionary<string, string> credentials)
    {
        using var http = new HttpClient(fake);
        return await provider.UpdateAsync(new TalosDdnsUpdateRequest(hostname, ip, credentials, http), CancellationToken.None);
    }

    private static TalosDdnsConfig DuckConfig(string lastIp = "", DateTimeOffset? lastAt = null) => new()
    {
        Enabled = true,
        ProviderId = TalosDdnsProviders.DuckDnsId,
        Hostname = "home.duckdns.org",
        Credentials = new Dictionary<string, string> { ["token"] = "tok" },
        LastPublicIp = lastIp,
        LastUpdatedAt = lastAt,
    };

    private static Func<string, CancellationToken, Task<IPAddress[]>> ResolveTo(params string[] ips) =>
        (_, _) => Task.FromResult(ips.Select(IPAddress.Parse).ToArray());

    private sealed record Captured(string Method, string Url, string Body, string Auth);

    private sealed class FakeHttp : HttpMessageHandler
    {
        private readonly Func<Captured, CancellationToken, Task<HttpResponseMessage>> _respond;

        public FakeHttp(Func<Captured, HttpResponseMessage> respond)
            : this((captured, _) => Task.FromResult(respond(captured)))
        {
        }

        public FakeHttp(Func<Captured, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

        public List<Captured> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var captured = new Captured(
                request.Method.Method,
                request.RequestUri!.ToString(),
                body,
                request.Headers.Authorization?.ToString() ?? "");
            lock (Requests)
                Requests.Add(captured);
            return await _respond(captured, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>测试用保护器:反转 + Base64,保证落盘文件不出现明文,又不需要平台密钥。</summary>
    private sealed class FakeProtector : ISecretProtector
    {
        public string Protect(string plaintext) =>
            "enc1:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(new string(plaintext.Reverse().ToArray())));

        public string Unprotect(string cipher)
        {
            if (!cipher.StartsWith("enc1:", StringComparison.Ordinal))
                throw new CryptographicException("bad cipher");
            var text = Encoding.UTF8.GetString(Convert.FromBase64String(cipher[5..]));
            return new string(text.Reverse().ToArray());
        }
    }
}
