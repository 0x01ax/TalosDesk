using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using TalosDesk.Ssh;

namespace TalosDesk.Net;

/// <summary>
/// 经代理探测:把「本机连目标」换成「代理连目标」。
///
/// 能力边界是协议本身定的,不是偷懒:
/// - TCP 走 ProxyConnector 的隧道:SOCKS5 CONNECT / HTTP CONNECT / 跳板机 direct-tcpip 都行。
/// - UDP 只能走 SOCKS5 UDP ASSOCIATE;HTTP CONNECT 与跳板机只转 TCP。
/// - ICMP(Ping / Tracepath)没法被 TCP 隧道承载,这里不假装支持。
///
/// 结果里 Via 写明经的是谁;耗时含代理握手,不等于直连 RTT,文案不许含糊。
/// </summary>
public static class ProxyProbe
{
    /// <summary>把代理设置说成人话,给结果卡和原始输出用。</summary>
    public static string DescribeVia(ProxyRecord proxy) => proxy.Kind switch
    {
        ProxyKind.Jump => $"跳板机 {proxy.JumpDeviceName}",
        ProxyKind.Socks5 => $"SOCKS5 {proxy.Host}:{proxy.Port}",
        _ => $"HTTP 代理 {proxy.Host}:{proxy.Port}",
    };

