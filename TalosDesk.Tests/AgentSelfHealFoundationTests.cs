using TalosDesk.Agent;
using TalosDesk.Agent.Knowledge;
using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 自我诊断/自我修复的地基契约:显式会话指错绝不落到活动窗格;
/// exec_command 与 run_command 走同一套命令安全信封;自诊断工具只读放行;
/// 改变系统提示的守则写入不再冒充只读,且守则提示带 id 便于回滚。
/// </summary>
public class AgentSelfHealFoundationTests
{
    private static ToolCall Call(string name, string arguments) => new()
    {
        Function = new FunctionCall { Name = name, Arguments = arguments },
    };

    [Fact]
    public async Task RunCommandWithUnknownExplicitSessionDoesNotTouchActivePane()
    {
        var active = new ProbeTerminal("active@s1:~$ ");
        var session = new HostSession("s1", "web-1", "ssh", true, active, null,
            new SshOptions { Host = "10.0.0.1", User = "root" });
        var context = new ToolContext
        {
            Sessions = () => new[] { session },
            ActivePane = () => active,
            Settings = new Settings(),
        };

        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"touch /tmp/should-not-run","session":"missing"}"""),
            context, CancellationToken.None);

        Assert.Empty(active.Sent);
        Assert.Contains("missing", result);
        Assert.Contains("没有", result);
    }

    [Fact]
    public async Task RunCommandOnNonTerminalExplicitSessionDoesNotFallBackToActivePane()
    {
        var active = new ProbeTerminal("local$ ");
        var sessions = new[]
        {
            new HostSession("s1", "local", "ssh", true, active, null,
                new SshOptions { Host = "10.0.0.1", User = "root" }),
            new HostSession("s2", "win-rdp", "rdp", true, null, null, null),
        };
        var context = new ToolContext
        {
            Sessions = () => sessions,
            ActivePane = () => active,
            Settings = new Settings(),
        };

        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"whoami","session":"s2"}"""),
            context, CancellationToken.None);

        Assert.Empty(active.Sent);
        Assert.Contains("s2", result);
    }

    [Fact]
    public async Task ReadTerminalWithUnknownExplicitSessionDoesNotReadActivePane()
    {
        var active = new ProbeTerminal("SECRET-ON-ACTIVE-SCREEN$ ");
        var session = new HostSession("s1", "web-1", "ssh", true, active, null, null);
        var context = new ToolContext
        {
            Sessions = () => new[] { session },
            ActivePane = () => active,
            Settings = new Settings(),
        };

        var result = await TerminalTools.ExecuteAsync(
            Call("read_terminal", """{"session":"missing"}"""),
            context, CancellationToken.None);

        Assert.DoesNotContain("SECRET-ON-ACTIVE-SCREEN", result);
        Assert.Contains("missing", result);
    }

    [Fact]
    public void ExecCommandUsesSameShellSafetyEnvelopeAsRunCommand()
    {
        Assert.Equal(RiskClass.ReadOnly, ApprovalPolicy.Assess("exec_command", "ls -la").Class);
        Assert.Equal(RiskClass.Destructive, ApprovalPolicy.Assess("exec_command", "rm -rf /tmp/x").Class);
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "exec_command", "ls"));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "exec_command", "ls"));
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Auto, "exec_command", "reboot"));
    }

    [Fact]
    public void SelfDiagnoseIsRegisteredAndReadOnly()
    {
        Assert.Contains(DiagTools.Specs, s => s.Name == "self_diagnose");
        foreach (var mode in new[] { ApprovalMode.Manual, ApprovalMode.Smart, ApprovalMode.Auto })
            Assert.False(ApprovalPolicy.NeedsApproval(mode, "self_diagnose", null));
    }

    [Fact]
    public void SaveLessonIsReversibleWriteNotReadOnly()
    {
        Assert.Equal(RiskClass.Reversible, ApprovalPolicy.Assess("save_lesson", "{}").Class);
        Assert.True(ApprovalPolicy.NeedsApproval(ApprovalMode.Manual, "save_lesson", "{}"));
        Assert.False(ApprovalPolicy.NeedsApproval(ApprovalMode.Smart, "save_lesson", "{}"));
    }

    [Fact]
    public void LessonPromptIncludesIdsSoAgentCanRollBackBadRule()
    {
        var store = new LessonStore
        {
            Lessons = new List<Lesson>
            {
                new() { Id = "abc123def456", Text = "先查代理", Enabled = true },
            },
        };

        Assert.Contains("abc123def456", store.BuildPromptSection());
    }

    [Theory]
    [InlineData("""{"action":"list"}""", RiskClass.ReadOnly)]
    [InlineData("""{"action":"disable","id":"abc"}""", RiskClass.Reversible)]
    [InlineData("""{"action":"enable","id":"abc"}""", RiskClass.Reversible)]
    [InlineData("""{}""", RiskClass.Destructive)]
    public void ManageLessonsRiskDependsOnAction(string payload, RiskClass expected)
    {
        Assert.Equal(expected, ApprovalPolicy.Assess("manage_lessons", payload).Class);
    }

    private sealed class ProbeTerminal(string screen) : IAgentTerminal
    {
        public DateTime LastOutputUtc { get; private set; } = DateTime.UtcNow;
        public List<string> Sent { get; } = new();
        public event Action<string>? TextWritten { add { } remove { } }
        public void Send(string text) => Sent.Add(text);
        public string ScreenText(int lines) => screen;
    }
}
