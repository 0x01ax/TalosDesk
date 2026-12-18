using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;

namespace TalosDesk.Sys;

/// <summary>
/// Linux 版本机采集:数据全部来自 /proc 与 /sys,拿不到的项留空/给原因,不编数。
///
/// 【与 Windows 版的差别】
/// - CPU 总占用:读 /proc/stat 的累计值差分(对应 Windows 的 GetSystemTimes)。
/// - 内存:读 /proc/meminfo(MemAvailable 缺失的老内核退回 Free+Buffers+Cached)。
/// - 进程:遍历 /proc/&lt;pid&gt;/stat,CPU 是两拍 utime+stime 之差(按核数归一)。
/// - 没有全局「句柄数」口径,Handles 恒为 0;屏幕/DPI 需要图形会话才能问,
///   后台进程拿不到,留 0 让页面显示「—」。
/// </summary>
public sealed class LocalProbe
{
    private const int TopProcessCount = 6;

    private ulong _lastBusy;
    private ulong _lastTotal;
    private long _lastDown;
    private long _lastUp;
    private long _lastStamp;
    private bool _primed;

    // 进程 CPU 是两拍之差:上一次的累计 jiffies 按 PID 记着。
    private Dictionary<int, ulong> _lastProcTicks = new();
    private bool _procBaseline;

    private static readonly long ClkTck = ReadClkTck();

    /// <summary>开页面时先落一拍基线:不落的话第一拍 CPU 与网络没有可比的上一次。</summary>
    public void Prime()
    {
        var (busy, total) = ReadCpuTimes();
        var (down, up) = ReadNetBytes();

        _lastBusy = busy;
        _lastTotal = total;
        _lastDown = down;
        _lastUp = up;
        _lastStamp = Stopwatch.GetTimestamp();
        _primed = true;

        _lastProcTicks.Clear();
        _procBaseline = false;
    }

    /// <summary>采一拍。可以每秒调一次;不做锁 —— 调用方自己保证不重入。</summary>
    public LocalTick Next()
    {
        var stamp = Stopwatch.GetTimestamp();
        var (busy, total) = ReadCpuTimes();
        var (down, up) = ReadNetBytes();
        var memory = ReadMemory();

        var cpu = 0.0;
        var netDown = 0.0;
        var netUp = 0.0;

        if (_primed)
        {
            if (total >= _lastTotal && busy >= _lastBusy)
            {
                var totalDelta = (double)(total - _lastTotal);
                if (totalDelta > 0)
                    cpu = Math.Clamp((busy - _lastBusy) * 100.0 / totalDelta, 0, 100);
            }

            var seconds = Stopwatch.GetElapsedTime(_lastStamp, stamp).TotalSeconds;
            if (seconds > 0.05)
            {
                netDown = Math.Max(0, down - _lastDown) / seconds;
                netUp = Math.Max(0, up - _lastUp) / seconds;
            }
        }

        var elapsed = Stopwatch.GetElapsedTime(_lastStamp, stamp);

        _lastBusy = busy;
        _lastTotal = total;
        _lastDown = down;
        _lastUp = up;
        _lastStamp = stamp;
        _primed = true;

        var (processCount, topMemory, topCpu) = ReadProcesses(elapsed);
        var note = memory.Total == 0 ? "内存读不到" : "";

        return new LocalTick(
            cpu,
            Math.Max(0, memory.Total - memory.Available),
            memory.Available,
            memory.Total,
            memory.CommitUsed,
            memory.CommitLimit,
            memory.Cache,
            ReadThreadCount(),
            Handles: 0,
            ReadVolumes(),
            netDown,
            netUp,
            processCount,
            topMemory,
            topCpu,
            note);
    }

