using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using TalosDesk.Hosts;
using TalosDesk.Platform;
using TalosDesk.Sessions;
using TalosDesk.Ssh;
using TalosDesk.Terminal;

namespace TalosDesk;

/// <summary>
/// 应用的界面偏好:终端字体/字号、配色主题、快捷键。
///
/// 【为什么和 <see cref="Agent.Settings"/> 分开】
/// 模型地址和密钥是「agent 那一块」的属性;这些是「整个窗口」的属性。
/// 混在一个文件里,以后 agent 面板重构就会牵连到界面偏好。
///
/// 【为什么落盘在用户目录】
/// 免安装版可能被放在只读路径下,而且字体/主题是跟着人走的,不该跟着程序走。
///
/// 【★ 快捷键存的是「动作 id → 键位」,不是「键位 → 动作」】
/// 一个动作可以有多套键位(比如查找既有 Ctrl+F 也有 Ctrl+Shift+F),
/// 而一个键位只能对应一个动作。存反了就没法支持「一个动作多个键」。
///
/// 【★ 为什么在 Core】WPF 壳与 Avalonia 壳读写同一份 preferences.json,
/// 数据模型与 JSON 读写只能有一份;把键位文本翻成各壳的键位对象的部分留在壳里。
/// </summary>
public sealed partial class AppPreferences
{
    /// <summary>终端字体族(等宽)。空表示用主题里的默认 MonoFont。</summary>
    public string TerminalFontFamily { get; set; } = "";

    /// <summary>终端字号(逻辑像素)。SSH / Telnet / 串口 / 本机 shell 共用这一份。</summary>
    public double TerminalFontSize { get; set; } = 13;

    /// <summary>
    /// 界面字号基准(逻辑像素)。界面里所有字号按 UiFontSize / 11 等比缩放;
    /// 默认 11.5 比旧尺寸整体放大约 0.5,偏小的标签也跟着放大。
    /// </summary>
    public double UiFontSize { get; set; } = 11.5;

    /// <summary>
    /// 终端配色方案 id,见 <see cref="TerminalColorScheme"/>。
    /// 默认 "auto":跟应用主题走;选了具体方案就自带底色,不再跟主题变。
    /// </summary>
    public string TerminalScheme { get; set; } = TerminalColorScheme.FollowThemeId;

    /// <summary>自定义终端前景色(#RRGGBB);仅 TerminalScheme 为 "custom" 时生效。</summary>
    public string TerminalForeground { get; set; } = "#D3D3D3";

    /// <summary>自定义终端背景色(#RRGGBB);仅 TerminalScheme 为 "custom" 时生效。</summary>
    public string TerminalBackground { get; set; } = "#000000";

    /// <summary>配色主题 id,见 <see cref="ThemeCatalog"/>。</summary>
    public string Theme { get; set; } = ThemeCatalog.Default;

    /// <summary>界面语言:"zh" 中文,"en" 英文。默认中文。</summary>
    public string Language { get; set; } = Loc.Chinese;

    /// <summary>允许他人协助本机:默认开启,软件启动即开始共享;用户手动关闭后记为 false,下次启动尊重其选择。</summary>
    public bool AllowAssist { get; set; } = true;

    /// <summary>
    /// 快捷键覆盖表:动作 id → 键位文本(比如 "Ctrl+Shift+F")。
    ///
    /// 只有**用户改过**的动作才进这张表;没进的就用动作自己的默认键位。
    /// 这样以后加了新动作、老配置里没有,也不会把新动作的默认键位顶掉。
    /// </summary>
    public Dictionary<string, string> Shortcuts { get; set; } = new();

    /// <summary>
    /// 旧版 "host:port" 清单。读入时迁移为身份不完整的遗留项,之后清空;
    /// 不再直接参与缓存命中,因为同一地址的不同用户或主机密钥可能有不同能力。
    /// </summary>
    public List<string> SftpUnsupported { get; set; } = new();

    /// <summary>按 host/port/user/host-key 绑定的不支持结论,最多 64 条、最长 30 天。</summary>
    public List<SftpCapabilityCacheEntry> SftpUnsupportedEndpoints { get; set; } = new();

    private readonly object _sftpCacheSync = new();

