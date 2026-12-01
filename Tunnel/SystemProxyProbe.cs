using System.Net;
using System.Net.Http;

namespace TalosDesk.Tunnel;

/// <summary>
/// 读「这台机器现在挂着什么 HTTP 代理」。
///
/// 【为什么问 HttpClient.DefaultProxy】它已经把 WinINET 设置、环境变量、PAC 自动配置
/// 脚本都包好了;自己读注册表只能拿到一半,还要自己处理 ProxyOverride 与 .pac 的下载执行。
/// 我们要的也只是「发往这个地址该不该经代理」—— 正好是 IWebProxy.GetProxy 的回答。
///
/// 【只读,永不写】这个模块的存在前提就是「不碰系统代理设置」:不写注册表、不设环境变量、
/// 不装 PAC、不调 InternetSetOption。用户机器上跑着什么代理是用户自己的事 ——
/// 我们只是借道出去,绝不改写。TalosDesk 自己的内置代理只挂在自己的请求上,
/// 两者并存、互不影响。任何想在这里添加写入逻辑的改动,都应该先重新想一遍这条界限。
///
/// 【为什么容忍失败】拉订阅是靠它兜底的:探测不出来就直连,不能因为读不到代理设置
/// 把整次同步搞黄。设备切网、PAC 服务器不可达都会让探测抛异常。
/// </summary>
public static class SystemProxyProbe
{
    /// <summary>
    /// 目标地址对应的代理;null 表示直连(没配代理、PAC 判直连、或没探测出来)。
    /// <paramref name="source"/> 只为测试注入,生产走 <see cref="HttpClient.DefaultProxy"/>。
    /// </summary>
    public static (string Host, int Port)? Resolve(Uri target, IWebProxy? source = null)
    {
        try
        {
            var proxy = source ?? HttpClient.DefaultProxy;

            if (proxy.IsBypassed(target))
                return null;

            var endpoint = proxy.GetProxy(target);
            if (endpoint is null)
                return null;

            // 没有配置代理时,GetProxy 会把目标地址原样返回 —— 那不是代理,是「直连」。
            if (SameTarget(endpoint, target))
                return null;

            return (endpoint.Host, endpoint.Port);
        }
        catch (Exception ex)
        {
            AppLog.Write($"系统代理探测失败,按直连处理:{ex.Message}");
            return null;
        }
    }

    private static bool SameTarget(Uri a, Uri b) =>
        a.Scheme.Equals(b.Scheme, StringComparison.OrdinalIgnoreCase)
        && a.Host.Equals(b.Host, StringComparison.OrdinalIgnoreCase)
        && a.Port == b.Port;
}
