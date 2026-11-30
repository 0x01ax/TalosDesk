using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>并行工具白名单:只读且不共享可变状态才许并;白名单内任何审批档都不拦。</summary>
public class ToolParallelTests
{
    [Theory]
    [InlineData("sftp_read")]
    [InlineData("search_knowledge")]
    [InlineData("read_app_log")]
    [InlineData("app_info")]
    [InlineData("probe_connection")]
    public void ParallelSafeWhitelist(string name)
    {
        Assert.True(ApprovalPolicy.IsParallelSafeTool(name));
        // 并行的前提是不需要审批:三档都放行。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, name, null));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, name, null));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, name, null));
    }

    [Theory]
    [InlineData("sftp_list")]      // SftpClient.ListDirectory 没锁
    [InlineData("read_terminal")] // 屏幕状态在 UI 线程喂
    [InlineData("list_sessions")]
    [InlineData("list_hosts")]
    [InlineData("run_command")]
    [InlineData("sftp_write")]
    public void NotParallelSafe(string name)
    {
        Assert.False(ApprovalPolicy.IsParallelSafeTool(name));
    }
}