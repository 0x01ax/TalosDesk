using System.IO;
using System.Net.Sockets;
using TalosDesk.Ssh;

namespace TalosDesk.Hosts;

/// <summary>
/// 问一台 SSH 主机「你是什么系统」:另开一条 exec 连接(不占终端、不留回显),
/// 读 /etc/os-release 与内核版本。
///
/// 【为什么值得多开一条连接】
/// 横幅只认厂商不认发行版:Ubuntu 20.04 和 24.04 的横幅都可能只写 "Ubuntu"。
/// exec 能一次拿到 PRETTY_NAME,分类和线索都更准。代价是一条短连接,
/// 只在「还没认过这台机器」时跑一次。
///
/// 【问不出来是常态,不是故障】
/// 网络设备大多不接受 exec;Windows 的默认壳是 cmd,/etc/os-release 不存在。
/// 这些都只当「没问出来」,绝不往界面报错。
/// </summary>
public static class DeviceProbe
{
    public static DeviceGuess Run(SshOptions options, int timeoutMs = 8000)
    {
        try
        {
            // interactive: false —— 后台线程上不许弹主机指纹确认框。
            var output = SshCommand.Run(options.ToConnectOptions(interactive: false),
                DeviceFingerprint.ProbeCommand, timeoutMs);
            return DeviceFingerprint.FromProbe(output);
        }
        catch (Exception ex) when (ex is SshException or IOException or SocketException
            or ObjectDisposedException or ArgumentException or OperationCanceledException)
        {
            AppLog.Write($"[识别] {options.Host} 探测无结论: {ex.Message}");
            return DeviceGuess.None;
        }
    }
}
