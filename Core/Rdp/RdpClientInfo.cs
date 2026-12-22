using System.Text;

namespace TalosDesk.Rdp;

/// <summary>
/// 「安全设置交换」阶段的 Client Info PDU:把登录凭据交给服务端。
/// 纯 TLS 方案下没有 RC4 安全交换(Security Exchange PDU 整层跳过),
/// 这是 MCS 打通后客户端发的第一段业务数据。
/// 结构:TS_SECURITY_HEADER(flags = SEC_INFO_PKT) + TS_INFO_PACKET,参照 MS-RDPBCGR 2.2.1.11。
/// TS_INFO_PACKET 的坑:五个长度字段(cbDomain/cbUserName/cbPassword/cbAlternateShell/cbWorkingDir)
/// 集中排在所有字符串之前,不是「长度+内容」交错。
/// </summary>
public static class RdpClientInfo
{
    /// <summary>TS_SECURITY_HEADER::flags —— 该 PDU 承载的是客户端信息(未加密)。</summary>
    private const ushort SecInfoPkt = 0x0040;

    private const uint InfoMouse = 0x00000001;
    private const uint InfoAutologon = 0x00000008;      // 用本 PDU 里的凭据自动登录
    private const uint InfoUnicode = 0x00000010;
    private const uint InfoEnableWindowsKey = 0x00000100;

    /// <summary>INFO_UNICODE 置位时 CodePage 必须填语言标识(0x0409 = 英文-美国)。</summary>
    private const uint CodePageEnUs = 0x0409;

    /// <summary>
    /// 性能标志:0 = 不加任何限制(壁纸、主题、拖拽、动画都按服务端默认)。
    ///
    /// 这里原先填的是 0x0000000F,即「禁用壁纸 + 整窗拖拽 + 菜单动画 + 主题」。
    /// 后果比想象的大:服务端收到 TS_PERF_DISABLE_WALLPAPER 就不发壁纸位图了,
    /// 整屏背景直接刷成纯色(未激活的机器上就是纯黑),而客户端这边根本分不出
    /// 「没壁纸」和「壁纸本来就是黑的」—— 字节层面只看到一片全零的 64x64 贴片。
    /// 要省带宽请显式传参,不要靠这个默认值默默降质。
    /// </summary>
    private const uint DefaultPerformanceFlags = 0x00000000;

    /// <summary>
    /// 「省带宽」挡的性能标志组合:禁用壁纸(0x1)、整窗拖拽(0x2)、菜单动画(0x4)、主题(0x8)。
    /// 只在用户显式勾选时使用;默认 0 保持服务端完整画面。
    /// </summary>
    public const uint BandwidthSavingFlags = 0x0000000F;

    /// <summary>组 Client Info PDU(不含 TPKT/MCS 封装)。</summary>
    public static byte[] Build(string domain, string user, string password,
        string clientAddress = "127.0.0.1", uint performanceFlags = DefaultPerformanceFlags)
    {
        var domainBytes = Unicode(domain);
        var userBytes = Unicode(user);
        var passwordBytes = Unicode(password);
        var shellBytes = Unicode("");
        var workingDirBytes = Unicode("");

        var infoPacket = new RdpWriter()
            .UInt32(CodePageEnUs)
            .UInt32(InfoUnicode | InfoAutologon | InfoMouse | InfoEnableWindowsKey)
            // 五个长度字段:不含结尾 0 的字节数。
            .UInt16((ushort)domainBytes.Length)
            .UInt16((ushort)userBytes.Length)
            .UInt16((ushort)passwordBytes.Length)
            .UInt16((ushort)shellBytes.Length)
            .UInt16((ushort)workingDirBytes.Length)
            // 五个字符串(每个都带结尾 0)。
            .Raw(domainBytes).UInt16(0)
            .Raw(userBytes).UInt16(0)
            .Raw(passwordBytes).UInt16(0)
            .Raw(shellBytes).UInt16(0)
            .Raw(workingDirBytes).UInt16(0)
            // extraInfo = TS_EXTENDED_INFO_PACKET
            .Raw(ExtendedInfo(clientAddress, performanceFlags))
            // optionalData 到这里还没走完:后面跟 clientBuild(4) + clusterInfo(4)。
            // 服务端拿 clientBuild 给客户端分档,位图格式、驱动器映射、剪贴板重定向这些行为
            // 都按它挑。一个都不发就等于 0,自报"远古客户端" —— 真机上整条 cliprdr 发出去
            // 服务端一句不回,嫌疑正落在这两个从没填过的字段上。
            .UInt32(ClientBuild)
            .UInt32(0)                // clusterInfo
            .ToArray();

        return new RdpWriter()
            .UInt16(SecInfoPkt)       // TS_SECURITY_HEADER::flags
            .UInt16(0)                // flagsHi
            .Raw(infoPacket)
            .ToArray();
    }

