using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TalosDesk.Hosts;

/// <summary>连接协议。一个设备只用一种;SFTP 只在 SSH 上可用。</summary>
public enum HostProtocol
{
    Ssh,
    Telnet,
    Serial,
    Vnc,
    Rdp,
    TalosLink,
}

/// <summary>
/// 监控能采到多深。这是协议的本事,不是人的选择:
/// 只有 SSH 有 exec 通道能读 /proc;Telnet 只有登录壳,能测端口通;
/// 远程桌面(VNC/RDP)与串口没有可读的系统指标,一律不采。
///
/// 采不采由 <see cref="DeviceRecord.MonitorOn"/> 决定,两者是两件事。
/// </summary>
public enum MonitorScope
{
    /// <summary>延迟 + 负载 + 内存 + 根分区(走 SSH exec)。</summary>
    Metrics,

    /// <summary>只有 TCP 建连耗时,说明在不在线;系统指标拿不到。</summary>
    Reachability,

    /// <summary>协议上没有可采的东西(远程桌面、串口)。</summary>
    None,
}

/// <summary>一台可连的设备。</summary>
public sealed class DeviceRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";

    /// <summary>连接协议。旧的配置文件里没有这个字段,反序列化后就是默认的 SSH。</summary>
    public HostProtocol Protocol { get; set; } = HostProtocol.Ssh;

    /// <summary>串口波特率,只有 Protocol=Serial 时用。设备 Host 字段存的是 COM3 这种口名。</summary>
    public int BaudRate { get; set; } = 9600;

    /// <summary>SSH 私钥文件路径。留空就是纯密码认证;填了可只用公钥,也保留账户密码回退。</summary>
    public string KeyPath { get; set; } = "";

    /// <summary>界面上用于说明这台设备怎么认证。</summary>
    [JsonIgnore]
    public string AuthLabel => Protocol switch
    {
        HostProtocol.Serial => Loc.T("无"),
        HostProtocol.Telnet => Loc.T("密码"),
        HostProtocol.Vnc => Loc.T("密码"),
        HostProtocol.Rdp => Loc.T("账号 + 密码"),
        HostProtocol.TalosLink => Loc.T("协助码 + 验证码"),
        _ => string.IsNullOrWhiteSpace(KeyPath) ? Loc.T("密码") : Loc.T("公钥 + 密码"),
    };

    /// <summary>DPAPI 加密后的账户密码,只有当前用户能解开。</summary>
    public string? PasswordCipher { get; set; }

    public bool RememberPassword { get; set; } = true;

    /// <summary>私钥口令与账户密码分开保存;默认不持久化。</summary>
    public string? KeyPassphraseCipher { get; set; }

    public bool RememberKeyPassphrase { get; set; }

    /// <summary>TalosLink 的验证码,与协助码一起加密保存。</summary>
    public string? TalosVerifyCipher { get; set; }

    /// <summary>兼容旧 JSON;主机指纹始终校验,变化指纹只能人工确认后替换。</summary>
    public bool VerifyHostKey { get; set; } = true;

    /// <summary>TalosLink 连接权限:true = 仅观看,false = 远程操作。其他协议忽略。</summary>
    public bool TalosViewOnly { get; set; }

    /// <summary>分组名。空串就归默认分组,树形视图据此建层级。</summary>
    public string Group { get; set; } = "";

    /// <summary>
    /// 现在这个分组是机器自动归的(而不是用户拖进去的)。
    ///
    /// 识别器只整理没人认领的分组:空分组、或上一轮自己归的组。
    /// 用户一拖一分组,这里就落回 false,机器从此不再动它 ——
    /// 「无感整理」的底线是不打乱用户自己的文件夹。
    /// </summary>
    public bool GroupAuto { get; set; }

    /// <summary>连上之后自己认出来的设备类型。旧配置里没有,默认 Unknown(不归组)。</summary>
    public DeviceKind Kind { get; set; } = DeviceKind.Unknown;

    /// <summary>识别线索:发行版版本、厂商型号之类,只给人看,不参与连接。</summary>
    public string KindHint { get; set; } = "";

    /// <summary>最后一次认出来的时刻。null = 从没认过,下次连上会再认一次。</summary>
    public DateTime? KindDetectedAt { get; set; }

    /// <summary>类型名,列表与浮层用。</summary>
    [JsonIgnore]
    public string KindLabel => DeviceFingerprint.KindLabel(Kind);

    /// <summary>「网络设备 · Cisco IOS C2960X」这样的整行线索;还没认出来就是空串。</summary>
    [JsonIgnore]
    public string DetectedLabel => Kind == DeviceKind.Unknown
        ? KindHint
        : string.IsNullOrWhiteSpace(KindHint) ? KindLabel : $"{KindLabel} · {KindHint}";

    /// <summary>连路要经过的代理设置 Id。留空就是直连。</summary>
    public string ProxyId { get; set; } = "";

    /// <summary>备注。只用于本地展示,不参与连接。</summary>
    public string Note { get; set; } = "";

    /// <summary>最近一次成功连上的时间,列表排序与“最近连接”用它。</summary>
    public DateTime? LastConnectedAt { get; set; }

    [JsonIgnore]
    public string Target => Protocol == HostProtocol.TalosLink && string.IsNullOrWhiteSpace(Host)
        ? Loc.T("局域网发现")
        : string.IsNullOrWhiteSpace(User) ? Host : $"{User}@{Host}";

    /// <summary>界面上显示协议名用的短标签。</summary>
    [JsonIgnore]
    public string ProtocolName => Protocol switch
    {
        HostProtocol.Telnet => "Telnet",
        HostProtocol.Serial => Loc.T("串口"),
        HostProtocol.Vnc => "VNC",
        HostProtocol.Rdp => "RDP",
        HostProtocol.TalosLink => "TalosLink",
        _ => "SSH",
    };

    /// <summary>该协议的常用端口。串口没有端口概念,给 0。</summary>
    [JsonIgnore]
    public int DefaultPort => Protocol switch
    {
        HostProtocol.Telnet => 23,
        HostProtocol.Serial => 0,
        HostProtocol.Vnc => 5900,
        HostProtocol.Rdp => 3389,
        HostProtocol.TalosLink => 36971,
        _ => 22,
    };

    /// <summary>密码与指纹校验只对网络协议有意义;串口就是一根线,TalosLink 用协助码认证。</summary>
    [JsonIgnore]
    public bool UsesPassword => Protocol is not (HostProtocol.Serial or HostProtocol.TalosLink);

    /// <summary>
    /// 监控采样的深度。远程桌面没有 exec 通道,上去读负载本来就不可能;
    /// 串口的 Host 是 COM3,连「延迟」这个概念都没有。
    /// </summary>
    [JsonIgnore]
    public MonitorScope MonitorScope => Protocol switch
    {
        HostProtocol.Ssh => Hosts.MonitorScope.Metrics,
        HostProtocol.Telnet => Hosts.MonitorScope.Reachability,
        _ => Hosts.MonitorScope.None,
    };

    /// <summary>
    /// 这台设备能不能采。不能采的(远程桌面、串口)在监控页上整行不出现,
    /// 也不进「采集全部」的队列 —— 它们没有命令通道,采了也只有「—」。
    /// </summary>
    [JsonIgnore]
    public bool Monitorable => MonitorScope != Hosts.MonitorScope.None;

    /// <summary>
    /// 这台设备是否纳入监控。null = 没手动设过,按协议默认(SSH/Telnet 采);
    /// 能采的机器上勾一下就能覆盖。不能采的机器怎么设都不采。
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MonitorEnabled { get; set; }

    /// <summary>本轮采不采这台:协议上得采得动,而且人没把它移出监控。</summary>
    [JsonIgnore]
    public bool MonitorOn => Monitorable && (MonitorEnabled ?? true);

    // ---- RDP 会话选项(只对 Rdp 协议有意义,其余协议保存时归回默认) ----

    /// <summary>双向剪贴板(文本/文件/位图/HTML)。</summary>
    public bool RdpClipboard { get; set; } = true;

    /// <summary>磁盘重定向:把本机一个目录挂进远端 \\tsclient\ 下。</summary>
    public bool RdpDriveRedirect { get; set; }

    /// <summary>允许远端往重定向目录里写/删/改名。关掉就是只读挂载。</summary>
    public bool RdpDriveWritable { get; set; }

    /// <summary>声音重定向(rdpsnd):把远端声音拉到本机播放。</summary>
    public bool RdpAudio { get; set; }

    /// <summary>跳过 NLA,强制走纯 TLS 协商(老服务端/没有 CredSSP 的场景)。</summary>
    public bool RdpSkipNla { get; set; }

    /// <summary>
    /// RDP-UDP 传输(MS-RDPEMT):允许服务端把 drdynvc 切到基于 UDP 的可靠隧道。
    /// 默认关;只对支持 multitransport 且直连(非代理、主连接是 TLS)的服务端生效。
    /// </summary>
    public bool RdpUdpTransport { get; set; }

    /// <summary>
    /// 多显示器扩展:把会话桌面并排拆成两台虚拟显示器,经 CS_MONITOR 宣告给服务端。
    /// 默认关;服务端声明支持扩展客户端数据时才生效,否则退回单显示器。
    /// </summary>
    public bool RdpMultiMonitor { get; set; }

    /// <summary>串口重定向的本地端口名(如 COM3)。空 = 不开串口重定向。</summary>
    public string RdpSerialPort { get; set; } = "";

    /// <summary>
    /// 省带宽:建连时在 Client Info 里带上 performanceFlags(禁壁纸/整窗拖拽/菜单动画/主题)。
    /// 默认关 —— 保留壁纸与主题观感;链路差时再打开。
    /// </summary>
    public bool RdpBandwidthSaving { get; set; }

    /// <summary>建连超时(秒),1-300。</summary>
    public int RdpTimeoutSeconds { get; set; } = 15;

    /// <summary>
    /// 头像上的字:有名字取名字首字;没名字的 IPv4 主机取地址末段(所有 192.168.x.x 都取首字
    /// 会清一色「1」,看不出谁是谁);域名等其他主机取首字。
    /// </summary>
    [JsonIgnore]
    public string Initial
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Name))
                return FirstChar(Name);

            var host = Host?.Trim() ?? "";
            if (host.Length == 0 && Protocol == HostProtocol.TalosLink)
                return FirstChar(ProtocolName);
            if (IPAddress.TryParse(host, out var address)
                && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                return address.GetAddressBytes()[3].ToString(CultureInfo.InvariantCulture);

            return FirstChar(host);
        }
    }

    private static string FirstChar(string text)
    {
        var trimmed = text.TrimStart();
        return trimmed.Length > 0 ? trimmed[..1].ToUpperInvariant() : "?";
    }

    public DeviceRecord Clone() => (DeviceRecord)MemberwiseClone();
}