    /// <summary>
    /// 用户建过但还没有主机的空分组。
    ///
    /// 【为什么不进 devices.json】
    /// 那个文件是裸的设备数组,加字段要改存储格式还得兼容旧文件;
    /// 空分组只是界面偏好,放这里最省事。树构建时拿它和设备里的 Group 值取并集。
    /// </summary>
    public List<string> HostGroups { get; set; } = new();

    /// <summary>
    /// 左树里被用户收起的主机组名(点分组标题切换)。
    /// 纯界面偏好,落盘 —— 重启、树重画都不丢。
    /// </summary>
    public List<string> CollapsedHostGroups { get; set; } = new();

    /// <summary>助手面板宽度(逻辑像素)。拖拽左缘调整后落盘,下次开启用这个宽度。</summary>
    public double AgentPanelWidth { get; set; } = 368;

    /// <summary>
    /// 主窗口要不要显示菜单栏。纯界面偏好,落盘;
    /// 隐藏之后由顶栏那个菜单键叫回来,不会变成找不回来的开关。
    /// </summary>
    public bool ShowMenuBar { get; set; } = true;

    /// <summary>主窗口要不要显示工具栏(第二行那条)。</summary>
    public bool ShowToolBar { get; set; } = true;

    /// <summary>
    /// 拉订阅要不要借这台机器当前的系统代理(代理软件 / VPN 开的那个)。
    ///
    /// 【为什么默认开】机场面板常被墙,用户之所以能打开订阅页,本来就是因为他已经挂着一个代理;
    /// 我们顺着它出去才拉得到。
    ///
    /// 【为什么要能关】系统代理挂了却不通的时候(比如代理规则把机场域名判直连),
    /// 拉订阅会被它拖死;关掉就直连,走另一条路。
    ///
    /// 【为什么测延迟不看它】测延迟量的是节点自己通不通,而设备会话与节点隧道永远自己拨;
    /// 套在系统代理后面等于量两跳,代理链还可能按目标地址 / SNI 改写目的地 ——
    /// REALITY 会在第二跳上拿到真实站点证书,被误判成「认证失败」。所以这个开关只影响拉订阅。
    /// </summary>
    public bool UseSystemProxy { get; set; } = true;

    /// <summary>端口转发断线后最多自动重连几次,试满就停下等人点「重试」。</summary>
    public int ForwardRetryAttempts { get; set; } = ForwardBackoff.MaxAttempts;

    /// <summary>端口转发重连间隔的上限(秒)。</summary>
    public int ForwardRetryCeilingSeconds { get; set; } = ForwardBackoff.DefaultCeilingSeconds;

    /// <summary>终端 SSH 会话探活间隔(秒);0 关闭探活。</summary>
    public int SshKeepAliveSeconds { get; set; } = 30;

    /// <summary>这个已验证端点是不是已经确认过不支持 SFTP。</summary>
    public bool IsSftpUnsupported(EndpointIdentity endpoint) => IsSftpUnsupported(endpoint, DateTime.UtcNow);

    internal bool IsSftpUnsupported(EndpointIdentity endpoint, DateTime utcNow)
    {
        lock (_sftpCacheSync)
        {
            NormalizeSftpCache(utcNow);
            return SftpUnsupportedEndpoints.Any(entry =>
                !entry.IsLegacy && string.Equals(entry.CacheKey, endpoint.CacheKey, StringComparison.Ordinal));
        }
    }

    /// <summary>记下这个已验证端点不支持 SFTP,并刷新其 30 天有效期。</summary>
    public void MarkSftpUnsupported(EndpointIdentity endpoint, string serverVersion) =>
        MarkSftpUnsupported(endpoint, serverVersion, DateTime.UtcNow);

    internal void MarkSftpUnsupported(EndpointIdentity endpoint, string serverVersion, DateTime utcNow)
    {
        lock (_sftpCacheSync)
        {
            NormalizeSftpCache(utcNow);
            SftpUnsupportedEndpoints.RemoveAll(entry =>
                string.Equals(entry.CacheKey, endpoint.CacheKey, StringComparison.Ordinal));
            SftpUnsupportedEndpoints.Add(new SftpCapabilityCacheEntry(
                endpoint.Host, endpoint.Port, endpoint.User, endpoint.HostKeyFingerprint,
                CleanServerVersion(serverVersion), utcNow.AddDays(30)));
            TrimSftpCache();
        }
    }

