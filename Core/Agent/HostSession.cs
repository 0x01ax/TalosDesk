using TalosDesk.Hosts;
using TalosDesk.Sessions;

namespace TalosDesk.Agent;

/// <summary>
/// 智能体眼里的一台主机。终端类(SSH/Telnet/串口/本机)给 Terminal,
/// 画面类(RDP/VNC)给 Remote —— 工具按协议挑自己认识的那一半。
/// 两端都是接口:两套壳各用自己的窗格实现,工具层因此只有一份。
/// </summary>
public sealed record HostSession(
    string Id,
    string Title,
    string Protocol,
    bool Alive,
    IAgentTerminal? Terminal,
    IAgentRemote? Remote,
    SshOptions? Ssh);

/// <summary>工具执行上下文。由面板注入,MainWindow 提供会话来源与连接能力。</summary>
public sealed class ToolContext
{
    public required Func<IReadOnlyList<HostSession>> Sessions { get; init; }
    public required Func<IAgentTerminal?> ActivePane { get; init; }
    public required Settings Settings { get; init; }

    /// <summary>
    /// 发起一个新连接(主窗口实现,走内置客户端管线)。返回 false 表示未发起(密码框被取消等)。
    /// 没接时 connect_session 工具回一句人话,不炸。
    /// </summary>
    public Func<DeviceRecord, bool>? Connect { get; init; }

    /// <summary>
    /// 关掉一个会话(主窗口实现:按窗格找到所属标签关掉)。找不到标签返回 false。
    /// 没接时 disconnect_session 工具回一句人话,不炸。
    /// </summary>
    public Func<HostSession, bool>? Disconnect { get; init; }

    /// <summary>
    /// 把某个会话切到前台(主窗口实现:激活它所属的标签)。
    /// 模型操作画面/终端前有时需要先让那一格可见;找不到标签返回 false。
    /// </summary>
    public Func<HostSession, bool>? Focus { get; init; }

    /// <summary>
    /// 任务待办清单更新(面板实现:同步底部待办条与存档)。
    /// update_todos 工具整表覆盖当前清单,空列表表示清空。
    /// </summary>
    public Action<IReadOnlyList<TodoItem>>? UpdateTodos { get; init; }

    /// <summary>
    /// 文件改动记录(SFTP 写类工具批准并执行成功后回调,带增删行数;失败也回调一条失败记录)。
    /// 面板据此刷新变更文件清单并落盘。
    /// </summary>
    public Action<FileChange>? FileChanged { get; init; }

    /// <summary>UI 线程健康描述(UI 壳注入 UiWatchdog.DescribeHealth);self_diagnose 用来报告界面心跳延迟。</summary>
    public Func<string?>? UiHealthProvider { get; init; }
}

public static class HostSessions
{
    /// <summary>
    /// 按 id 或标题找会话。空选择器返回 null(调用方退回活动窗格);
    /// 找不到也返回 null,由工具回一句「没有这个会话」给模型。
    /// </summary>
    public static HostSession? Resolve(IReadOnlyList<HostSession> sessions, string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector))
            return null;

        var trimmed = selector.Trim();
        return sessions.FirstOrDefault(s => s.Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            ?? sessions.FirstOrDefault(s => s.Title.Equals(trimmed, StringComparison.OrdinalIgnoreCase));
    }
}