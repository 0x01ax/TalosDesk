using System.IO;
using System.Runtime.InteropServices;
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
        HostProtocol.Serial => "无",
        HostProtocol.Telnet => "密码",
        HostProtocol.Vnc => "密码",
        HostProtocol.Rdp => "账号 + 密码",
        _ => string.IsNullOrWhiteSpace(KeyPath) ? "密码" : "公钥 + 密码",
    };

    /// <summary>DPAPI 加密后的账户密码,只有当前用户能解开。</summary>
    public string? PasswordCipher { get; set; }

    public bool RememberPassword { get; set; } = true;

    /// <summary>私钥口令与账户密码分开保存;默认不持久化。</summary>
    public string? KeyPassphraseCipher { get; set; }

    public bool RememberKeyPassphrase { get; set; }

    /// <summary>兼容旧 JSON;主机指纹始终校验,变化指纹只能人工确认后替换。</summary>
    public bool VerifyHostKey { get; set; } = true;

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
    public string Target => string.IsNullOrWhiteSpace(User) ? Host : $"{User}@{Host}";

    /// <summary>界面上显示协议名用的短标签。</summary>
    [JsonIgnore]
    public string ProtocolName => Protocol switch
    {
        HostProtocol.Telnet => "Telnet",
        HostProtocol.Serial => "串口",
        HostProtocol.Vnc => "VNC",
        HostProtocol.Rdp => "RDP",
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
        _ => 22,
    };

    /// <summary>密码与指纹校验只对网络协议有意义;串口就是一根线。</summary>
    [JsonIgnore]
    public bool UsesPassword => Protocol != HostProtocol.Serial;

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

    /// <summary>卡片头像上的那个字母:没名字就取主机名首字母。</summary>
    [JsonIgnore]
    public string Initial
    {
        get
        {
            var name = (string.IsNullOrWhiteSpace(Name) ? Host : Name).TrimStart();
            return name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        }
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

/// <summary>DPAPI 的薄封装:crypt32 直接调,省掉一个额外依赖。</summary>
internal static class SecretProtector
{
    private const int UiForbidden = 0x1;

    public static string Protect(string text)
    {
        var data = Encoding.UTF8.GetBytes(text);
        var input = ToBlob(data);
        try
        {
            if (!CryptProtectData(ref input, "TalosDesk", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                return Convert.ToBase64String(FromBlob(output));
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    public static string Unprotect(string cipher)
    {
        var data = Convert.FromBase64String(cipher);
        var input = ToBlob(data);
        try
        {
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, UiForbidden, out var output))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());

            try
            {
                return Encoding.UTF8.GetString(FromBlob(output));
            }
            finally
            {
                LocalFree(output.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(input.pbData);
        }
    }

    private static DataBlob ToBlob(byte[] data)
    {
        var blob = new DataBlob { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
        Marshal.Copy(data, 0, blob.pbData, data.Length);
        return blob;
    }

    private static byte[] FromBlob(DataBlob blob)
    {
        var result = new byte[blob.cbData];
        Marshal.Copy(blob.pbData, result, 0, blob.cbData);
        return result;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(ref DataBlob input, string? description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(ref DataBlob input, IntPtr description, IntPtr entropy,
        IntPtr reserved, IntPtr prompt, int flags, out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}
