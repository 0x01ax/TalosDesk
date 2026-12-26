using System.IO;
using System.Runtime.Versioning;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace TalosDesk.Hosts;

/// <summary>主机从哪来。界面上只用来标一行来源,不参与连接。</summary>
public enum ImportSource
{
    OpenSsh,
    PuTTY,
    MobaXterm,
    Xshell,
    Text,
}

/// <summary>一条待导入的主机。</summary>
public sealed record ImportCandidate(DeviceRecord Device, ImportSource Source, string Origin)
{
    public string SourceName => Source switch
    {
        ImportSource.OpenSsh => "OpenSSH",
        ImportSource.PuTTY => "PuTTY",
        ImportSource.MobaXterm => "MobaXterm",
        ImportSource.Xshell => "Xshell",
        _ => "粘贴",
    };

    public string Detail => $"{Device.ProtocolName} · {Device.Target}:{Device.Port}";

    /// <summary>清单里已经有「同协议 + 同主机 + 同端口 + 同账户」的一条。</summary>
    public bool Exists => HostImport.Exists(Device);
}

/// <summary>
/// 从别人家的客户端里把主机摸出来。
///
/// 【为什么值得做】
/// 用户换客户端时最痛的不是功能,是那几十台机器的地址要重敲一遍。
/// 各家的配置格式都不难读:OpenSSH 是文本,终端软件在注册表,
/// 主流客户端是 ini —— 难的是**别导入垃圾**:
/// 通配块、跳板别名、没填主机的空会话,进来了就是一堆删不掉的脏数据。
/// 所以每个解析器都只收「地址明确、协议明确」的会话。
///
/// 【导入即粗分】
/// 端口 23、串口这些不用连也能判断是网络设备的控制台,导入时先归到「网络设备」;
/// 认不出的(SSH)留在默认分组,连上之后由 DeviceFingerprint 补。
/// 粗分只是省一趟手动整理,认错的由识别器在连接时纠正。
/// </summary>
public static class HostImport
{
    // ---- 扫描本机 ----

    /// <summary>扫一遍本机装过的客户端。找不到的源直接跳过,不报错。</summary>
    public static List<ImportCandidate> Scan()
    {
        var all = new List<ImportCandidate>();
        all.AddRange(TryOpenSsh());
        all.AddRange(TryPuTTY());
        all.AddRange(TryMobaXterm());
        all.AddRange(TryXshell());
        return Distinct(all);
    }

