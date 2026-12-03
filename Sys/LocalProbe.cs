using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;

namespace TalosDesk.Sys;

/// <summary>
/// 本机基础信息。开机采一次就够:这些不会在运行中变。
/// 采不到的项留空串,由页面决定显示「—」还是整行不画,不编数。
/// </summary>
public sealed record LocalFacts(
    string Machine,
    string User,
    string Os,
    string Arch,
    string Cpu,
    int Cores,
    long RamTotal,
    long DiskTotal,
    string Runtime,
    IReadOnlyList<string> Addresses,
    TimeSpan Uptime,
    bool Elevated,
    string Note,
    // ---- 扩采:硬件、电源、屏幕、时区与网卡明细 ----
    int PhysicalCores,
    int CpuMhz,
    string SystemModel,
    string Board,
    string Bios,
    string Gpu,
    int ScreenWidth,
    int ScreenHeight,
    int Dpi,
    bool OnAc,
    bool HasBattery,
    int BatteryPercent,
    string Culture,
    string TimeZone,
    DateTime? InstalledAt,
    DateTime BootAt,
    IReadOnlyList<AdapterInfo> Adapters);

/// <summary>
/// 一块网卡的静态信息。速率、地址、网关、DNS 都是「此刻」的值,页面开时采一次。
/// </summary>
public sealed record AdapterInfo(
    string Name,
    string Description,
    string Kind,
    bool Up,
    long Speed,
    string Addresses,
    string Mac,
    string Gateway,
    string Dns);

/// <summary>一个卷(或分区)的占用与文件系统。</summary>
public sealed record VolumeStat(string Label, long Total, long Free, string Format, string Kind);

/// <summary>进程占的一份内存。只排得上号的才带名字,省得把几百行都搬上屏。</summary>
public sealed record ProcessStat(string Name, long WorkingSet);

/// <summary>进程占的一拍 CPU(已按核数归一,0~100)。</summary>
public sealed record ProcessCpuStat(string Name, double Percent);

/// <summary>
/// 一拍实时指标。CPU 与网络是两次采样之间的差分,其余是瞬时量。
/// </summary>
public sealed record LocalTick(
    double CpuPercent,
    long RamUsed,
    long RamAvailable,
    long RamTotal,
    long CommitUsed,
    long CommitLimit,
    long CacheBytes,
    uint Threads,
    uint Handles,
    IReadOnlyList<VolumeStat> Volumes,
    double NetDown,
    double NetUp,
    int ProcessCount,
    IReadOnlyList<ProcessStat> TopProcesses,
    IReadOnlyList<ProcessCpuStat> TopCpuProcesses,
    string Note);

/// <summary>
/// 本机采集。
///
/// 【只认 Windows】这是 WPF 程序所在的机器,不会出现别的系统;这里用到的
/// GetSystemTimes / GlobalMemoryStatusEx 从 Win7 起就有,不必为兼容性另找门路。
///
/// 【为什么不用 PerformanceCounter】那套计数器依赖 perflib 的注册表状态,
/// 在不少机器上已经损坏(打开就抛),而我们只要「总 CPU」这一个数 ——
/// GetSystemTimes 是内核直接给的累计值,差分即可,没有额外依赖。
/// 线程数、句柄数、缓存走 psapi 的 GetPerformanceInfo,同样是内核计数。
///
/// 【为什么不用 WMI】WMI 查询要起 COM + 几十个 provider,首帧会卡;
/// 整机型号、主板、BIOS、显卡这些只读一次的项,注册表里都有现成的。
///
/// 【取不到就空着】每一项都各自兜底:网卡枚举失败不影响 CPU,进程列表读不全也不影响内存。
/// </summary>
public sealed class LocalProbe
{
    private const int TopProcessCount = 6;

    private ulong _lastIdle;
    private ulong _lastKernel;
    private ulong _lastUser;
    private long _lastDown;
    private long _lastUp;
    private long _lastStamp;
    private bool _primed;

    // 进程 CPU 是两拍之差:上一次的累计处理器时间按 PID 记着。
    private Dictionary<int, TimeSpan> _lastCpuTimes = new();
    private long _lastCpuStamp;
    private bool _cpuBaseline;