    /// <summary>基础信息。调用一次即可,只读 /proc /sys,没有需要保持的采样状态。</summary>
    public static LocalFacts ReadFacts()
    {
        var note = "";
        var memory = ReadMemory();

        var os = ReadOsName();
        if (os.Length == 0)
            os = RuntimeInformation.OSDescription;

        var cpu = ReadCpuName();
        if (cpu.Length == 0)
        {
            cpu = "未知处理器";
            note = "处理器型号读不到";
        }

        var volumes = ReadVolumes();
        long diskTotal = 0;
        foreach (var volume in volumes)
            diskTotal += volume.Total;

        var adapters = new List<AdapterInfo>();
        var addresses = ReadAdapters(adapters);

        var uptime = ReadUptime();
        var bootAt = DateTime.Now - uptime;
        var (onAc, hasBattery, batteryPercent) = ReadPower();
        var (physicalCores, cpuMhz) = ReadCpuDetails(Environment.ProcessorCount);

        var systemModel = JoinNonEmpty(ReadDmi("sys_vendor"), ReadDmi("product_name"));
        if (systemModel.Length == 0)
            systemModel = JoinNonEmpty(ReadDmi("product_name"), ReadDmi("product_version"));

        return new LocalFacts(
            ReadMachineName(),
            SafeUserName(),
            os,
            $"{RuntimeInformation.OSArchitecture} / 进程 {RuntimeInformation.ProcessArchitecture}",
            cpu,
            Environment.ProcessorCount,
            memory.Total,
            diskTotal,
            RuntimeInformation.FrameworkDescription,
            addresses,
            uptime,
            IsElevated(),
            note,
            physicalCores,
            cpuMhz,
            systemModel,
            JoinNonEmpty(ReadDmi("board_vendor"), ReadDmi("board_name")),
            JoinNonEmpty(ReadDmi("bios_vendor"), ReadDmi("bios_version")),
            ReadGpu(),
            ScreenWidth: 0,
            ScreenHeight: 0,
            Dpi: 0,
            onAc,
            hasBattery,
            batteryPercent,
            CultureInfo.CurrentCulture.Name,
            TimeZoneInfo.Local.DisplayName,
            InstalledAt: null,
            bootAt,
            adapters);
    }

    /// <summary>root 视为管理员:改系统文件、装包这些都要它。</summary>
    public static bool IsElevated()
    {
        try
        {
            return geteuid() == 0;
        }
        catch
        {
            return false;
        }
    }

    // ---- CPU / 网络 ----

    private static (ulong Busy, ulong Total) ReadCpuTimes()
    {
        try
        {
            foreach (var raw in File.ReadLines("/proc/stat"))
            {
                if (!raw.StartsWith("cpu ", StringComparison.Ordinal))
                    continue;

                var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                // parts[0]=cpu, 1=user 2=nice 3=system 4=idle 5=iowait 6=irq 7=softirq 8=steal
                ulong Get(int index) =>
                    index < parts.Length && ulong.TryParse(parts[index], out var value) ? value : 0;

                // iowait 算闲(等 IO 的核没在干活);guest 已计在 user 里,不再重复加。
                var idle = Get(4) + Get(5);
                var total = Get(1) + Get(2) + Get(3) + Get(4) + Get(5) + Get(6) + Get(7) + Get(8);
                return (total - Math.Min(total, idle), total);
            }
        }
        catch
        {
            // 读不到就当这一拍没数。
        }

        return (0, 0);
    }

