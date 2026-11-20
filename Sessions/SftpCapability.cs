using TalosDesk.Hosts;
using TalosDesk.Ssh;

namespace TalosDesk.Sessions;

/// <summary>
/// SFTP 能力探测的结果。
/// </summary>
public enum SftpSupport
{
    /// <summary>还没试过。</summary>
    Unknown,

    /// <summary>试过了,支持。</summary>
    Supported,

    /// <summary>
    /// 试过了,不支持。
    ///
    /// 【最常见的情况】
    /// 网络设备(交换机、路由器、防火墙)普遍只提供 CLI,
    /// 对 SFTP 子系统请求回 CHANNEL_FAILURE。
    /// 这不是错误 —— 只是「这台机器没有文件服务」。
    /// </summary>
    Unsupported,

    /// <summary>
    /// 试过了,但失败的原因不是「不支持」—— 是网络不通、密码错了之类。
    ///
    /// 【为什么跟 Unsupported 分开】
    /// 「不支持」是这台机器的固有限制,重试也没用,记下来就行。
    /// 「别的错」是临时的(网络抖动),下次还得再试 ——
    /// 把它当成不支持记下来,用户下次网络好了却再也打不开文件面板。
    /// </summary>
    Failed,
}

/// <summary>
/// 探测一台机器有没有 SFTP 子系统。
///
/// 【为什么要单独一个东西】
/// SSH 终端连上之后,用户希望文件面板自动出现。但不是每台 SSH 机器都有文件服务 ——
/// 网络交换机就没有。如果不探测就直接开,用户会看到一个永远转圈的
/// 空面板,或者一串看不懂的协议报错。
///
/// 所以流程是:终端认证通过 → 后台探测一次 → 支持就展开面板,
/// 不支持就安静地收起(记进偏好,下次不再试)。
/// </summary>
public static class SftpCapability
{
    /// <summary>
    /// 探测一次。连不上或者认证失败都不算「不支持」——
    /// 那说明是别的问题,别记进黑名单。
    /// </summary>
    public static SftpSupport Probe(SshOptions options, Action<string>? log = null)
    {
        // 已知不支持的机器就别再试了 —— 每连一次都去试一遍,慢且吵。
        if (AppPreferences.Instance.IsSftpUnsupported(options.Host, options.Port))
            return SftpSupport.Unsupported;

        SftpClient? client = null;
        try
        {
            client = SftpClient.Open(options.ToConnectOptions(), log);
            return SftpSupport.Supported;
        }
        catch (SshException ex)
        {
            // 「服务端没有开启 sftp 子系统」—— 这台机器就是没有文件服务。
            if (ex.Message.Contains("sftp 子系统", StringComparison.Ordinal))
                return SftpSupport.Unsupported;

            log?.Invoke($"SFTP 探测失败 {options.Host}: {ex.Message}");
            return SftpSupport.Failed;
        }
        catch (Exception ex)
        {
            log?.Invoke($"SFTP 探测失败 {options.Host}: {ex.Message}");
            return SftpSupport.Failed;
        }
        finally
        {
            client?.Dispose();
        }
    }
}