    // 网卡列表缓存。GetAllNetworkInterfaces 要逐块网卡走一次 IOCTL:装了虚拟网卡、
    // 隧道与 NDIS 筛选器的机器能到二三十块,实测一次就要两百毫秒 —— 而这一页每秒采一拍,
    // 不能每秒重枚举一遍。30 秒重建:插拔网卡的延迟最多半分钟,对速率显示够用。
    private static readonly TimeSpan NicCacheTtl = TimeSpan.FromSeconds(30);
    private static readonly object NicLock = new();
    private static List<NetworkInterface>? _nicCache;
    private static long _nicCacheStamp;

    /// <summary>
    /// 开页面时先落一拍基线。不落的话第一秒的 CPU 没有可比的上一次,
    /// 只能显示 0%,看起来像采集坏了。进程 CPU 同理:离开页面再回来,基线作废。
    /// </summary>
    public void Prime()
    {
        var (idle, kernel, user) = ReadCpuTimes();
        var (down, up) = ReadNetBytes();

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;
        _lastDown = down;
        _lastUp = up;
        _lastStamp = Stopwatch.GetTimestamp();
        _primed = true;

        _lastCpuTimes.Clear();
        _cpuBaseline = false;
    }

    /// <summary>
    /// 采一拍。可以每秒调一次;不做锁 —— 调用方(页面)自己保证不重入。
    /// </summary>
    public LocalTick Next()
    {
        var stamp = Stopwatch.GetTimestamp();
        var (idle, kernel, user) = ReadCpuTimes();
        var (down, up) = ReadNetBytes();
        var memory = ReadMemory();
        var performance = ReadPerformance();

        var cpu = 0.0;
        var netDown = 0.0;
        var netUp = 0.0;

        if (_primed)
        {
            // kernel 时间里含 idle,所以「总时间 = kernel + user」,忙时 = 总时间 - idle。
            // 计数器理论上不会倒退;真倒退了(极端情况下系统时间被改)就当这一拍没数。
            if (kernel >= _lastKernel && user >= _lastUser && idle >= _lastIdle)
            {
                var total = (double)((kernel - _lastKernel) + (user - _lastUser));
                var idleSpan = (double)(idle - _lastIdle);
                if (total > 0)
                    cpu = Math.Clamp((total - idleSpan) * 100.0 / total, 0, 100);
            }

            var seconds = Stopwatch.GetElapsedTime(_lastStamp, stamp).TotalSeconds;
            if (seconds > 0.05)
            {
                netDown = Math.Max(0, down - _lastDown) / seconds;
                netUp = Math.Max(0, up - _lastUp) / seconds;
            }
        }

        _lastIdle = idle;
        _lastKernel = kernel;
        _lastUser = user;
        _lastDown = down;
        _lastUp = up;
        _lastStamp = stamp;
        _primed = true;

        var (processCount, topMemory, topCpu) = ReadProcesses();
        var note = memory.Total == 0 ? "内存读不到" : "";

        return new LocalTick(
            cpu,
            Math.Max(0, memory.Total - memory.Available),
            memory.Available,
            memory.Total,
            Math.Max(0, memory.CommitLimit - memory.CommitAvailable),
            memory.CommitLimit,
            performance.Cache,
            performance.Threads,
            performance.Handles,
            ReadVolumes(),
            netDown,
            netUp,
            processCount,
            topMemory,
            topCpu,
            note);
    }