/// <summary>
/// 设备清单,落在 %APPDATA%\TalosDesk\devices.json。密码用 DPAPI 存,换机器或换用户
/// 都解不开,也不会跟着文件一起被拷走。
/// </summary>
public sealed class DeviceStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly List<DeviceRecord> _devices = new();

    public static DeviceStore Instance { get; } = new();

    public IReadOnlyList<DeviceRecord> Devices => _devices;

    public static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "TalosDesk", "devices.json");

    public void Load()
    {
        _devices.Clear();
        try
        {
            if (!File.Exists(FilePath))
                return;

            var list = JsonSerializer.Deserialize<List<DeviceRecord>>(File.ReadAllText(FilePath), JsonOptions);
            if (list is not null)
                _devices.AddRange(list);
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            AppLog.Write($"读取设备清单失败: {ex.Message}");
        }
    }

    public void Save()
    {
        try
        {
            var directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);

            // 先写临时文件再替换,避免写到一半断电把清单写废。
            var temp = FilePath + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_devices, JsonOptions), new UTF8Encoding(false));
            File.Move(temp, FilePath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"保存设备清单失败: {ex.Message}");
        }
    }

    public void Upsert(DeviceRecord record)
    {
        var index = _devices.FindIndex(d => d.Id == record.Id);
        if (index >= 0)
            _devices[index] = record;
        else
            _devices.Add(record);
        Save();
    }

    /// <summary>记一次成功连接。失败的不记,否则“最近连接”会失真。</summary>
    public void Touch(DeviceRecord record)
    {
        record.LastConnectedAt = DateTime.Now;
        Save();
    }

    public void MoveToGroup(DeviceRecord record, string group)
    {
        record.Group = group ?? "";
        // 人拖过了:这台从此归人管,识别器不再动它的分组。
        record.GroupAuto = false;
        Save();
    }

    /// <summary>已有分组名。树形视图与分组下拉都用它,不另存一份清单独自漂移。</summary>
    public IReadOnlyList<string> Groups => _devices
        .Select(d => d.Group)
        .Where(g => !string.IsNullOrWhiteSpace(g))
        .Distinct(StringComparer.CurrentCultureIgnoreCase)
        .OrderBy(g => g, StringComparer.CurrentCulture)
        .ToList();

    public void Remove(DeviceRecord record)
    {
        _devices.RemoveAll(d => d.Id == record.Id);
        Save();
    }

    public static string? ReadPassword(DeviceRecord record)
    {
        if (string.IsNullOrEmpty(record.PasswordCipher))
            return null;

        try
        {
            return SecretProtector.Unprotect(record.PasswordCipher);
        }
        catch (Exception ex)
        {
            AppLog.Write($"解密密码失败({record.Name}): {ex.Message}");
            return null;
        }
    }

    public static void WritePassword(DeviceRecord record, string password)
    {
        if (string.IsNullOrEmpty(password) || !record.RememberPassword)
        {
            record.PasswordCipher = null;
            return;
        }

        try
        {
            record.PasswordCipher = SecretProtector.Protect(password);
        }
        catch (Exception ex)
        {
            record.PasswordCipher = null;
            AppLog.Write($"加密密码失败({record.Name}): {ex.Message}");
        }
    }

    public static string? ReadTalosVerify(DeviceRecord record)
    {
        if (string.IsNullOrEmpty(record.TalosVerifyCipher))
            return null;

        try
        {
            return SecretProtector.Unprotect(record.TalosVerifyCipher);
        }
        catch (Exception ex)
        {
            AppLog.Write($"解密验证码失败({record.Name}): {ex.Message}");
            return null;
        }
    }

    public static void WriteTalosVerify(DeviceRecord record, string verifyCode)
    {
        if (string.IsNullOrEmpty(verifyCode))
        {
            record.TalosVerifyCipher = null;
            return;
        }

        try
        {
            record.TalosVerifyCipher = SecretProtector.Protect(verifyCode);
        }
        catch (Exception ex)
        {
            record.TalosVerifyCipher = null;
            AppLog.Write($"加密验证码失败({record.Name}): {ex.Message}");
        }
    }

    public static string? ReadKeyPassphrase(DeviceRecord record)
    {
        if (!record.RememberKeyPassphrase || string.IsNullOrEmpty(record.KeyPassphraseCipher))
            return null;

        try
        {
            return SecretProtector.Unprotect(record.KeyPassphraseCipher);
        }
        catch (Exception ex)
        {
            AppLog.Write($"解密私钥口令失败({record.Name}): {ex.Message}");
            return null;
        }
    }

    public static void WriteKeyPassphrase(DeviceRecord record, string? passphrase)
    {
        if (string.IsNullOrEmpty(passphrase) || !record.RememberKeyPassphrase)
        {
            record.KeyPassphraseCipher = null;
            return;
        }

        try
        {
            record.KeyPassphraseCipher = SecretProtector.Protect(passphrase);
        }
        catch (Exception ex)
        {
            record.KeyPassphraseCipher = null;
            AppLog.Write($"加密私钥口令失败({record.Name}): {ex.Message}");
        }
    }
}