    public static async Task<NetworkProbeResult> RunTcpAsync(
        string host, int port, int timeoutMs, ProxyRecord proxy, CancellationToken ct = default)
    {
        var normalizedHost = NetworkProbe.NormalizeHost(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口要是 1-65535 之间的数字。");
        ArgumentNullException.ThrowIfNull(proxy);

        var timeout = Math.Clamp(timeoutMs, NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs);
        var via = DescribeVia(proxy);
        var isIpLiteral = IPAddress.TryParse(normalizedHost, out _);
        var started = Stopwatch.StartNew();

        // SOCKS5 / HTTP 先直连预检代理端点:失败时把责任落在「代理本身」,
        // 而不是让用户以为是目标不通。跳板机不预检 —— 预检等于多登一次 SSH。
        if (proxy.Kind != ProxyKind.Jump)
        {
            var (reachable, precheckError) = await PrecheckAsync(
                proxy, Math.Min(timeout, 1500), ct).ConfigureAwait(false);
            if (!reachable)
            {
                started.Stop();
                return Result(normalizedHost, port, isIpLiteral, NetworkProbeStatus.Failed,
                    $"代理本身连不上:{precheckError}", started.ElapsedMilliseconds, via);
            }
        }

        try
        {
            await Task.Run(() =>
            {
                // 隧道建起来就算端口可达;探测不在这条流上跑协议握手。
                using var link = ProxyConnector.Connect(
                    normalizedHost, port, TimeSpan.FromMilliseconds(timeout), proxy,
                    null, ct, PlatformServices.HostKeyAcceptor);
            }, ct).ConfigureAwait(false);

            started.Stop();
            return Result(normalizedHost, port, isIpLiteral, NetworkProbeStatus.Succeeded,
                null, started.ElapsedMilliseconds, via);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            started.Stop();
            return Result(normalizedHost, port, isIpLiteral, NetworkProbeStatus.TimedOut,
                "经代理连接超时。", started.ElapsedMilliseconds, via);
        }
        catch (Exception ex)
        {
            started.Stop();
            return Result(normalizedHost, port, isIpLiteral, Classify(ex.Message),
                ex.Message, started.ElapsedMilliseconds, via);
        }
    }

    public static async Task<UdpProbeResult> RunUdpAsync(
        string host, int port, int timeoutMs, byte[]? payload, ProxyRecord proxy,
        CancellationToken ct = default)
    {
        var normalizedHost = NetworkProbe.NormalizeHost(host);
        if (port is < 1 or > 65535)
            throw new ArgumentOutOfRangeException(nameof(port), "端口要是 1-65535 之间的数字。");
        ArgumentNullException.ThrowIfNull(proxy);

        var timeout = Math.Clamp(timeoutMs, NetworkProbe.MinTimeoutMs, NetworkProbe.MaxTimeoutMs);
        var via = DescribeVia(proxy);
        var payloadBytes = payload?.Length ?? 0;
        var isIpLiteral = IPAddress.TryParse(normalizedHost, out _);
        var started = Stopwatch.StartNew();

        if (proxy.Kind != ProxyKind.Socks5)
        {
            started.Stop();
            return UdpFailure(normalizedHost, port, payloadBytes, isIpLiteral, UdpProbeStatus.Failed,
                "UDP 只能经 SOCKS5 代理:HTTP CONNECT 和跳板机只转 TCP。",
                started.ElapsedMilliseconds, via);
        }

        try
        {
            using var relay = await Task.Run(
                () => Socks5UdpRelay.Open(proxy, TimeSpan.FromMilliseconds(timeout), ct), ct)
                .ConfigureAwait(false);

            var reply = await relay
                .SendAsync(normalizedHost, port, payload ?? Array.Empty<byte>(), timeout, ct)
                .ConfigureAwait(false);

            started.Stop();
            if (reply is null)
            {
                return UdpFailure(normalizedHost, port, payloadBytes, isIpLiteral,
                    UdpProbeStatus.NoResponse, "经代理等待 UDP 回复超时(结果不确定)。",
                    started.ElapsedMilliseconds, via);
            }

            if (reply.Error is not null)
            {
                return UdpFailure(normalizedHost, port, payloadBytes, isIpLiteral,
                    UdpProbeStatus.Failed, reply.Error, started.ElapsedMilliseconds, via);
            }

            return new UdpProbeResult(
                normalizedHost, port, payloadBytes, isIpLiteral,
                Array.Empty<IPAddress>(), Array.Empty<UdpProbeAddressResult>(),
                reply.SourceAddress, reply.PayloadBytes, UdpProbeStatus.Replied, null,
                started.ElapsedMilliseconds)
            {
                Via = via,
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            started.Stop();
            return UdpFailure(normalizedHost, port, payloadBytes, isIpLiteral,
                UdpProbeStatus.TimedOut, "经代理探测超时。", started.ElapsedMilliseconds, via);
        }
        catch (Exception ex)
        {
            started.Stop();
            return UdpFailure(normalizedHost, port, payloadBytes, isIpLiteral,
                UdpProbeStatus.Failed, ex.Message, started.ElapsedMilliseconds, via);
        }
    }

    /// <summary>直连代理端点:只回答「代理这台机器/端口在不在」,不涉及目标。</summary>
    private static async Task<(bool Reachable, string? Error)> PrecheckAsync(
        ProxyRecord proxy, int timeoutMs, CancellationToken ct)
    {
        using var client = new TcpClient();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(Math.Max(timeoutMs, 300));
        try
        {
            await client.ConnectAsync(proxy.Host, proxy.Port, budget.Token).ConfigureAwait(false);
            return (true, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            return (false, $"连接 {proxy.Host}:{proxy.Port} 超时");
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            return (false, $"{proxy.Host}:{proxy.Port} — {ex.Message}");
        }
    }

    /// <summary>
    /// 把代理层抛出来的话说回探测状态。SshException 的文案已经是人话,
    /// 这里只按关键词归类,不重写它们。
    /// </summary>
    private static NetworkProbeStatus Classify(string message)
    {
        if (message.Contains("拒绝连接", StringComparison.Ordinal)
            || message.Contains("目标拒绝", StringComparison.Ordinal))
            return NetworkProbeStatus.ConnectionRefused;

        if (message.Contains("超时", StringComparison.Ordinal))
            return NetworkProbeStatus.TimedOut;

        if (message.Contains("不可达", StringComparison.Ordinal))
            return NetworkProbeStatus.NetworkUnreachable;

        return NetworkProbeStatus.Failed;
    }

    private static NetworkProbeResult Result(
        string host, int port, bool isIpLiteral, NetworkProbeStatus status, string? error,
        long elapsedMs, string via) =>
        new(host, port, isIpLiteral, Array.Empty<IPAddress>(),
            Array.Empty<NetworkProbeAddressResult>(), null, status, error, elapsedMs)
        {
            Via = via,
        };

    private static UdpProbeResult UdpFailure(
        string host, int port, int payloadBytes, bool isIpLiteral, UdpProbeStatus status,
        string? error, long elapsedMs, string via) =>
        new(host, port, payloadBytes, isIpLiteral, Array.Empty<IPAddress>(),
            Array.Empty<UdpProbeAddressResult>(), null, null, status, error, elapsedMs)
        {
            Via = via,
        };
}
