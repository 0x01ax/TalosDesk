using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;

namespace TalosDesk.TalosLink;

public enum TalosDdnsIpKind
{
    Public,
    /// <summary>检测到 100.64.0.0/10 运营商级 NAT:再怎么配 DDNS 也无法被外网直连。</summary>
    CarrierNat,
    Failed,
}

public sealed record TalosDdnsIpResult(TalosDdnsIpKind Kind, string Ip, string Message)
{
    public bool Ok => Kind == TalosDdnsIpKind.Public;

    public static TalosDdnsIpResult Fail(string message) => new(TalosDdnsIpKind.Failed, "", message);
}

/// <summary>
/// 公网 IP 检测:依次询问几个只回纯文本 IPv4 的 HTTPS 服务,拿不到就换下一个。
///
/// 【为什么按序回退】任何单一「查 IP」服务都可能临时抽风或被墙,顺序尝试并给单端点 5 秒超时,
/// 避免一次抖动就把状态打成失败。
/// 【只认合法 IPv4】IPAddress.TryParse 会放过 "1.2.3" 这类简写,必须回写比对原文。
/// 【CGNAT 单独报】100.64.0.0/10 的地址不是公网地址,直接说清原因比笼统报失败有用。
/// </summary>
public sealed class TalosDdnsIpDetector
{
    public static IReadOnlyList<Uri> DefaultEndpoints { get; } = new[]
    {
        new Uri("https://api.ipify.org"),
        new Uri("https://ipv4.icanhazip.com"),
        new Uri("https://ident.me"),
        new Uri("https://checkip.amazonaws.com"),
    };

    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(5);

    private const int MaxResponseBytes = 64;

    private readonly HttpClient _http;
    private readonly IReadOnlyList<Uri> _endpoints;
    private readonly TimeSpan _timeout;

    public TalosDdnsIpDetector(HttpClient http, IReadOnlyList<Uri>? endpoints = null, TimeSpan? timeout = null)
    {
        _http = http;
        _endpoints = endpoints is { Count: > 0 } ? endpoints : DefaultEndpoints;
        _timeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
    }

    public async Task<TalosDdnsIpResult> DetectAsync(CancellationToken token = default)
    {
        var lastError = "";
        foreach (var endpoint in _endpoints)
        {
            token.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(_timeout);
            try
            {
                using var response = await _http
                    .GetAsync(endpoint, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                    .ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    lastError = $"HTTP {(int)response.StatusCode}";
                    continue;
                }

                var text = await ReadSnippetAsync(response, timeout.Token).ConfigureAwait(false);
                if (ParseIpv4(text) is not { } ip)
                {
                    lastError = "响应不是合法的 IPv4";
                    continue;
                }

                var ipText = ip.ToString();
                if (IsCarrierGradeNat(ip))
                    return new TalosDdnsIpResult(TalosDdnsIpKind.CarrierNat, ipText, Loc.T($"当前网络处于运营商级 NAT（{ipText}），无法被外网直连"));
                if (!IsPublicUnicast(ip))
                    return TalosDdnsIpResult.Fail(Loc.T($"检测到非公网地址 {ipText}"));
                return new TalosDdnsIpResult(TalosDdnsIpKind.Public, ipText, "");
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                lastError = "请求超时";
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException)
            {
                lastError = ex.Message;
            }
        }

        return TalosDdnsIpResult.Fail(lastError.Length > 0
            ? Loc.T($"公网 IP 检测失败：{lastError}")
            : Loc.T("公网 IP 检测失败：没有可用的检测服务"));
    }

    private static async Task<string> ReadSnippetAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        var buffer = new byte[MaxResponseBytes];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), token).ConfigureAwait(false);
            if (read == 0)
                break;
            total += read;
        }

        return Encoding.ASCII.GetString(buffer, 0, total);
    }

    /// <summary>严格解析 IPv4:拒绝 "1.2.3"、IPv6 与带端口/多余字符的内容。</summary>
    internal static IPAddress? ParseIpv4(string? text)
    {
        var value = text?.Trim() ?? "";
        if (value.Length == 0)
            return null;
        if (!IPAddress.TryParse(value, out var address) || address.AddressFamily != AddressFamily.InterNetwork)
            return null;
        return address.ToString() == value ? address : null;
    }

    /// <summary>100.64.0.0/10:运营商级 NAT(共享地址段),不能作为可被外网直连的公网地址。</summary>
    internal static bool IsCarrierGradeNat(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] is >= 64 and <= 127;
    }

    /// <summary>是否是全球单播地址:排除私网、回环、链路本地、CGNAT 与组播/保留段。</summary>
    internal static bool IsPublicUnicast(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
            return false;
        var bytes = address.GetAddressBytes();

        if (bytes[0] == 0) return false;                                   // 0.0.0.0/8
        if (bytes[0] == 10) return false;                                  // 10.0.0.0/8
        if (bytes[0] == 127) return false;                                 // 127.0.0.0/8
        if (IsCarrierGradeNat(address)) return false;                      // 100.64.0.0/10
        if (bytes[0] == 169 && bytes[1] == 254) return false;              // 169.254.0.0/16
        if (bytes[0] == 172 && bytes[1] is >= 16 and <= 31) return false;  // 172.16.0.0/12
        if (bytes[0] == 192 && bytes[1] == 168) return false;              // 192.168.0.0/16
        if (bytes[0] >= 224) return false;                                 // 组播 / 保留 / 广播
        return true;
    }
}
