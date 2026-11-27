using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 审批三档 + 只读判定 + 危险模式。这是模型碰主机前的最后一道闸:
/// 判宽了放跑危险命令,判严了什么都问 —— 两边都要钉住。
/// </summary>
public class ApprovalPolicyTests
{
    // ---- 模式解析 ----

    [Theory]
    [InlineData("manual", ApprovalMode.Manual)]
    [InlineData("smart", ApprovalMode.Smart)]
    [InlineData("auto", ApprovalMode.Auto)]
    [InlineData("乱填的", ApprovalMode.Manual)]
    [InlineData(null, ApprovalMode.Manual)]
    public void ModeParsingDefaultsToManual(string? id, ApprovalMode expected) =>
        Assert.Equal(expected, ApprovalPolicy.ParseMode(id));

    [Theory]
    [InlineData(ApprovalMode.Manual, "manual")]
    [InlineData(ApprovalMode.Smart, "smart")]
    [InlineData(ApprovalMode.Auto, "auto")]
    public void ModeIdRoundTrips(ApprovalMode mode, string id)
    {
        Assert.Equal(id, ApprovalPolicy.ModeId(mode));
        Assert.Equal(mode, ApprovalPolicy.ParseMode(ApprovalPolicy.ModeId(mode)));
    }

    // ---- 只读工具 ----

    [Theory]
    [InlineData("read_terminal")]
    [InlineData("list_sessions")]
    [InlineData("sftp_list")]
    [InlineData("sftp_read")]
    [InlineData("remote_screenshot")]
    [InlineData("search_knowledge")]
    public void ReadOnlyToolsNeverNeedApproval(string tool)
    {
        foreach (var mode in new[] { ApprovalMode.Manual, ApprovalMode.Smart, ApprovalMode.Auto })
            Assert.False(ApprovalPolicy.NeedsApproval(mode, tool, null));
    }

    // ---- 三档行为 ----

