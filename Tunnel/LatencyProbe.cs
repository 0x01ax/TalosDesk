using System.Diagnostics;
using System.IO;

namespace TalosDesk.Tunnel;

/// <summary>一次延迟测试的结果。失败时 <see cref="Milliseconds"/> 是 -1。</summary>
public readonly record struct LatencyResult(int Milliseconds, string Error)
{
    public bool Ok => Error.Length == 0;

    public static LatencyResult Fail(string reason) => new(-1, reason);
}

/// <summary>
/// 测一个节点的真实延迟:开隧道 → 对目标网站做完 TLS 握手 → 计时。
///
/// 【为什么不是「TCP 连上节点服务器」那点时间】
/// SS / VMess / VLESS 这类协议,客户端把请求头写完就返回了,节点根本没应答过 ——
/// 那个「延迟」量到的是本机到服务器的一次 TCP 握手,节点自己出去的那一跳完全没算进去。
/// 真正的健康度得看端到端:于是这里借节点连一个目标站,把它的 TLS 握手跑完。
/// 握手能完成 = 节点确实把字节送到了目标、目标确实回了话。
///
/// 【为什么目标用 gstatic】它就是 Clash 们默认的延迟测试目标:握手便宜、域名稳定、
/// 而且在国内直连不可达 —— 所以「通」这件事只可能来自节点。
///
/// 【为什么不校验证书】这一跳只关心往返,不传输任何数据;开校验会让一堆中间站
/// 因为证书链不全被误判成「慢」或「不可用」。
///
/// 【为什么一律直连,不借系统代理】测延迟量的是「这条节点自己能不能把字节送到目标」,
/// 而设备会话、节点隧道在生产里永远自己拨 —— 同口径量出来的数才有意义。套在系统代理
/// 后面量到的是「系统代理 → 节点」两跳,而代理链常按目标地址 / SNI 改写目的地:
/// REALITY 这类带认证的协议在第二跳上会拿到伪装站点的真实证书,被误判成「认证失败」。
/// 系统代理开关只留给订阅拉取(见 <see cref="AppPreferences.UseSystemProxy"/>)。
/// </summary>
public static class LatencyProbe
{
    /// <summary>默认目标:和 Clash 一致的 generate_204 域名。</summary>
    public const string DefaultTarget = "www.gstatic.com";

    /// <summary>默认目标端口。</summary>
    public const int DefaultTargetPort = 443;

    /// <summary>一次测试的上限。超过就当不通 —— 再等也没有信息量了。</summary>
    public static TimeSpan DefaultTimeout { get; } = TimeSpan.FromSeconds(6);

    public static async Task<LatencyResult> MeasureAsync(
        TunnelNode node,
        CancellationToken ct,
        string target = DefaultTarget,
        int targetPort = DefaultTargetPort)
    {
        var unusable = TunnelRules.Unusable(node);
        if (unusable is not null)
            return LatencyResult.Fail(unusable);

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(DefaultTimeout);

        var watch = Stopwatch.StartNew();
        Stream? stream = null;

        try
        {
            stream = await TunnelRegistry.For(node).OpenAsync(target, targetPort, budget.Token).ConfigureAwait(false);

            // 目标那一层是普通 TLS:证书与 SNI 都按目标站,只求握手跑完。
            var tls = new TunnelNode
            {
                Name = target,
                Server = target,
                Port = targetPort,
                UseTls = true,
                Sni = target,
                Alpn = "http/1.1",
                AllowInsecure = true,
                Transport = TunnelTransport.Tcp,
            };

            var handshake = await Task
                .Run(() => BouncyCastleTlsStream.Wrap(stream, tls), budget.Token)
                .ConfigureAwait(false);

            watch.Stop();
            handshake.Dispose();
            return new LatencyResult((int)watch.ElapsedMilliseconds, "");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return LatencyResult.Fail("已取消");
        }
        catch (OperationCanceledException)
        {
            return LatencyResult.Fail($"超时({DefaultTimeout.TotalSeconds:0} 秒)");
        }
        catch (Exception ex)
        {
            // 握手失败会从 BC TLS / 各协议实现里抛各种各样的异常类型,
            // 这里只需一句话给人看,不该因为没枚举到某个类型就把窗口顶崩。
            return LatencyResult.Fail(Short(ex.Message));
        }
        finally
        {
            stream?.Dispose();
        }
    }

    /// <summary>异常消息有时带回车、有时很长;卡片那一行放不下。</summary>
    private static string Short(string message)
    {
        var clean = message.Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 80 ? clean : clean[..80] + "…";
    }
}
