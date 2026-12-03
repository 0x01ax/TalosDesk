using TalosDesk.Chrome;
using TalosDesk.Views;

namespace TalosDesk;

/// <summary>一个工具页的注册项:树/菜单用的种类、工作区分区、标题、图标。</summary>
public sealed record ToolEntry(
    SessionTree.ToolKind Kind,
    VaultSection? Section,
    string Label,
    string IconKey);

/// <summary>
/// 工具页的单一注册表。
///
/// 菜单、左栏清单、状态栏页名、树↔工作区双向映射、页面标题全部从这里取 ——
/// 增删一个工具页只改这张表,不再散成 6 处映射各自同步(漏一处就出现
/// 「菜单里有这一项但点了没反应」)。
///
/// 表内顺序即菜单/左栏的显示顺序。Sftp 没有工作区分区(走独立视图),Section 为 null。
/// </summary>
public static class ToolCatalog
{
    public static readonly IReadOnlyList<ToolEntry> All = new[]
    {
        new ToolEntry(SessionTree.ToolKind.Monitor, VaultSection.Monitor, "监控", "IconMonitor"),
        new ToolEntry(SessionTree.ToolKind.Local, VaultSection.Local, "本机", "IconSystem"),
        new ToolEntry(SessionTree.ToolKind.NetworkDiagnostics, VaultSection.NetworkDiagnostics, "网络诊断", "IconNetwork"),
        new ToolEntry(SessionTree.ToolKind.NetworkSettings, VaultSection.NetworkSettings, "网络设置", "IconSliders"),
        new ToolEntry(SessionTree.ToolKind.Keys, VaultSection.Keys, "密钥", "IconKey"),
        new ToolEntry(SessionTree.ToolKind.ProxySettings, VaultSection.ProxySettings, "代理设置", "IconProxy"),
        new ToolEntry(SessionTree.ToolKind.PortForwarding, VaultSection.PortForwarding, "端口转发", "IconPort"),
        new ToolEntry(SessionTree.ToolKind.KnownHosts, VaultSection.KnownHosts, "主机指纹", "IconShield"),
        new ToolEntry(SessionTree.ToolKind.Logs, VaultSection.Logs, "运行日志", "IconLogs"),
        new ToolEntry(SessionTree.ToolKind.Sftp, null, "文件传输", "IconSftp"),
    };

    /// <summary>工作区分区 → 树/菜单的工具种类(查不到回 Logs,与旧行为一致)。</summary>
    public static SessionTree.ToolKind ToToolKind(VaultSection section) =>
        All.FirstOrDefault(e => e.Section == section)?.Kind ?? SessionTree.ToolKind.Logs;

    /// <summary>工具种类 → 工作区分区(Sftp 无分区,回 Logs,与旧行为一致)。</summary>
    public static VaultSection ToVaultSection(SessionTree.ToolKind kind) =>
        All.FirstOrDefault(e => e.Kind == kind)?.Section ?? VaultSection.Logs;

    /// <summary>状态栏页名(尚未选页 null 或查不到,都回「工作区」)。</summary>
    public static string PageName(SessionTree.ToolKind? kind) =>
        kind is { } k ? All.FirstOrDefault(e => e.Kind == k)?.Label ?? "工作区" : "工作区";

    /// <summary>工作区页面标题(查不到回空串)。</summary>
    public static string SectionTitle(VaultSection section) =>
        All.FirstOrDefault(e => e.Section == section)?.Label ?? "";
}
