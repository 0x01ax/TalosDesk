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