    private static IEnumerable<ImportCandidate> TryOpenSsh()
    {
        var path = OpenSshConfigPath();
        if (!File.Exists(path))
            return Array.Empty<ImportCandidate>();

        try
        {
            return FromOpenSsh(File.ReadAllText(path), path, Path.GetDirectoryName(path));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"读 OpenSSH 配置失败: {ex.Message}");
            return Array.Empty<ImportCandidate>();
        }
    }

    private static string OpenSshConfigPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ssh", "config");

    private static IEnumerable<ImportCandidate> TryPuTTY()
    {
        if (!OperatingSystem.IsWindows())
            return Array.Empty<ImportCandidate>();

        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Software\SimonTatham\PuTTY\Sessions");
            if (root is null)
                return Array.Empty<ImportCandidate>();

            var sessions = new List<PuTTYSession>();
            foreach (var name in root.GetSubKeyNames())
            {
                using var key = root.OpenSubKey(name);
                if (key is null)
                    continue;

                sessions.Add(new PuTTYSession(
                    Uri.UnescapeDataString(name),
                    Text(key, "HostName"),
                    Text(key, "UserName"),
                    Text(key, "PortNumber"),
                    Text(key, "Protocol"),
                    Text(key, "SerialLine"),
                    Text(key, "SerialSpeed")));
            }

            return FromPuTTY(sessions, @"HKCU\Software\SimonTatham\PuTTY\Sessions");
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or System.Security.SecurityException or IOException)
        {
            AppLog.Write($"读 PuTTY 会话失败: {ex.Message}");
            return Array.Empty<ImportCandidate>();
        }
    }

    [SupportedOSPlatform("windows")]
    private static string Text(RegistryKey key, string name) => key.GetValue(name) as string ?? "";

    private static IEnumerable<ImportCandidate> TryMobaXterm()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var path = Path.Combine(appData, "MobaXterm", "MobaXterm.ini");
        if (!File.Exists(path))
            return Array.Empty<ImportCandidate>();

        try
        {
            return FromMobaXterm(File.ReadAllText(path), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"读 MobaXterm 配置失败: {ex.Message}");
            return Array.Empty<ImportCandidate>();
        }
    }

    private static IEnumerable<ImportCandidate> TryXshell()
    {
        var documents = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        var root = Path.Combine(documents, "NetSarang Computer");
        if (!Directory.Exists(root))
            return Array.Empty<ImportCandidate>();

        var all = new List<ImportCandidate>();
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, "*.xsh", SearchOption.AllDirectories))
                all.AddRange(FromXshell(File.ReadAllText(file), file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Write($"读 Xshell 会话失败: {ex.Message}");
        }

        return all;
    }

    // ---- OpenSSH ----

    /// <summary>
    /// 解析 ssh_config。只收有明确 HostName(或别名本身就是地址)的块;
    /// 通配块(「Host *」「Host 10.0.*」)是规则不是主机,一律不收。
    /// </summary>
    /// <param name="baseDir">相对 Include 的落点;为 null 时不展开 Include。</param>
    public static List<ImportCandidate> FromOpenSsh(string text, string origin, string? baseDir = null, int depth = 0)
    {
        var results = new List<ImportCandidate>();
        var aliases = new List<string>();
        var host = "";
        var user = "";
        var port = 0;

        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = StripComment(raw).Trim();
            if (line.Length == 0)
                continue;

            var (key, value) = SplitOption(line);

            switch (key.ToLowerInvariant())
            {
                case "host":
                    Flush();
                    aliases = value.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
                    host = "";
                    user = "";
                    port = 0;
                    break;

                case "match":
                    // Match 块后面的 Host 语义变了,不收这一段。
                    Flush();
                    aliases = new List<string>();
                    break;

                case "hostname":
                    host = value;
                    break;

                case "user":
                    user = value;
                    break;

                case "port":
                    port = int.TryParse(value, out var p) && p > 0 && p <= 65535 ? p : 0;
                    break;

                case "include" when baseDir is not null && depth < 2:
                    foreach (var included in ReadIncludes(baseDir, value))
                    {
                        try
                        {
                            results.AddRange(FromOpenSsh(File.ReadAllText(included), included,
                                Path.GetDirectoryName(included), depth + 1));
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            AppLog.Write($"展开 Include 失败({included}): {ex.Message}");
                        }
                    }
                    break;
            }
        }

        Flush();
        return results;

        void Flush()
        {
            // 一个块都没声明(文件开头直接写 HostName)按非法处理:没有名字可以叫它。
            if (aliases.Count == 0)
                return;

            var target = host.Length > 0 ? host : aliases.FirstOrDefault(IsAddressLike) ?? "";
            if (target.Length == 0 || IsPattern(target))
                return;

            var name = aliases.FirstOrDefault(a => !IsPattern(a)) ?? target;
            results.Add(Candidate(new DeviceRecord
            {
                Name = name,
                Host = target,
                Port = port > 0 ? port : 22,
                User = user,
                Protocol = HostProtocol.Ssh,
            }, ImportSource.OpenSsh, origin));
        }
    }

    private static IEnumerable<string> ReadIncludes(string baseDir, string value)
    {
        foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var pattern = token.StartsWith("~/", StringComparison.Ordinal)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), token[2..])
                : Path.IsPathRooted(token) ? token : Path.Combine(baseDir, token);

            var directory = Path.GetDirectoryName(pattern);
            var file = Path.GetFileName(pattern);
            if (directory is null || !Directory.Exists(directory))
                continue;

            string[] matches;
            try
            {
                matches = Directory.GetFiles(directory, file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            foreach (var match in matches)
                yield return match;
        }
    }

    private static bool IsPattern(string alias) =>
        alias.Length == 0 || alias.IndexOfAny(new[] { '*', '?', '!' }) >= 0;

    /// <summary>别名长得像个地址(带点或冒号、或就是 IP),没有 HostName 时用它当目标。</summary>
    private static bool IsAddressLike(string alias) =>
        !IsPattern(alias) && (alias.Contains('.') || alias.Contains(':') || alias.StartsWith("localhost", StringComparison.OrdinalIgnoreCase));

    // ---- 终端软件(注册表) ----

    public sealed record PuTTYSession(string Name, string Host, string User, string Port,
        string Protocol, string SerialLine, string SerialSpeed);

    /// <summary>
    /// 终端软件会话。raw 是「裸 TCP + 终端」,用来连网络设备的控制台口 ——
    /// 我们这边最接近的是 Telnet(只管字节流),所以归到 Telnet。
    /// </summary>
    public static List<ImportCandidate> FromPuTTY(IEnumerable<PuTTYSession> sessions, string origin)
    {
        var results = new List<ImportCandidate>();

        foreach (var session in sessions)
        {
            var protocol = session.Protocol.ToLowerInvariant();
            var name = session.Name.Length > 0 ? session.Name : session.Host;

            if (protocol is "serial")
            {
                var line = session.SerialLine.Length > 0 ? session.SerialLine : session.Host;
                if (line.Length == 0)
                    continue;

                results.Add(Candidate(new DeviceRecord
                {
                    Name = name,
                    Host = line,
                    Protocol = HostProtocol.Serial,
                    BaudRate = int.TryParse(session.SerialSpeed, out var baud) && baud >= 300 ? baud : 9600,
                }, ImportSource.PuTTY, origin));
                continue;
            }

            var kind = protocol switch
            {
                "ssh" => HostProtocol.Ssh,
                "telnet" => HostProtocol.Telnet,
                "raw" => HostProtocol.Telnet,
                _ => (HostProtocol?)null,
            };

            if (kind is null || session.Host.Length == 0)
                continue;

            var defaultPort = kind == HostProtocol.Ssh ? 22 : 23;
            var port = int.TryParse(session.Port, out var p) && p > 0 && p <= 65535 ? p : defaultPort;

            results.Add(Candidate(new DeviceRecord
            {
                Name = name,
                Host = session.Host,
                Port = port,
                User = kind == HostProtocol.Ssh ? session.User : "",
                Protocol = kind.Value,
            }, ImportSource.PuTTY, origin));
        }

        return results;
    }

    // ---- 主流客户端(Bookmarks) ----

    /// <summary>
    /// 主流客户端的 [Bookmarks] 段:一行一台,值形如
    /// <c>#109#0%host%22%user%...%</c>。#109#0 是 SSH,#98#0 是 Telnet。
    /// 只认这两种 —— 其余类型(#9x)各家版本对不上,猜错了会造出一台连不上的机器。
    /// </summary>
    public static List<ImportCandidate> FromMobaXterm(string text, string origin)
    {
        var results = new List<ImportCandidate>();
        var section = "";
        var subRep = "";

        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('['))
            {
                if (line.StartsWith('[') && line.EndsWith(']'))
                {
                    section = line[1..^1].Trim();
                }

                continue;
            }

            if (!section.Equals("Bookmarks", StringComparison.OrdinalIgnoreCase))
                continue;

            var split = line.IndexOf('=');
            if (split <= 0)
                continue;

            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();

            if (key.Equals("SubRep", StringComparison.OrdinalIgnoreCase))
            {
                subRep = value;
                continue;
            }

            var kind = value.StartsWith("#109#", StringComparison.Ordinal) ? HostProtocol.Ssh
                : value.StartsWith("#98#", StringComparison.Ordinal) ? HostProtocol.Telnet
                : (HostProtocol?)null;
            if (kind is null)
                continue;

            var parts = value.Split('%');
            if (parts.Length < 3)
                continue;

            var host = parts[1].Trim();
            if (host.Length == 0)
                continue;

            var defaultPort = kind == HostProtocol.Ssh ? 22 : 23;
            var port = int.TryParse(parts[2], out var p) && p > 0 && p <= 65535 ? p : defaultPort;
            var user = kind == HostProtocol.Ssh && parts.Length > 3 ? parts[3].Trim() : "";

            var record = new DeviceRecord
            {
                Name = key,
                Host = host,
                Port = port,
                User = user,
                Protocol = kind.Value,
            };

            // 主流客户端自己的目录层级带过来:那是用户自己分的类,直接沿用,不让识别器再挪。
            if (subRep.Length > 0 && !subRep.Equals("Default", StringComparison.OrdinalIgnoreCase))
                record.Group = subRep;

            results.Add(Candidate(record, ImportSource.MobaXterm, origin));
        }

        return results;
    }

    // ---- 主流客户端(.xsh) ----

    /// <summary>主流客户端的 .xsh 是 ini:[CONNECTION] 段里 Host/Port/UserName/Protocol。</summary>
    public static List<ImportCandidate> FromXshell(string text, string origin)
    {
        var host = "";
        var user = "";
        var port = 0;
        var protocol = "";

        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith(';') || line.StartsWith('['))
                continue;

            var split = line.IndexOf('=');
            if (split <= 0)
                continue;

            var key = line[..split].Trim();
            var value = line[(split + 1)..].Trim();

            switch (key.ToLowerInvariant())
            {
                case "host":
                    host = value;
                    break;
                case "username" or "user":
                    user = value;
                    break;
                case "port":
                    port = int.TryParse(value, out var p) && p > 0 && p <= 65535 ? p : 0;
                    break;
                case "protocol":
                    protocol = value;
                    break;
            }
        }

        var kind = protocol.ToLowerInvariant() switch
        {
            "ssh" or "sftp" => HostProtocol.Ssh,
            "telnet" => HostProtocol.Telnet,
            "" when port == 23 => HostProtocol.Telnet,
            "" => HostProtocol.Ssh,
            _ => (HostProtocol?)null,
        };

        if (kind is null || host.Length == 0)
            return new List<ImportCandidate>();

        var record = new DeviceRecord
        {
            Name = Path.GetFileNameWithoutExtension(origin.Replace('\\', '/')),
            Host = host,
            Port = port > 0 ? port : kind == HostProtocol.Ssh ? 22 : 23,
            User = kind == HostProtocol.Ssh ? user : "",
            Protocol = kind.Value,
        };

        return new List<ImportCandidate> { Candidate(record, ImportSource.Xshell, origin) };
    }

    // ---- 粘贴 ----

    /// <summary>
    /// 一行一台:`ssh -p 2222 root@10.0.0.1`、`ssh://root@10.0.0.1:2222`、
    /// `telnet 10.0.0.1`、`root@10.0.0.1`、`10.0.0.1:2222`。
    /// 认不出的行跳过,不猜。
    /// </summary>
    public static List<ImportCandidate> FromLines(string text)
    {
        var results = new List<ImportCandidate>();

        foreach (var raw in text.Replace("\r", "").Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;

            var record = ParseLine(line);
            if (record is not null)
                results.Add(Candidate(record, ImportSource.Text, "粘贴"));
        }

        return Distinct(results);
    }

    private static readonly Regex UrlPattern = new(
        @"^(ssh|telnet)://(?:(?<user>[^@/:\s]+)@)?(?<host>[^/:\s]+)(?::(?<port>\d+))?/?$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex BarePattern = new(
        @"^(?:(?<user>[^@\s]+)@)?(?<host>[A-Za-z0-9._\-]+)(?::(?<port>\d+))?$",
        RegexOptions.CultureInvariant);

    private static DeviceRecord? ParseLine(string line)
    {
        var url = UrlPattern.Match(line);
        if (url.Success)
        {
            var telnet = url.Groups[1].Value.Equals("telnet", StringComparison.OrdinalIgnoreCase);
            return new DeviceRecord
            {
                Name = url.Groups["host"].Value,
                Host = url.Groups["host"].Value,
                Port = Port(url.Groups["port"].Value, telnet ? 23 : 22),
                User = telnet ? "" : url.Groups["user"].Value,
                Protocol = telnet ? HostProtocol.Telnet : HostProtocol.Ssh,
            };
        }

        var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var head = tokens[0].ToLowerInvariant();

        if (head is "ssh" or "telnet")
        {
            var user = "";
            var port = 0;
            var host = "";
            for (var i = 1; i < tokens.Length; i++)
            {
                var token = tokens[i];
                switch (token)
                {
                    case "-p" when i + 1 < tokens.Length:
                        port = Port(tokens[++i], 0);
                        continue;
                    case "-l" when i + 1 < tokens.Length:
                        user = tokens[++i];
                        continue;
                    case var flag when flag.StartsWith('-'):
                        // -i / -o / -v 这类参数:带值的跳过值,不带的直接跳过。
                        if (flag is "-i" or "-o" or "-F" or "-P" or "-J" or "-b" or "-c" or "-D" or "-E"
                            or "-I" or "-L" or "-m" or "-O" or "-Q" or "-R" or "-S" or "-W" or "-w")
                            i++;
                        continue;
                }

                if (host.Length == 0)
                    host = token;
            }

            if (host.Length == 0)
                return null;

            var at = host.IndexOf('@');
            if (at > 0)
            {
                user = host[..at];
                host = host[(at + 1)..];
            }

            var telnet = head == "telnet";
            return new DeviceRecord
            {
                Name = host,
                Host = host,
                Port = Port(port > 0 ? port.ToString() : "", telnet ? 23 : 22),
                User = telnet ? "" : user,
                Protocol = telnet ? HostProtocol.Telnet : HostProtocol.Ssh,
            };
        }

        var bare = BarePattern.Match(line);
        if (!bare.Success)
            return null;

        var bareHost = bare.Groups["host"].Value;
        if (bareHost.Length == 0)
            return null;

        var barePort = Port(bare.Groups["port"].Value, 22);
        return new DeviceRecord
        {
            Name = bareHost,
            Host = bareHost,
            Port = barePort,
            User = bare.Groups["user"].Value,
            Protocol = barePort == 23 ? HostProtocol.Telnet : HostProtocol.Ssh,
        };
    }

    private static int Port(string text, int fallback) =>
        int.TryParse(text, out var value) && value is > 0 and <= 65535 ? value : fallback;

    // ---- 公共部分 ----

    /// <summary>清单里已有同协议 + 同主机 + 同端口 + 同账户的一条。</summary>
    public static bool Exists(DeviceRecord device) =>
        DeviceStore.Instance.Devices.Any(d =>
            d.Protocol == device.Protocol
            && string.Equals(d.Host, device.Host, StringComparison.OrdinalIgnoreCase)
            && d.Port == device.Port
            && string.Equals(Identity(d), Identity(device), StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 导入时的粗分:不用连也能判出来的先归位。
    /// Telnet / 串口基本就是网络设备的控制台,RDP 就是 Windows 桌面;
    /// SSH 分不出服务器还是交换机,留空,等连上之后由识别器补。
    /// </summary>
    public static void Classify(DeviceRecord device)
    {
        switch (device.Protocol)
        {
            case HostProtocol.Telnet:
            case HostProtocol.Serial:
                device.Group = "网络设备";
                device.GroupAuto = true;
                break;
            case HostProtocol.Rdp:
                device.Group = "Windows 主机";
                device.GroupAuto = true;
                break;
        }
    }

    /// <summary>同一个「协议 + 主机 + 端口 + 账户」只留一条(先出现的优先)。</summary>
    public static List<ImportCandidate> Distinct(IEnumerable<ImportCandidate> candidates)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var results = new List<ImportCandidate>();

        foreach (var candidate in candidates)
        {
            var device = candidate.Device;
            if (string.IsNullOrWhiteSpace(device.Host))
                continue;

            var key = $"{(int)device.Protocol}|{device.Host}|{device.Port}|{Identity(device)}";
            if (seen.Add(key))
                results.Add(candidate);
        }

        return results;
    }

    private static ImportCandidate Candidate(DeviceRecord device, ImportSource source, string origin)
    {
        device.Name = string.IsNullOrWhiteSpace(device.Name) ? device.Host : device.Name;

        // 来源自己带分组(主流客户端的目录)就沿用;没有才按协议粗分。
        if (string.IsNullOrWhiteSpace(device.Group))
            Classify(device);

        return new ImportCandidate(device, source, origin);
    }

    private static string Identity(DeviceRecord device) =>
        device.Protocol is HostProtocol.Telnet or HostProtocol.Serial or HostProtocol.Vnc ? "" : device.User;

    /// <summary>去掉行尾注释;但 # 出现在引号里的情况极少,按简单规则处理即可。</summary>
    private static string StripComment(string line)
    {
        var index = line.IndexOf('#');
        return index < 0 ? line : line[..index];
    }

    /// <summary>拆 `Key value` / `Key=value`(OpenSSH 两种写法都认)。</summary>
    private static (string Key, string Value) SplitOption(string line)
    {
        var equals = line.IndexOf('=');
        if (equals > 0 && !line[..equals].Contains(' '))
            return (line[..equals].Trim(), line[(equals + 1)..].Trim());

        var space = line.IndexOfAny(new[] { ' ', '\t' });
        return space < 0 ? (line, "") : (line[..space], line[(space + 1)..].Trim());
    }
}