    /// <summary>
    /// 手动重试时忘掉这个 host:port 下全部用户和主机密钥身份的结论。
    /// 有些设备升级固件之后就支持 SFTP 了,用户不该被旧结论困住。
    /// </summary>
    public bool ClearSftpUnsupported(string host, int port)
    {
        lock (_sftpCacheSync)
        {
            SftpUnsupported ??= new List<string>();
            SftpUnsupportedEndpoints ??= new List<SftpCapabilityCacheEntry>();
            var normalizedHost = NormalizeHost(host);
            var removed = SftpUnsupported.RemoveAll(raw =>
                TryParseLegacyTarget(raw, out var legacyHost, out var legacyPort) &&
                string.Equals(legacyHost, normalizedHost, StringComparison.Ordinal) && legacyPort == port);
            removed += SftpUnsupportedEndpoints.RemoveAll(entry =>
                string.Equals(NormalizeHost(entry.Host), normalizedHost, StringComparison.Ordinal) && entry.Port == port);
            return removed > 0;
        }
    }

    private void NormalizeSftpCache(DateTime utcNow)
    {
        SftpUnsupported ??= new List<string>();
        SftpUnsupportedEndpoints ??= new List<SftpCapabilityCacheEntry>();
        var latestFirst = new List<SftpCapabilityCacheEntry>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var maxExpiry = utcNow.AddDays(30);
        for (var i = SftpUnsupportedEndpoints.Count - 1; i >= 0; i--)
        {
            var entry = SftpUnsupportedEndpoints[i];
            if (entry is null || string.IsNullOrWhiteSpace(entry.Host) || entry.Port is < 1 or > 65535 ||
                entry.ExpiresUtc <= utcNow || entry.ExpiresUtc > maxExpiry || !seen.Add(entry.CacheKey))
                continue;
            latestFirst.Add(entry);
        }

        SftpUnsupportedEndpoints = latestFirst.Take(64).Reverse().ToList();
    }

    private void TrimSftpCache()
    {
        while (SftpUnsupportedEndpoints.Count > 64)
            SftpUnsupportedEndpoints.RemoveAt(0);
    }

    private void MigrateLegacySftpUnsupported(DateTime utcNow)
    {
        lock (_sftpCacheSync)
        {
            SftpUnsupported ??= new List<string>();
            SftpUnsupportedEndpoints ??= new List<SftpCapabilityCacheEntry>();
            foreach (var raw in SftpUnsupported)
            {
                if (TryParseLegacyTarget(raw, out var host, out var port))
                    SftpUnsupportedEndpoints.Add(new SftpCapabilityCacheEntry(host, port, "", "", "", utcNow.AddDays(30)));
            }

            SftpUnsupported.Clear();
            NormalizeSftpCache(utcNow);
        }
    }

    private static bool TryParseLegacyTarget(string? raw, out string host, out int port)
    {
        host = "";
        port = 0;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        var split = raw.LastIndexOf(':');
        if (split <= 0 || !int.TryParse(raw[(split + 1)..], out port) || port is < 1 or > 65535)
            return false;
        host = NormalizeHost(raw[..split]);
        return host.Length > 0;
    }

    private static string NormalizeColor(string? value, string fallback) =>
        TerminalColorScheme.TryParseHex(value, out var rgb)
            ? TerminalColorScheme.ToHex(rgb)
            : fallback;

    private static string NormalizeHost(string host)
    {
        var normalized = host.Trim().TrimEnd('.').ToLowerInvariant();
        if (normalized.Length >= 2 && normalized[0] == '[' && normalized[^1] == ']')
            normalized = normalized[1..^1];
        return normalized;
    }

