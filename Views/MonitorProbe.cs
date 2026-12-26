using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using TalosDesk.Hosts;
using TalosDesk.Ssh;

namespace TalosDesk.Views;

/// <summary>一台设备的一拍采样。没有采集到的项留 "—",不编数。</summary>
public sealed record MonitorSample(
    string DeviceId,
    string Latency,
    string Load,
    string Memory,
    string Disk,
    DateTime At,
    string Note);

/// <summary>
/// 监控采集。
///
/// 只对「采得动且没被移出监控」的设备干活:延迟是客户端自己量的(TCP 建连耗时);
/// 负载/内存/磁盘要靠 exec 通道读 /proc,只有 SSH 才有;Telnet 只测连通;
/// 远程桌面与串口没有命令通道,不采也不进队列。
/// </summary>
public static class MonitorProbe
{
    // 一次问完,分段打标记,省得开三次连接。
    private const string Command =
        "echo @LOAD; cat /proc/loadavg; " +
        "echo @MEM; head -3 /proc/meminfo; " +
        "echo @DISK; df -kP / | tail -1";

    /// <summary>
    /// 这一轮该采哪些:没被移出监控、而且协议上采得动的。
    /// 「采集全部」与页面上的可用判断都走这里,不会说岔。
    /// </summary>
    public static List<DeviceRecord> Queue(IEnumerable<DeviceRecord> devices) =>
        devices.Where(d => d.MonitorOn).ToList();