    /// <summary>
    /// TS_EXTENDED_INFO_PACKET:客户端地址/目录 + 172 字节时区 + 会话号 + 性能选项。
    /// 真实 Windows 客户端一定会带这一段,服务端会按它继续往下读。
    /// </summary>
    private static byte[] ExtendedInfo(string clientAddress, uint performanceFlags)
    {
        var addressBytes = Unicode(clientAddress);
        // clientDir 规范上是「客户端 Windows 目录(系统远程桌面程序所在路径)」,系统自带远程桌面一定会填。
        // 以前报空串:服务端拿它去拼驱动器映射的卷标路径(\\tsclient\<目录名>),
        // 空串会让拼接结果退化成\\tsclient\,整条剪贴板/重定向初始化走进我们没测过的分支。
        var dirBytes = Unicode(System.IO.Path.GetDirectoryName(Environment.GetFolderPath(
            Environment.SpecialFolder.System)) ?? @"C:\Windows\system32");
        return new RdpWriter()
            .UInt16(2)                                  // clientAddressFamily = AF_INET
            .UInt16((ushort)(addressBytes.Length + 2))  // cbClientAddress(含结尾 0)
            .Raw(addressBytes).UInt16(0)
            .UInt16((ushort)(dirBytes.Length + 2))         // cbClientDir(含结尾 0)
            .Raw(dirBytes).UInt16(0)
            .Raw(new byte[172])                         // clientTimeZone = TS_TIME_ZONE_INFORMATION
            .UInt32(0)                                  // clientSessionId
            .UInt32(performanceFlags)                   // performanceFlags
            .UInt16(0)                                  // cbAutoReconnectCookie
            .UInt16(0)                                  // reserved1
            .UInt16(0)                                  // reserved2
            .UInt16(0)                                  // cbDynamicDSTTimeZoneKeyName
            .UInt16(0)                                  // dynamicDaylightTimeDisabled
            .ToArray();
    }

    /// <summary>
    /// 客户端操作系统的构建号:系统自带远程桌面填的就是本机 build。注册表里那个才是真 build
    /// (Environment.OSVersion 没清单时会停在 6.2.9200);都拿不到就按 19045 报,
    /// 别报 0 —— 0 会被服务端当远古客户端。
    /// </summary>
    private static uint ClientBuild
    {
        get
        {
            try
            {
                // 注册表是 Windows 专有实现;别的平台直接按 OSVersion 报。
                if (OperatingSystem.IsWindows())
                {
                    var raw = Microsoft.Win32.Registry.LocalMachine
                        .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion")?
                        .GetValue("CurrentBuildNumber") as string;
                    if (uint.TryParse(raw, out var build) && build >= 1024)
                        return build;
                }
            }
            catch
            {
                // 读不到注册表不算错,往下按 OSVersion 报。
            }

            try
            {
                var build = (uint)Environment.OSVersion.Version.Build;
                return build >= 1024 ? build : 19045;
            }
            catch
            {
                return 19045;
            }
        }
    }

    /// <summary>UTF-16LE 内容(不含结尾 0,结尾由调用方补)。</summary>
    private static byte[] Unicode(string text) => Encoding.Unicode.GetBytes(text);
}