    private static string CleanServerVersion(string? serverVersion)
    {
        var clean = (serverVersion ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        return clean.Length <= 256 ? clean : clean[..256];
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>全局唯一实例。应用起来的时候读一次,改完存一次。</summary>
    public static AppPreferences Instance { get; private set; } = new();

    public static string Directory => AppPaths.DataDirectory;

    public static string FilePath => Path.Combine(Directory, "preferences.json");

    /// <summary>读偏好。读不出来就用默认值,不该因为配置坏了就开不了窗口。</summary>
    public static AppPreferences Load()
    {
        try
        {
            if (!File.Exists(FilePath))
                return new AppPreferences();

            var prefs = FromJson(File.ReadAllText(FilePath));
            Instance = prefs;
            return prefs;
        }
        catch (Exception ex)
        {
            AppLog.Write($"读取界面偏好失败: {ex.Message}");
            return new AppPreferences();
        }
    }

    public void Save()
    {
        // 原子写:先落临时文件再改名。半截 JSON 会让下次启动读偏好失败,
        // 主题/宽度/键位全部回默认 —— 和 Settings/ChatStore 同一套防御。
        if (SaveCore(FilePath))
            Instance = this;
    }

    /// <summary>路径重载:单测落临时目录,不碰用户真实偏好。</summary>
    internal bool SaveCore(string path)
    {
        var tmp = path + ".tmp";
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                System.IO.Directory.CreateDirectory(dir);
            File.WriteAllText(tmp, ToJson());
            File.Move(tmp, path, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write($"保存界面偏好失败: {ex.Message}");
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return false;
        }
    }

    internal static AppPreferences FromJson(string json)
    {
        var prefs = JsonSerializer.Deserialize<AppPreferences>(json, JsonOptions) ?? new AppPreferences();

        // 配置文件是用户能改的,脏数据一律归位,别让它把界面弄坏。
        if (prefs.TerminalFontSize < 8 || prefs.TerminalFontSize > 40)
            prefs.TerminalFontSize = 13;
        if (double.IsNaN(prefs.UiFontSize) || prefs.UiFontSize < 9 || prefs.UiFontSize > 18)
            prefs.UiFontSize = 11.5;
        prefs.TerminalForeground = NormalizeColor(prefs.TerminalForeground, "#D3D3D3");
        prefs.TerminalBackground = NormalizeColor(prefs.TerminalBackground, "#000000");
        // 旧 id(dark/light/contrast)在这里迁到规范 id,未知值回落到默认主题。
        prefs.Theme = ThemeCatalog.Normalize(prefs.Theme) ?? ThemeCatalog.Default;
        prefs.Language = Loc.Normalize(prefs.Language);
        if (!TerminalColorScheme.IsKnown(prefs.TerminalScheme))
            prefs.TerminalScheme = TerminalColorScheme.FollowThemeId;
        prefs.Shortcuts ??= new Dictionary<string, string>();
        prefs.SftpUnsupported ??= new List<string>();
        prefs.SftpUnsupportedEndpoints ??= new List<SftpCapabilityCacheEntry>();
        prefs.MigrateLegacySftpUnsupported(DateTime.UtcNow);
        prefs.HostGroups ??= new List<string>();
        prefs.CollapsedHostGroups ??= new List<string>();
        if (prefs.AgentPanelWidth < 280 || prefs.AgentPanelWidth > 720)
            prefs.AgentPanelWidth = 368;
        if (prefs.ForwardRetryAttempts < ForwardBackoff.MinAttempts || prefs.ForwardRetryAttempts > ForwardBackoff.MaxAttemptsLimit)
            prefs.ForwardRetryAttempts = ForwardBackoff.MaxAttempts;
        if (prefs.ForwardRetryCeilingSeconds < ForwardBackoff.MinCeilingSeconds ||
            prefs.ForwardRetryCeilingSeconds > ForwardBackoff.MaxCeilingSeconds)
            prefs.ForwardRetryCeilingSeconds = ForwardBackoff.DefaultCeilingSeconds;
        if (prefs.SshKeepAliveSeconds < 0 || prefs.SshKeepAliveSeconds > 600)
            prefs.SshKeepAliveSeconds = 30;

        return prefs;
    }

    internal string ToJson()
    {
        lock (_sftpCacheSync)
            NormalizeSftpCache(DateTime.UtcNow);
        return JsonSerializer.Serialize(this, JsonOptions);
    }

    /// <summary>取动作当前的键位:用户改过就用用户的,否则用默认。</summary>
    public string GetShortcut(string actionId, string fallback)
    {
        if (Shortcuts.TryGetValue(actionId, out var value) && !string.IsNullOrWhiteSpace(value))
            return value;
        return fallback;
    }
}