    /// <summary>
    /// 基础信息。调用一次即可,内部全是注册表与静态 API,没有需要保持的采样状态。
    /// </summary>
    public static LocalFacts ReadFacts()
    {
        var note = "";
        var memory = ReadMemory();

        var os = ReadOsVersion();
        if (os.Length == 0)
        {
            os = RuntimeInformation.OSDescription;
            note = "版本号读不到";
        }

        var cpu = ReadCpuName();
        if (cpu.Length == 0)
        {
            cpu = "未知处理器";
            note = note.Length == 0 ? "处理器型号读不到" : note;
        }

        var volumes = ReadVolumes();
        long diskTotal = 0;
        foreach (var volume in volumes)
            diskTotal += volume.Total;

        // 网卡只枚举一次:概览上那排 IP 与下面的网卡明细同源,排两遍等于付两次账。
        var adapters = ReadAdapters();

        var uptime = TimeSpan.FromMilliseconds(Environment.TickCount64);
        var bootAt = DateTime.Now - uptime;
        var (onAc, hasBattery, batteryPercent) = ReadPower();
        var screen = ReadScreenMetrics();

        var model = $"{ReadRegistryString(BiosKey, "SystemManufacturer")} {ReadRegistryString(BiosKey, "SystemProductName")}".Trim();
        var board = $"{ReadRegistryString(BiosKey, "BaseBoardManufacturer")} {ReadRegistryString(BiosKey, "BaseBoardProduct")}".Trim();
        var bios = $"{ReadRegistryString(BiosKey, "BIOSVendor")} {ReadRegistryString(BiosKey, "BIOSVersion")}".Trim();

        return new LocalFacts(
            SafeMachineName(),
            SafeUserName(),
            os,
            $"{RuntimeInformation.OSArchitecture} / 进程 {RuntimeInformation.ProcessArchitecture}",
            cpu,
            Environment.ProcessorCount,
            memory.Total,
            diskTotal,
            RuntimeInformation.FrameworkDescription,
            AddressesOf(adapters),
            uptime,
            IsElevated(),
            note,
            ReadPhysicalCores(),
            ReadCpuMhz(),
            model,
            board,
            bios,
            ReadGpu(),
            screen.Width,
            screen.Height,
            ReadDpi(),
            onAc,
            hasBattery,
            batteryPercent,
            CultureInfo.CurrentCulture.Name,
            TimeZoneInfo.Local.DisplayName,
            ReadInstalledAt(),
            bootAt,
            adapters);
    }

    // ---- 系统版本、硬件型号 ----

    private const string BiosKey = @"HARDWARE\DESCRIPTION\System\BIOS";
    private const string CpuKey = @"HARDWARE\DESCRIPTION\System\CentralProcessor\0";

    /// <summary>
    /// 从注册表拼出版本号。ProductName 在部分 Win11 机器上仍写着「Windows 10」,
    /// 以构建号为准改回 11 —— 用户看到的应该是对的系统名。
    /// </summary>
    private static string ReadOsVersion()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine
                .OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (key is null)
                return "";

            var name = key.GetValue("ProductName") as string ?? "";
            var release = key.GetValue("DisplayVersion") as string ?? "";
            var build = key.GetValue("CurrentBuildNumber") as string ?? "";
            var revision = key.GetValue("UBR") is int ubr ? $".{ubr}" : "";

            if (name.Length == 0)
                return "";

            if (name.Contains("Windows 10", StringComparison.Ordinal)
                && int.TryParse(build, out var buildNo) && buildNo >= 22000)
            {
                name = name.Replace("Windows 10", "Windows 11", StringComparison.Ordinal);
            }