    private static (long Down, long Up) ReadNetBytes()
    {
        long down = 0;
        long up = 0;
        try
        {
            foreach (var raw in File.ReadLines("/proc/net/dev"))
            {
                var colon = raw.IndexOf(':');
                if (colon <= 0)
                    continue;

                var name = raw[..colon].Trim();
                if (name.Length == 0 || name == "lo")
                    continue;

                var parts = raw[(colon + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 16)
                    continue;

                if (long.TryParse(parts[0], out var rx))
                    down += rx;
                if (long.TryParse(parts[8], out var tx))
                    up += tx;
            }
        }
        catch
        {
            // 同上:读不到回 0。
        }

        return (down, up);
    }

    // ---- 内存 ----

    private readonly record struct MemoryInfo(
        long Total,
        long Available,
        long Cache,
        long CommitUsed,
        long CommitLimit);

    private static MemoryInfo ReadMemory()
    {
        long total = 0, free = 0, buffers = 0, cached = 0, sReclaimable = 0, shmem = 0;
        long swapTotal = 0, swapFree = 0, commitLimit = 0, committedAs = 0;
        var available = 0L;
        var hasAvailable = false;

        foreach (var raw in ReadTextFile("/proc/meminfo").Split('\n'))
        {
            var line = raw.Trim();
            var colon = line.IndexOf(':');
            if (colon <= 0)
                continue;

            var value = ParseFirstNumberBytes(line[(colon + 1)..]);
            switch (line[..colon])
            {
                case "MemTotal":
                    total = value;
                    break;
                case "MemAvailable":
                    available = value;
                    hasAvailable = true;
                    break;
                case "MemFree":
                    free = value;
                    break;
                case "Buffers":
                    buffers = value;
                    break;
                case "Cached":
                    cached = value;
                    break;
                case "SReclaimable":
                    sReclaimable = value;
                    break;
                case "Shmem":
                    shmem = value;
                    break;
                case "SwapTotal":
                    swapTotal = value;
                    break;
                case "SwapFree":
                    swapFree = value;
                    break;
                case "CommitLimit":
                    commitLimit = value;
                    break;
                case "Committed_AS":
                    committedAs = value;
                    break;
            }
        }

        if (total <= 0)
            return new MemoryInfo(0, 0, 0, 0, 0);

        // 老内核(3.14 之前)没有 MemAvailable,用 Free + Buffers + Cached 估。
        if (!hasAvailable)
            available = free + buffers + cached + sReclaimable;

        available = Math.Clamp(available, 0, total);
        var cache = Math.Max(0, buffers + cached + sReclaimable - shmem);

        // 提交内存:内核给了 CommitLimit / Committed_AS 就用它们的原值;
        // 没开 overcommit 记账的老配置没有这两行,退回「已用内存 + 已用 Swap」。
        if (commitLimit <= 0)
            commitLimit = total + swapTotal;
        if (committedAs <= 0)
            committedAs = Math.Max(0, total - available) + Math.Max(0, swapTotal - swapFree);

        return new MemoryInfo(total, available, cache, Math.Min(committedAs, commitLimit), commitLimit);
    }

    /// <summary>/proc/meminfo 的值以 kB 记,换成字节;同一行混着 "1234 kB" 这样的尾巴。</summary>
    private static long ParseFirstNumberBytes(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var kb))
            return 0;
        return kb * 1024;
    }

    // ---- 卷 ----

    private static IReadOnlyList<VolumeStat> ReadVolumes()
    {
        var list = new List<VolumeStat>();
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady)
                        continue;

                    var root = drive.RootDirectory.FullName;
                    if (IsPseudoMount(root) || drive.TotalSize <= 0)
                        continue;

                    var mountPoint = root == "/" ? "/" : root.TrimEnd('/');
                    var label = string.IsNullOrWhiteSpace(drive.VolumeLabel) ? mountPoint : drive.VolumeLabel;

                    var format = "";
                    try
                    {
                        format = drive.DriveFormat;
                    }
                    catch
                    {
                        // 个别挂载点问不到文件系统类型,留空。
                    }

                    var kind = drive.DriveType switch
                    {
                        DriveType.Removable => "可移动",
                        DriveType.Network => "网络",
                        DriveType.CDRom => "光盘",
                        _ => "本地",
                    };

                    list.Add(new VolumeStat(label, drive.TotalSize, drive.AvailableFreeSpace, format, kind));
                }
                catch
                {
                    // 单个挂载点读不到不影响其他。
                }
            }
        }
        catch
        {
            // 枚举失败回空表,页面显示「没有可读的卷」。
        }

        return list;
    }

    private static bool IsPseudoMount(string root) =>
        root.StartsWith("/proc", StringComparison.Ordinal)
        || root.StartsWith("/sys", StringComparison.Ordinal)
        || root.StartsWith("/dev", StringComparison.Ordinal)
        || root.StartsWith("/run", StringComparison.Ordinal)
        || root.StartsWith("/snap", StringComparison.Ordinal);

    // ---- 进程 ----

    private (int Count, IReadOnlyList<ProcessStat> TopMemory, IReadOnlyList<ProcessCpuStat> TopCpu)
        ReadProcesses(TimeSpan elapsed)
    {
        var count = 0;
        var memory = new List<ProcessStat>();
        var cpu = new List<ProcessCpuStat>();
        var current = new Dictionary<int, ulong>();
        var cores = Math.Max(1, Environment.ProcessorCount);
        var seconds = elapsed.TotalSeconds;
        var canRate = _procBaseline && seconds > 0.05;

        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                var name = Path.GetFileName(dir);
                if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var pid))
                    continue;

                if (!TryReadProcess(dir, out var processName, out var rssBytes, out var ticks))
                    continue;

                count++;
                current[pid] = ticks;

                if (rssBytes > 0)
                    memory.Add(new ProcessStat(processName, rssBytes));

                if (canRate && _lastProcTicks.TryGetValue(pid, out var previous) && ticks > previous)
                {
                    var percent = (ticks - previous) / (seconds * ClkTck * cores) * 100.0;
                    if (percent > 0.05)
                        cpu.Add(new ProcessCpuStat(processName, Math.Clamp(percent, 0, 100)));
                }
            }
        }
        catch
        {
            // 遍历 /proc 中途失败:已采到的照常给。
        }

        _lastProcTicks = current;
        _procBaseline = true;

        var topMemory = memory
            .OrderByDescending(p => p.WorkingSet)
            .Take(TopProcessCount)
            .ToList();

        var topCpu = cpu
            .OrderByDescending(p => p.Percent)
            .Take(TopProcessCount)
            .ToList();

        return (count, topMemory, topCpu);
    }

    /// <summary>
    /// 读 /proc/&lt;pid&gt;/stat。comm 里可能有空格和括号,所以从第一个 '(' 到最后一个 ')' 取名字,
    /// 后面的字段才按空格切。
    /// </summary>
    private static bool TryReadProcess(string dir, out string name, out long rssBytes, out ulong ticks)
    {
        name = "";
        rssBytes = 0;
        ticks = 0;

        var text = ReadTextFile(Path.Combine(dir, "stat"));
        if (text.Length == 0)
            return false;

        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        if (open < 0 || close <= open)
            return false;

        name = text.Substring(open + 1, close - open - 1);
        var rest = text[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);

        // rest[0] 是第 3 个字段(state):utime=字段14 → rest[11],stime=字段15 → rest[12],
        // rss(页数)=字段24 → rest[21]。
        if (rest.Length < 22)
            return false;

        ticks = ParseUlong(rest[11]) + ParseUlong(rest[12]);
        if (long.TryParse(rest[21], NumberStyles.None, CultureInfo.InvariantCulture, out var pages) && pages > 0)
            rssBytes = pages * Environment.SystemPageSize;

        return true;
    }

    private static ulong ParseUlong(string text) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : 0;

    /// <summary>系统线程总数:/proc/loadavg 第四列 "running/total" 的 total。</summary>
    private static uint ReadThreadCount()
    {
        try
        {
            var parts = ReadTextFile("/proc/loadavg").Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4)
            {
                var slash = parts[3].IndexOf('/');
                if (slash > 0 && uint.TryParse(parts[3][(slash + 1)..], NumberStyles.None,
                        CultureInfo.InvariantCulture, out var total))
                    return total;
            }
        }
        catch
        {
            // 读不到就 0。
        }

        return 0;
    }

    private static long ReadClkTck()
    {
        try
        {
            var value = sysconf(2); // _SC_CLK_TCK = 2
            return value > 0 ? value : 100;
        }
        catch
        {
            return 100;
        }
    }

    // ---- 基础信息 ----

    private static string ReadOsName()
    {
        foreach (var raw in ReadTextFile("/etc/os-release").Split('\n'))
        {
            if (raw.StartsWith("PRETTY_NAME=", StringComparison.Ordinal))
                return raw["PRETTY_NAME=".Length..].Trim().Trim('"');
        }

        return "";
    }

    private static string ReadCpuName()
    {
        try
        {
            foreach (var raw in File.ReadLines("/proc/cpuinfo"))
            {
                var line = raw.Trim();
                if (!(line.StartsWith("model name", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("Hardware", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("Processor", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;

                var value = line[(colon + 1)..].Trim();
                if (value.Length > 0)
                    return value;
            }
        }
        catch
        {
            // 读不到由调用方兜底。
        }

        return "";
    }

    private static (int PhysicalCores, int CpuMhz) ReadCpuDetails(int fallbackCores)
    {
        var pairs = new HashSet<string>(StringComparer.Ordinal);
        string physicalId = "", coreId = "";
        var coresPerSocket = 0;
        double mhz = 0;
        var mhzFound = false;

        try
        {
            foreach (var raw in File.ReadLines("/proc/cpuinfo"))
            {
                var line = raw.Trim();
                if (line.Length == 0)
                {
                    // 一个处理器块结束:记下 (physical id, core id) 这一对物理核。
                    if (physicalId.Length > 0 && coreId.Length > 0)
                        pairs.Add($"{physicalId}:{coreId}");
                    physicalId = "";
                    coreId = "";
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0)
                    continue;

                var key = line[..colon].Trim();
                var value = line[(colon + 1)..].Trim();
                if (key == "physical id")
                    physicalId = value;
                else if (key == "core id")
                    coreId = value;
                else if (key == "cpu cores")
                {
                    if (coresPerSocket == 0 && int.TryParse(value, out var cores))
                        coresPerSocket = cores;
                }
                else if (key == "cpu MHz" && !mhzFound
                    && double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed))
                {
                    mhz = parsed;
                    mhzFound = true;
                }
            }

            if (physicalId.Length > 0 && coreId.Length > 0)
                pairs.Add($"{physicalId}:{coreId}");
        }
        catch
        {
            // 读不全就按逻辑核兜底。
        }

        var physical = pairs.Count > 0
            ? pairs.Count
            : coresPerSocket > 0 ? coresPerSocket : fallbackCores;

        return (Math.Max(1, physical), (int)Math.Round(mhz));
    }

    private static string ReadDmi(string name) => ReadTextFile($"/sys/class/dmi/id/{name}").Trim();

    private static string JoinNonEmpty(params string[] parts) =>
        string.Join(" ", parts.Where(part => part.Length > 0));

    private static string ReadGpu()
    {
        // 显卡型号没有统一文件接口:DMI 不带,PCI 里只有厂商/设备 ID(要查表才有名字)。
        // 能拿到 NVIDIA 驱动版本也换不成型号,这里如实留空,页面显示「—」。
        return "";
    }

    private static (bool OnAc, bool HasBattery, int BatteryPercent) ReadPower()
    {
        var hasBattery = false;
        var batteryPercent = -1;
        var onAc = true;

        try
        {
            const string supply = "/sys/class/power_supply";
            if (Directory.Exists(supply))
            {
                var mainsSeen = false;
                var mainsOnline = false;

                foreach (var dir in Directory.EnumerateDirectories(supply))
                {
                    var type = ReadTextFile(Path.Combine(dir, "type")).Trim();
                    if (type == "Battery")
                    {
                        hasBattery = true;
                        if (int.TryParse(ReadTextFile(Path.Combine(dir, "capacity")).Trim(),
                                NumberStyles.None, CultureInfo.InvariantCulture, out var capacity))
                            batteryPercent = Math.Max(batteryPercent, capacity);
                    }
                    else if (type == "Mains")
                    {
                        mainsSeen = true;
                        if (ReadTextFile(Path.Combine(dir, "online")).Trim() == "1")
                            mainsOnline = true;
                    }
                }

                if (mainsSeen)
                    onAc = mainsOnline;
                else if (hasBattery)
                    onAc = false;
            }
        }
        catch
        {
            // 读不到按台式机处理:交流供电、无电池。
        }

        return (onAc, hasBattery, batteryPercent);
    }

    private static TimeSpan ReadUptime()
    {
        var parts = ReadTextFile("/proc/uptime").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length > 0
            && double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            && seconds >= 0)
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    private static string ReadMachineName()
    {
        var host = ReadTextFile("/etc/hostname").Trim();
        if (host.Length > 0)
            return host;
        return SafeMachineName();
    }

    private static string SafeMachineName()
    {
        try
        {
            return Environment.MachineName;
        }
        catch
        {
            return "";
        }
    }

    private static string SafeUserName()
    {
        try
        {
            return Environment.UserName;
        }
        catch
        {
            return "";
        }
    }

    private static IReadOnlyList<string> ReadAdapters(List<AdapterInfo> adapters)
    {
        var addresses = new List<string>();

        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback)
                    continue;

                var properties = nic.GetIPProperties();

                var gateway = properties.GatewayAddresses
                    .FirstOrDefault(g => g.Address.AddressFamily == AddressFamily.InterNetwork)
                    ?.Address.ToString() ?? "";

                var dns = string.Join(", ", properties.DnsAddresses
                    .Where(d => d.AddressFamily == AddressFamily.InterNetwork)
                    .Select(d => d.ToString()));

                var addressText = string.Join(", ", properties.UnicastAddresses
                    .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                    .Select(a => $"{a.Address}/{a.PrefixLength}"));

                foreach (var info in properties.UnicastAddresses)
                {
                    var address = info.Address;
                    if (IPAddress.IsLoopback(address))
                        continue;

                    if (address.AddressFamily == AddressFamily.InterNetwork)
                        addresses.Add(address.ToString());
                    else if (address.AddressFamily == AddressFamily.InterNetworkV6
                        && !address.IsIPv6LinkLocal && !address.IsIPv6Multicast)
                        addresses.Add(address.ToString());
                }

                long speed = 0;
                try
                {
                    speed = nic.Speed;
                }
                catch
                {
                    // 虚拟网卡常问不到速率。
                }

                var kind = nic.NetworkInterfaceType switch
                {
                    NetworkInterfaceType.Wireless80211 => "无线",
                    NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet => "以太网",
                    NetworkInterfaceType.Tunnel => "隧道",
                    NetworkInterfaceType.Ppp => "拨号",
                    _ => "网络",
                };

                var description = nic.Description;
                if (string.IsNullOrWhiteSpace(description) || description == nic.Name)
                    description = "";

                adapters.Add(new AdapterInfo(
                    nic.Name,
                    description,
                    kind,
                    nic.OperationalStatus == OperationalStatus.Up,
                    speed,
                    addressText,
                    FormatMac(nic.GetPhysicalAddress()),
                    gateway,
                    dns));
            }
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException
            or InvalidOperationException)
        {
            // 枚举失败就给已采到的部分。
        }

        return addresses.Distinct(StringComparer.Ordinal).ToList();
    }

    private static string FormatMac(PhysicalAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 0 ? "" : string.Join("-", bytes.Select(b => b.ToString("X2")));
    }

    private static string ReadTextFile(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch
        {
            return "";
        }
    }

    // ---- P/Invoke(libc) ----

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc")]
    private static extern long sysconf(int name);
}