    [Fact]
    public void ManualConfirmsEveryWrite()
    {
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "run_command", "ls"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "sftp_write", "{}"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "remote_click", "{}"));
    }

    [Fact]
    public void SmartPassesReadOnlyCommandsOnly()
    {
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "run_command", "cat /etc/hosts"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "run_command", "systemctl restart nginx"));
        // 非命令类写操作在智能档也要确认。
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "sftp_upload", "{}"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "sftp_write", "{}"));
    }

    [Fact]
    public void SmartPassesScreenOperationsAndConnect()
    {
        // 屏幕操作是助手代替用户的手:看得见、随时能停,智能档不逐条问。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "remote_key", "{\"keys\":\"enter\"}"));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "remote_type", "{\"text\":\"cmd\"}"));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "remote_click", "{}"));
        // 发起连接走应用自己的凭据弹窗,智能档也不拦。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "connect_session", "{}"));
    }

    [Fact]
    public void SmartStillConfirmsDisconnect()
    {
        // 断开不可撤销,智能档照旧拦一道;人工档更不用说了。
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "disconnect_session", "{\"session\":\"s2\"}"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "disconnect_session", "{\"session\":\"s2\"}"));
        // 自动档只看危险模式,会话 id 不命中。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "disconnect_session", "{\"session\":\"s2\"}"));
    }

    [Fact]
    public void AutoPassesEverythingExceptDangerous()
    {
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "run_command", "systemctl restart nginx"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "sftp_write", "{}"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "run_command", "rm -rf /data"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "run_command", "reboot"));
    }

    [Theory]
    [InlineData("sftp_write")]
    [InlineData("sftp_upload")]
    [InlineData("sftp_download")]
    [InlineData("sftp_mkdir")]
    [InlineData("sftp_delete")]
    [InlineData("sftp_rename")]
    [InlineData("sftp_unknown")]
    public void EverySftpWriteNeedsApprovalInEveryMode(string tool)
    {
        foreach (var mode in new[] { ApprovalMode.Manual, ApprovalMode.Smart, ApprovalMode.Auto })
            Assert.True(ApprovalPolicy.NeedsApproval(mode, tool, "rm -rf /"));
    }

    // ---- 只读命令判定 ----

    [Theory]
    [InlineData("ls -la")]
    [InlineData("cat /var/log/syslog")]
    [InlineData("ps aux | grep nginx")]
    [InlineData("df -h && free -m")]
    [InlineData("systemctl status nginx")]
    [InlineData("git log --oneline")]
    [InlineData("docker ps")]
    [InlineData("kubectl get pods")]
    [InlineData("Get-Process")]
    [InlineData("ipconfig /all")]
    [InlineData("dir C:\\")]
    [InlineData("show version")]
    [InlineData("display interface")]
    public void ReadOnlyCommandsAreRecognized(string command) =>
        Assert.True(ApprovalPolicy.IsReadOnlyCommand(command));

    [Theory]
    // Linux 排查常见的文本管道:每段都只读 stdin/stdout。
    [InlineData("lastb | head -30")]
    [InlineData("lastb | wc -l")]
    [InlineData("lastb | awk '{print $1}' | sort | uniq -c | sort -rn | head -10")]
    [InlineData("echo \"=== 失败登录总数 ===\"; lastb | wc -l")]
    [InlineData("cat /var/log/auth.log | grep Failed | awk '{print $11}' | sort | uniq -c")]
    [InlineData("sudo lastb | wc -l")]
    [InlineData("sed -n '1,10p' app.log")]
    // 串口/网络设备控制台:show/display 管道过滤词。
    [InlineData("show ip route | include 10.0")]
    [InlineData("display interface brief | exclude DOWN")]
    // Windows/PowerShell 只读补遗。
    [InlineData("tasklist | findstr chrome")]
    [InlineData("Get-Process | sort-object cpu | select-object -first 5")]
    [InlineData("query user")]
    public void PipelineAndConsoleReadOnlyCommandsAreRecognized(string command) =>
        Assert.True(ApprovalPolicy.IsReadOnlyCommand(command));

    [Theory]
    [InlineData("sed -i s/a/b/ app.conf")]
    [InlineData("sed --in-place s/a/b/ app.conf")]
    [InlineData("sudo rm -rf /data")]
    [InlineData("sudo systemctl restart nginx")]
    public void SedInPlaceAndSudoWritesAreNotReadOnly(string command) =>
        Assert.False(ApprovalPolicy.IsReadOnlyCommand(command));

    [Fact]
    public void SmartPassesCommonLinuxPipelines()
    {
        // 智能档下 Linux 排查管道不再逐条弹确认。
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "run_command",
            "lastb | awk '{print $1}' | sort | uniq -c | sort -rn | head -10"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "run_command", "sed -i s/a/b/ f"));
    }

    [Theory]
    [InlineData("rm file")]
    [InlineData("systemctl restart nginx")]
    [InlineData("ls > out.txt")]
    [InlineData("cat a >> b")]
    [InlineData("echo `whoami`")]
    [InlineData("echo $(id)")]
    [InlineData("ls | tee out.txt")]
    [InlineData("ls && rm x")]
    [InlineData("git commit -m x")]
    [InlineData("")]
    [InlineData("   ")]
    public void WriteOrUnsafeCommandsAreNotReadOnly(string command) =>
        Assert.False(ApprovalPolicy.IsReadOnlyCommand(command));

    // ---- 名单扩充:排查刚需查询走快路径,写子命令仍拦 ----

    [Theory]
    [InlineData("fail2ban-client status sshd")]
    [InlineData("fail2ban-client get sshd bantime")]
    [InlineData("iptables -L -n")]
    [InlineData("iptables -S")]
    [InlineData("ufw status numbered")]
    [InlineData("firewall-cmd --list-all")]
    [InlineData("systemctl cat nginx")]
    [InlineData("crontab -l")]
    [InlineData("ip addr show")]
    [InlineData("ip route")]
    [InlineData("docker inspect web")]
    [InlineData("kubectl logs web-0")]
    [InlineData("redis-cli info memory")]
    [InlineData("npm ls --depth=0")]
    [InlineData("pip show requests")]
    [InlineData("Test-Connection 10.0.0.1")]
    public void OpsQueryCommandsAreReadOnly(string command) =>
        Assert.True(ApprovalPolicy.IsReadOnlyCommand(command));

    [Theory]
    [InlineData("fail2ban-client unban 1.2.3.4")]
    [InlineData("iptables -F")]
    [InlineData("ufw disable")]
    [InlineData("ip link set eth0 up")]
    [InlineData("route add 10.0.0.0 mask 255.0.0.0 1.2.3.4")]
    [InlineData("hostnamectl set-hostname x")]
    [InlineData("timedatectl set-time 2026-01-01")]
    [InlineData("ifconfig eth0 up")]
    [InlineData("crontab -r")]
    [InlineData("find . -delete")]
    [InlineData("find . -exec rm {} ;")]
    [InlineData("sort -o out.txt in.txt")]
    [InlineData("dmesg -c")]
    [InlineData("history -c")]
    public void WriteSubcommandsAndSwitchesAreNotReadOnly(string command) =>
        Assert.False(ApprovalPolicy.IsReadOnlyCommand(command));

    // ---- 危险模式 ----

    [Theory]
    [InlineData("rm -rf /")]
    [InlineData("rm -fr /data")]
    [InlineData("rm -r -f /data")]
    [InlineData("mkfs.ext4 /dev/sdb1")]
    [InlineData("dd if=/dev/zero of=/dev/sda")]
    [InlineData("reboot")]
    [InlineData("shutdown -h now")]
    [InlineData("format D:")]
    [InlineData("del /s C:\\temp")]
    [InlineData("Remove-Item C:\\x -Recurse")]
    [InlineData("Restart-Computer")]
    [InlineData("drop database prod")]
    [InlineData("truncate table users")]
    [InlineData("reg delete HKLM\\x")]
    [InlineData(":(){ :|:& };:")]
    [InlineData("kill -9 1")]
    public void DangerousCommandsAreFlagged(string command) =>
        Assert.True(ApprovalPolicy.IsDangerous(command));

    [Theory]
    [InlineData("ls -la")]
    [InlineData("rm single-file.txt")]
    [InlineData("systemctl restart nginx")]
    [InlineData("echo hello")]
    [InlineData("")]
    public void OrdinaryCommandsAreNotDangerous(string command) =>
        Assert.False(ApprovalPolicy.IsDangerous(command));
}