            var version = release.Length > 0 ? $" {release}" : "";
            var number = build.Length > 0 ? $" ({build}{revision})" : "";
            return $"{name}{version}{number}";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or System.IO.IOException)
        {
            return "";
        }
    }

    private static string ReadCpuName()
    {
        var name = ReadRegistryString(CpuKey, "ProcessorNameString");
        if (name.Length > 0)
            return name;

        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(CpuKey);
            return (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? "";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or System.IO.IOException)
        {
            return "";
        }
    }

    /// <summary>标称主频(MHz),注册表里的 ~MHz;睿频的实时频率不从这里来。</summary>
    private static int ReadCpuMhz() => ReadRegistryInt(CpuKey, "~MHz");

    /// <summary>操作系统安装时间:InstallDate 是 Unix 秒。</summary>
    private static DateTime? ReadInstalledAt()
    {
        var seconds = ReadRegistryInt(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion", "InstallDate");
        return seconds > 1_000_000_000
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).LocalDateTime
            : null;
    }

    private static string ReadRegistryString(string path, string name)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            return (key?.GetValue(name) as string)?.Trim() ?? "";
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or System.IO.IOException)
        {
            return "";
        }
    }

    private static int ReadRegistryInt(string path, string name)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path);
            return key?.GetValue(name) is int value ? value : 0;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or System.IO.IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// 显卡:显示适配器类下的子键(0000、0001…)各有一块,DriverDesc 是型号名。
    /// 远控/虚拟显示器驱动(IddDriver、Basic Display)会排在真卡前面,
    /// 所以有真卡时先把它们筛掉;一块机器插两张卡也只报前两块。
    /// </summary>
    private static string ReadGpu()
    {
        const string classKey = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";
        var names = new List<string>();
        var virtuals = new List<string>();
        try
        {
            using var root = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(classKey);
            if (root is null)
                return "";

            foreach (var sub in root.GetSubKeyNames())
            {
                if (!int.TryParse(sub, out _))
                    continue;

                using var key = root.OpenSubKey(sub);
                var desc = (key?.GetValue("DriverDesc") as string)?.Trim().TrimStart('\\') ?? "";
                if (desc.Length == 0)
                    continue;

                var target = IsVirtualDisplay(desc) ? virtuals : names;
                if (!target.Contains(desc))
                    target.Add(desc);
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException or System.IO.IOException)
        {
            return "";
        }

        var picked = names.Count > 0 ? names : virtuals;
        return string.Join(" · ", picked.Take(2));
    }

    private static bool IsVirtualDisplay(string description) =>
        description.Contains("Idd", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Remote", StringComparison.OrdinalIgnoreCase)
        || description.Contains("Mirror", StringComparison.OrdinalIgnoreCase);

    private static string SafeMachineName()
    {
        try
        {
            return Environment.MachineName;
        }
        catch (InvalidOperationException)
        {
            return "本机";
        }
    }

    private static string SafeUserName()
    {
        try
        {
            var domain = Environment.UserDomainName;
            var user = Environment.UserName;
            return domain.Length > 0 ? $"{domain}\\{user}" : user;
        }
        catch (InvalidOperationException)
        {
            return "未知用户";
        }
    }

    /// <summary>是否以管理员运行。只影响页面上的一个标签,取不到就当没有。</summary>
    public static bool IsElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.Security.SecurityException)
        {
            return false;
        }
    }

    /// <summary>
    /// 缓存的网卡列表。枚举一次就能问很多遍(地址、速率统计、明细),避免每拍重新走一遍 IOCTL。
    /// 并发调用只会多枚举一次,不会拿到半个列表。
    /// </summary>
    private static IReadOnlyList<NetworkInterface> NetInterfaces()
    {
        lock (NicLock)
        {
            var stamp = Stopwatch.GetTimestamp();
            if (_nicCache is { } cached && Stopwatch.GetElapsedTime(_nicCacheStamp, stamp) < NicCacheTtl)
                return cached;

            try
            {
                _nicCache = NetworkInterface.GetAllNetworkInterfaces().ToList();
            }
            catch (Exception ex) when (ex is NetworkInformationException
                or PlatformNotSupportedException or InvalidOperationException)
            {
                // 枚举失败就退回上一份缓存:没有网卡数据总比整页报错强。
                _nicCache ??= new List<NetworkInterface>();
            }

            _nicCacheStamp = stamp;
            return _nicCache;
        }
    }

    /// <summary>概览上那一排 IP:只取在用的真网卡,最多三个。</summary>
    private static IReadOnlyList<string> AddressesOf(IReadOnlyList<AdapterInfo> adapters)
    {
        var list = new List<string>(3);
        foreach (var adapter in adapters)
        {
            if (!adapter.Up)
                continue;

            foreach (var text in adapter.Addresses.Split(" · ", StringSplitOptions.RemoveEmptyEntries))
            {
                if (list.Contains(text))
                    continue;

                list.Add(text);
                if (list.Count >= 3)
                    return list;
            }
        }

        return list;
    }

    /// <summary>网卡明细:真网卡排前面,虚拟的排后面,没插线的排在最后。</summary>
    private static IReadOnlyList<AdapterInfo> ReadAdapters()
    {
        var list = new List<AdapterInfo>();
        try
        {
            foreach (var nic in NetInterfaces())
            {
                if (!IsRealAdapter(nic))
                    continue;

                var properties = nic.GetIPProperties();
                var addresses = properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => a.Address.ToString())
                    .Where(a => !a.StartsWith("169.254.", StringComparison.Ordinal))
                    .ToList();

                var gateway = properties.GatewayAddresses
                    .Where(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(g => g.Address.ToString())
                    .FirstOrDefault() ?? "";

                var dns = string.Join(", ", properties.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                    .Select(d => d.ToString()));

                list.Add(new AdapterInfo(
                    nic.Name,
                    nic.Description,
                    AdapterKind(nic),
                    nic.OperationalStatus == OperationalStatus.Up,
                    nic.Speed,
                    string.Join(" · ", addresses),
                    FormatMac(nic.GetPhysicalAddress()),
                    gateway,
                    dns));
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException
            or PlatformNotSupportedException or InvalidOperationException)
        {
            // 枚举失败就当没有网卡明细,页面显示「没有可读的网卡」。
        }

        return list
            .OrderByDescending(a => a.Up)
            .ThenBy(a => a.Kind == "虚拟" ? 1 : 0)
            .ThenBy(a => a.Name, StringComparer.CurrentCulture)
            .ToList();
    }

    /// <summary>
    /// 伪适配器的关键特征。分三类:
    /// 1) 系统隧道/调试/环回:WAN Miniport、KM-TEST、Teredo/6to4;
    /// 2) NDIS 轻量筛选器与协议驱动:它们只是绑在真网卡上的「过滤器」,
    ///    描述形如「Realtek ... -QoS Packet Scheduler-0000」「...-WFP 802.3 MAC Layer
    ///    LightWeight Filter-0000」,一台机器能因此多出二三十条;
    /// 3) 系统自带虚拟热点/直连网卡:没有可展示的地址。
    /// 不排 VMware/VirtualBox/Hyper-V —— 那是用户自己装的,算虚拟网卡但要看得到。
    /// </summary>
    private static readonly string[] PseudoAdapterKeywords =
    {
        "WAN Miniport",
        "Kernel Debug",
        "Pseudo-Interface",
        "Loopback",
        "环回",
        "Packet Scheduler",
        "Packet Driver",
        "LightWeight Filter",
        "Native MAC Layer",
        "WFP",
        "QoS Packet",
        "Filter Driver",
        "NDIS",
        "Wi-Fi Direct",
        "Hosted Network",
    };

    /// <summary>
    /// 是否一块值得展示的网卡。本机页与网络设置页共用同一套过滤:
    /// 管理页也不该把 NDIS 筛选器当成一块可以启停的网卡。
    /// </summary>
    internal static bool IsRealAdapter(NetworkInterface nic)
    {
        if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return false;
        if (nic.OperationalStatus == OperationalStatus.NotPresent)
            return false;
        if (nic.GetPhysicalAddress().GetAddressBytes().Length == 0)
            return false;

        var description = nic.Description;
        foreach (var keyword in PseudoAdapterKeywords)
        {
            if (description.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return false;
        }

        return true;
    }

    private static string AdapterKind(NetworkInterface nic)
    {
        var description = nic.Description;
        if (description.Contains("Virtual", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || description.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || description.Contains("TAP-", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Loopback", StringComparison.OrdinalIgnoreCase))
        {
            return "虚拟";
        }

        return nic.NetworkInterfaceType switch
        {
            NetworkInterfaceType.Wireless80211 => "Wi-Fi",
            NetworkInterfaceType.Ethernet
                or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetT
                or NetworkInterfaceType.FastEthernetFx => "以太网",
            _ => "其它",
        };
    }

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 0 ? "" : string.Join("-", bytes.Select(b => b.ToString("X2")));
    }

    // ---- 实时量 ----

    /// <summary>
    /// 卷占用。固定盘与可移动盘都算;光驱、未就绪的卷不看。
    ///
    /// 【先判类型再问就绪】IsReady 会去摸这块盘:网映盘一旦掉线,这一问能挂上好几秒 ——
    /// 采集是每秒一拍,挂一次就把整页拖停。DriveType 只查挂载表,不碰远端,先问它。
    /// 网映盘因此直接跳过:那块的剩余空间也说明不了本机磁盘。
    /// </summary>
    private static IReadOnlyList<VolumeStat> ReadVolumes()
    {
        var list = new List<VolumeStat>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (drive.DriveType is not (DriveType.Fixed or DriveType.Removable))
                        continue;
                    if (!drive.IsReady)
                        continue;

                    var kind = drive.DriveType == DriveType.Removable ? "可移动" : "";

                    list.Add(new VolumeStat(
                        drive.Name.TrimEnd('\\'),
                        drive.TotalSize,
                        drive.AvailableFreeSpace,
                        SafeDriveFormat(drive),
                        kind));
                }
                catch (Exception ex) when (ex is UnauthorizedAccessException
                    or System.IO.IOException or InvalidOperationException)
                {
                    // 单个卷读不到就跳过,后面的卷继续。
                }
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            return list;
        }

        return list;
    }

    private static string SafeDriveFormat(DriveInfo drive)
    {
        try
        {
            return drive.DriveFormat;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException
            or System.IO.IOException or InvalidOperationException)
        {
            return "";
        }
    }

    /// <summary>
    /// 进程两榜:内存占用前几 + 这一拍 CPU 前几。
    /// CPU 用累计处理器时间的差除以间隔与核数,没有基线时这一项留空(下一页就有)。
    /// </summary>
    private (int Count, IReadOnlyList<ProcessStat> TopMemory, IReadOnlyList<ProcessCpuStat> TopCpu) ReadProcesses()
    {
        Process[] all;
        try
        {
            all = Process.GetProcesses();
        }
        catch (InvalidOperationException)
        {
            return (0, Array.Empty<ProcessStat>(), Array.Empty<ProcessCpuStat>());
        }

        var stamp = Stopwatch.GetTimestamp();
        var elapsed = _cpuBaseline ? Stopwatch.GetElapsedTime(_lastCpuStamp, stamp).TotalSeconds : 0;
        var cores = Math.Max(1, Environment.ProcessorCount);

        var memory = new List<ProcessStat>(all.Length);
        var cpu = new List<ProcessCpuStat>(all.Length);
        var current = new Dictionary<int, TimeSpan>(all.Length);

        foreach (var process in all)
        {
            try
            {
                var cpuTime = process.TotalProcessorTime;
                current[process.Id] = cpuTime;

                // 0.2 秒以下的间隔噪声太大,这一拍不算 CPU。
                if (elapsed > 0.2 && _lastCpuTimes.TryGetValue(process.Id, out var previous)
                    && cpuTime >= previous)
                {
                    var percent = (cpuTime - previous).TotalSeconds / elapsed / cores * 100.0;
                    cpu.Add(new ProcessCpuStat(process.ProcessName, Math.Clamp(percent, 0, 100)));
                }

                memory.Add(new ProcessStat(process.ProcessName, process.WorkingSet64));
            }
            catch (Exception ex) when (ex is InvalidOperationException
                or System.ComponentModel.Win32Exception or NotSupportedException)
            {
                // 进程刚退出或受保护:少一行名字,不影响总数。
            }
            finally
            {
                process.Dispose();
            }
        }

        _lastCpuTimes = current;
        _lastCpuStamp = stamp;
        _cpuBaseline = true;

        memory.Sort(static (a, b) => b.WorkingSet.CompareTo(a.WorkingSet));
        cpu.Sort(static (a, b) => b.Percent.CompareTo(a.Percent));

        // 0.1% 以下的不算「大户」,列表里塞一排 0% 没有意义。
        cpu.RemoveAll(p => p.Percent < 0.1);

        var topMemory = memory.Count <= TopProcessCount ? memory : memory.GetRange(0, TopProcessCount);
        var topCpu = cpu.Count <= TopProcessCount ? cpu : cpu.GetRange(0, TopProcessCount);
        return (all.Length, topMemory, topCpu);
    }

    private static (ulong Idle, ulong Kernel, ulong User) ReadCpuTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return (0, 0, 0);
        return (idle.Value, kernel.Value, user.Value);
    }

    /// <summary>所有起来的上网口上累计收发字节。速率由两次调用的差除以时间得到。</summary>
    private static (long Down, long Up) ReadNetBytes()
    {
        long down = 0;
        long up = 0;

        // 走缓存的网卡列表:统计数只在这一秒里变,枚举结果没必要每秒重来。
        foreach (var nic in NetInterfaces())
        {
            try
            {
                if (nic.OperationalStatus != OperationalStatus.Up
                    || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                var stats = nic.GetIPStatistics();
                down += stats.BytesReceived;
                up += stats.BytesSent;
            }
            catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
            {
                // 某个网口掉线时统计会失败:跳过它。
            }
        }

        return (down, up);
    }

    /// <summary>线程、句柄、系统缓存:psapi 的内核计数,一次调用全拿到。</summary>
    private static (uint Threads, uint Handles, long Cache) ReadPerformance()
    {
        var info = new PerformanceInfo { Size = (uint)Marshal.SizeOf<PerformanceInfo>() };
        if (!GetPerformanceInfo(ref info, info.Size))
            return (0, 0, 0);

        var cache = info.SystemCache == IntPtr.Zero
            ? 0
            : (long)info.SystemCache * (long)info.PageSize;
        return (info.ThreadCount, info.HandleCount, cache);
    }

    /// <summary>物理核数:按关系 ProcessorCore 数条目;逻辑核用 Environment.ProcessorCount。</summary>
    private static int ReadPhysicalCores()
    {
        const int relationProcessorCore = 0;
        uint length = 0;

        // 第一次调用带空缓冲区必定返回 false(ERROR_INSUFFICIENT_BUFFER),
        // 它只负责把需要的长度写回 length —— 不能拿返回值当失败判断。
        GetLogicalProcessorInformationEx(relationProcessorCore, IntPtr.Zero, ref length);
        if (length == 0)
            return 0;

        var buffer = Marshal.AllocHGlobal((int)length);
        try
        {
            if (!GetLogicalProcessorInformationEx(relationProcessorCore, buffer, ref length))
                return 0;

            var cores = 0;
            var offset = 0;
            while (offset + 8 <= length)
            {
                var relationship = Marshal.ReadInt32(buffer, offset);
                var size = (uint)Marshal.ReadInt32(buffer, offset + 4);
                if (size < 8)
                    break;

                if (relationship == relationProcessorCore)
                    cores++;
                offset += (int)size;
            }

            return cores;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    /// <summary>电源:台式机没有电池,只看交流状态;笔记本再带一个电量。</summary>
    private static (bool OnAc, bool HasBattery, int Percent) ReadPower()
    {
        if (!GetSystemPowerStatus(out var status))
            return (true, false, -1);

        var onAc = status.ACLineStatus == 1;
        var hasBattery = status.BatteryFlag is not (128 or 255);
        var percent = status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : -1;
        return (onAc, hasBattery, hasBattery ? percent : -1);
    }

    private static (int Width, int Height) ReadScreenMetrics()
    {
        var width = GetSystemMetrics(0);
        var height = GetSystemMetrics(1);
        return (Math.Max(0, width), Math.Max(0, height));
    }

    /// <summary>系统 DPI(Win10 1607+);老系统上没有这个导出,按 96 算。</summary>
    private static int ReadDpi()
    {
        try
        {
            var dpi = GetDpiForSystem();
            return dpi >= 48 ? (int)dpi : 96;
        }
        catch (Exception ex) when (ex is EntryPointNotFoundException or DllNotFoundException)
        {
            return 96;
        }
    }

    // ---- 原生 ----

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileTime
    {
        public uint Low;
        public uint High;

        public readonly ulong Value => ((ulong)High << 32) | Low;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length;
        public uint Load;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PerformanceInfo
    {
        public uint Size;
        public IntPtr CommitTotal;
        public IntPtr CommitLimit;
        public IntPtr CommitPeak;
        public IntPtr PhysicalTotal;
        public IntPtr PhysicalAvailable;
        public IntPtr SystemCache;
        public IntPtr KernelTotal;
        public IntPtr KernelPaged;
        public IntPtr KernelNonpaged;
        public IntPtr PageSize;
        public uint HandleCount;
        public uint ProcessCount;
        public uint ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    private static (long Total, long Available, long CommitLimit, long CommitAvailable) ReadMemory()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref status))
            return (0, 0, 0, 0);

        return ((long)status.TotalPhys, (long)status.AvailPhys,
            (long)status.TotalPageFile, (long)status.AvailPageFile);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemTimes(out NativeFileTime idle, out NativeFileTime kernel, out NativeFileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetPerformanceInfo(ref PerformanceInfo info, uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();
}