    public static MonitorSample Collect(DeviceRecord device, string? password, int timeoutMs = 12000,
        string? keyPassphrase = null, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs);
        budget.CancelAfter(timeoutMs);
        try
        {
            var sample = CollectCore(device, password, timeoutMs, keyPassphrase, budget.Token);
            budget.Token.ThrowIfCancellationRequested();
            return sample;
        }
        catch (Exception) when (budget.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            return Unavailable(device, "采集超时");
        }
    }

    private static MonitorSample CollectCore(DeviceRecord device, string? password, int timeoutMs,
        string? keyPassphrase, CancellationToken token)
    {
        // 远程桌面/串口与没勾监控的设备,在碰网络之前就收手。
        if (!device.MonitorOn)
            return Unavailable(device, "不采集");

        var latency = Ping(device.Host, device.Port, token: token);
        var latencyText = latency is null ? "—" : $"{latency} ms";

        // Telnet 这类只有「通不通」可看:实测端口比尝试开 SSH 有意义,后者只会白等一轮超时。
        if (device.MonitorScope == MonitorScope.Reachability)
            return latency is null
                ? Unavailable(device, "连不上")
                : new MonitorSample(device.Id, latencyText, "—", "—", "—", DateTime.Now, "");

        var hasKey = !string.IsNullOrWhiteSpace(device.KeyPath);
        if (!hasKey && string.IsNullOrEmpty(password))
            return Failed(device, latencyText, "未存密码");

        var options = new SshConnectOptions
        {
            Host = device.Host,
            Port = device.Port,
            User = device.User,
            Password = password ?? "",
            KeyPath = hasKey ? device.KeyPath : null,
            KeyPassphrase = keyPassphrase ?? DeviceStore.ReadKeyPassphrase(device),
            VerifyHostKey = device.VerifyHostKey,
            KnownFingerprint = KnownHosts.Get(device.Host, device.Port),
            HostKeyAcceptor = verification => HostKeyPrompt.Confirm(verification, token),
            Proxy = ProxyStore.Instance.Find(device.ProxyId),
        };

        string output;
        try
        {
            output = SshCommand.Run(options, Command, timeoutMs, token);
        }
        catch (Exception ex) when (ex is SshException or IOException or SocketException or ObjectDisposedException)
        {
            return Failed(device, latencyText, Shorten(ex.Message));
        }

        return Parse(device, output, latencyText);
    }

    /// <summary>
    /// TCP 建连耗时。连不上返回 null —— 那本身就是一条有用的信息。
    /// 端口越界(串口的 0)与空主机名直接返回 null:IPEndPoint 会抛 Argument*,
    /// 以前只有 SocketException 这一档,异常冒出去会把整轮采集打断。
    /// </summary>
    public static long? Ping(string host, int port, int timeoutMs = 3000, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(host) || port <= 0 || port > 65535)
            return null;

        var watch = Stopwatch.StartNew();
        using var client = new TcpClient();
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(timeoutMs);
            try
            {
                client.ConnectAsync(host, port, budget.Token).AsTask().GetAwaiter().GetResult();
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return null;
            }
            return watch.ElapsedMilliseconds;
        }
        catch (Exception ex) when (ex is SocketException or AggregateException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// 采集失败也要落一条看得见的记录。给采集器兜底用:
    /// 单台出事不能把后面十几台的队列一起带走。
    /// </summary>
    public static MonitorSample Unavailable(DeviceRecord device, string note) =>
        Failed(device, "—", note);

    internal static async Task CollectQueueAsync(IEnumerable<DeviceRecord> devices,
        Func<DeviceRecord, CancellationToken, Task<MonitorSample>> collect,
        Action<MonitorSample> completed, CancellationToken token, int concurrency = 3)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(concurrency);
        using var slots = new SemaphoreSlim(concurrency, concurrency);
        var tasks = Queue(devices).DistinctBy(device => device.Id).Select(async device =>
        {
            await slots.WaitAsync(token);
            try
            {
                token.ThrowIfCancellationRequested();
                if (!device.MonitorOn)
                    return;
                MonitorSample sample;
                try
                {
                    sample = await collect(device, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    sample = Unavailable(device, ex.Message);
                }
                token.ThrowIfCancellationRequested();
                if (device.MonitorOn)
                    completed(sample);
            }
            finally
            {
                slots.Release();
            }
        }).ToArray();
        await Task.WhenAll(tasks);
    }

    private static MonitorSample Parse(DeviceRecord device, string output, string latencyText)
    {
        var load = "—";
        var memory = "—";
        var disk = "—";

        long totalKb = 0;
        long availableKb = 0;
        var section = "";
        var sawData = false;

        foreach (var raw in output.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;

            if (line[0] == '@')
            {
                section = line;
                continue;
            }

            sawData = true;
            switch (section)
            {
                case "@LOAD" when load == "—":
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length > 0 && double.TryParse(parts[0], out _))
                        load = parts[0];
                    break;
                }

                case "@MEM":
                {
                    var parts = line.Split(':', 2);
                    if (parts.Length != 2)
                        break;
                    var valueText = parts[1].Trim().Split(' ')[0];
                    if (!long.TryParse(valueText, out var value))
                        break;
                    if (parts[0].StartsWith("MemTotal", StringComparison.Ordinal))
                        totalKb = value;
                    else if (parts[0].StartsWith("MemAvailable", StringComparison.Ordinal))
                        availableKb = value;
                    break;
                }

                case "@DISK":
                {
                    var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 5)
                        disk = $"{parts[4]}(剩 {HumanSize(parts[3])})";
                    break;
                }
            }
        }

        if (totalKb > 0 && availableKb >= 0)
        {
            var used = Math.Clamp(totalKb - availableKb, 0, totalKb);
            memory = $"{used * 100 / totalKb}%({HumanSize(used.ToString())}/{HumanSize(totalKb.ToString())})";
        }

        var note = sawData ? "" : "没有拿到数据";
        return new MonitorSample(device.Id, latencyText, load, memory, disk, DateTime.Now, note);
    }

    private static MonitorSample Failed(DeviceRecord device, string latencyText, string note) =>
        new(device.Id, latencyText, "—", "—", "—", DateTime.Now, Shorten(note));

    private static string HumanSize(string kbText)
    {
        if (!long.TryParse(kbText, out var kb) || kb < 0)
            return "—";

        return kb switch
        {
            < 1024 => $"{kb} KB",
            < 1024 * 1024 => $"{kb / 1024.0:0.#} MB",
            _ => $"{kb / (1024.0 * 1024):0.#} GB",
        };
    }

    private static string Shorten(string message)
    {
        if (string.IsNullOrWhiteSpace(message))
            return "采集失败";
        var single = message.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= 60 ? single : single[..60] + "…";
    }
}
