namespace TalosDesk.Views;

/// <summary>工作区/左栏工具清单里的工具种类。</summary>
public enum ToolKind
{
    Monitor,
    Local,
    NetworkDiagnostics,
    NetworkSettings,
    Keys,
    ProxySettings,
    PortForwarding,
    Snippets,
    Notes,
    KnownHosts,
    Logs,
    Sftp,
    TalosLink,
}

/// <summary>一个工具页的注册项:种类、工作区分区、标题、图标。</summary>
public sealed record ToolEntry(
    ToolKind Kind,
    VaultSection? Section,
    string Label,
    string IconKey)
{
    /// <summary>当前语言下的展示名(Label 本身是中立原文,静态清单不能提前翻)。</summary>
    public string DisplayLabel => Loc.T(Label);
}

/// <summary>
/// 工具页的单一注册表(对齐 WPF 壳 ToolCatalog)。
/// 菜单、左栏清单、状态栏页名、页面标题都从这里取。
/// Sftp 没有工作区分区(走独立视图),Section 为 null。
/// </summary>
public static class ToolCatalog
{
    public static readonly IReadOnlyList<ToolEntry> All = new[]
    {
        new ToolEntry(ToolKind.Monitor, VaultSection.Monitor, "监控", "IconMonitor"),
        new ToolEntry(ToolKind.Local, VaultSection.Local, "本机", "IconSystem"),
        new ToolEntry(ToolKind.NetworkDiagnostics, VaultSection.NetworkDiagnostics, "网络诊断", "IconNetwork"),
        new ToolEntry(ToolKind.NetworkSettings, VaultSection.NetworkSettings, "网络设置", "IconSliders"),
        new ToolEntry(ToolKind.Keys, VaultSection.Keys, "密钥", "IconKey"),
        new ToolEntry(ToolKind.ProxySettings, VaultSection.ProxySettings, "代理设置", "IconProxy"),
        new ToolEntry(ToolKind.PortForwarding, VaultSection.PortForwarding, "端口转发", "IconPort"),
        new ToolEntry(ToolKind.Snippets, VaultSection.Snippets, "代码片段", "IconSnippet"),
        new ToolEntry(ToolKind.Notes, VaultSection.Notes, "笔记", "IconNote"),
        new ToolEntry(ToolKind.KnownHosts, VaultSection.KnownHosts, "主机指纹", "IconShield"),
        new ToolEntry(ToolKind.Logs, VaultSection.Logs, "运行日志", "IconLogs"),
        new ToolEntry(ToolKind.Sftp, null, "文件传输", "IconSftp"),
        new ToolEntry(ToolKind.TalosLink, VaultSection.TalosLink, "局域网远控", "IconTalosLink")
    };

    /// <summary>工作区分区 → 工具种类(查不到回 Logs,与旧行为一致)。</summary>
    public static ToolKind ToToolKind(VaultSection section) =>
        All.FirstOrDefault(e => e.Section == section)?.Kind ?? ToolKind.Logs;

    /// <summary>工具种类 → 工作区分区(Sftp 无分区,回 Logs)。</summary>
    public static VaultSection ToVaultSection(ToolKind kind) =>
        All.FirstOrDefault(e => e.Kind == kind)?.Section ?? VaultSection.Logs;

    /// <summary>状态栏页名(未选页 null 或查不到,都回「工作区」)。</summary>
    public static string PageName(ToolKind? kind) =>
        kind is { } k ? All.FirstOrDefault(e => e.Kind == k)?.DisplayLabel ?? Loc.T("工作区") : Loc.T("工作区");

    /// <summary>工作区页面标题(查不到回空串)。</summary>
    public static string SectionTitle(VaultSection section) =>
        All.FirstOrDefault(e => e.Section == section)?.DisplayLabel ?? "";
}
