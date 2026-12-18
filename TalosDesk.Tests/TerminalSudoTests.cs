using TalosDesk.Agent;
using TalosDesk.Hosts;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// run_command 的 sudo 密码提示自动应答:用 SSH 会话保存的登录密码在提示处应答一次,
/// 密码不进返回值;没存密码或密码不对时停手并说明原因,不让模型猜密码。
/// </summary>
public class TerminalSudoTests
{
    private static ToolCall Call(string name, string arguments) => new()
    {
        Function = new FunctionCall { Name = name, Arguments = arguments },
    };

    private static ToolContext Context(FakeTerminal terminal, SshOptions ssh, string sessionId = "s1")
    {
        var session = new HostSession(sessionId, "ubuntu", "SSH", true, terminal, null, ssh);
        return new ToolContext
        {
            Sessions = () => new[] { session },
            ActivePane = () => terminal,
            Settings = new Settings(),
        };
    }

    // ---- 提示识别(纯函数) ----

    [Theory]
    [InlineData("[sudo] password for test: ")]
    [InlineData("some output\r\n[sudo] password for test: ")]
    [InlineData("[sudo] password for test:\r\n")]
    [InlineData("[sudo] test 的密码：")]
    [InlineData("test 的密码: ")]
    [InlineData("password for test:")]
    public void LooksLikeSudoPromptRecognizesPrompts(string screen)
    {
        Assert.True(TerminalTools.LooksLikeSudoPrompt(screen));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("test@ubuntu:~$ ")]
    [InlineData("[sudo] password for test: Sorry, try again.")]
    [InlineData("[sudo] password for test")]
    [InlineData("Password: ")]
    [InlineData("git@github.com's password:")]
    [InlineData("Enter new password:")]
    [InlineData("管理 foo 的密码策略:")]
    public void LooksLikeSudoPromptIgnoresOtherLines(string? screen)
    {
        Assert.False(TerminalTools.LooksLikeSudoPrompt(screen));
    }

    // ---- 端到端:真终端交互用假终端模拟 ----

    [Fact]
    public async Task RunCommandAnswersSudoPromptWithSavedSshPassword()
    {
        var terminal = new FakeTerminal();
        terminal.SetScreen("test@ubuntu:~$ ");
        terminal.OnSend(text =>
        {
            if (text.StartsWith("sudo -v"))
                terminal.Emit("sudo -v\r\n[sudo] password for test: ");
            else if (text == "secret-pass\r")
                terminal.Emit("uid=0(root) gid=0(root)\r\ntest@ubuntu:~$ ");
        });

        // 不传 session:走活动窗格 → 回查同一窗格的 HostSession 取 SSH 凭据。
        var ssh = new SshOptions { Host = "10.0.0.50", User = "test", Password = "secret-pass" };
        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"sudo -v"}"""),
            Context(terminal, ssh), CancellationToken.None);

        Assert.Equal(new[] { "sudo -v\r", "secret-pass\r" }, terminal.Sent);
        Assert.Contains("uid=0(root)", result);
        Assert.DoesNotContain("secret-pass", result);
        Assert.DoesNotContain("sudo 在等密码", result);
    }

    [Fact]
    public async Task RunCommandRedactsPasswordEchoedByTerminal()
    {
        var terminal = new FakeTerminal();
        terminal.SetScreen("test@ubuntu:~$ ");
        terminal.OnSend(text =>
        {
            if (text.StartsWith("sudo apt-get"))
                terminal.Emit("sudo apt-get install -y tigervnc-standalone-server\r\n[sudo] password for test: ");
            else if (text == "secret-pass\r")
                terminal.Emit("secret-pass\r\nReading package lists...\r\ntest@ubuntu:~$ ");
        });

        var ssh = new SshOptions { Host = "10.0.0.50", User = "test", Password = "secret-pass" };
        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"sudo apt-get install -y tigervnc-standalone-server","session":"s1"}"""),
            Context(terminal, ssh), CancellationToken.None);

        Assert.Contains("Reading package lists", result);
        Assert.DoesNotContain("secret-pass", result);
        Assert.Contains("***", result);
    }

    [Fact]
    public async Task RunCommandStopsAfterOneWrongSudoPassword()
    {
        var terminal = new FakeTerminal();
        terminal.SetScreen("test@ubuntu:~$ ");
        terminal.OnSend(text =>
        {
            if (text.StartsWith("sudo id"))
                terminal.Emit("sudo id\r\n[sudo] password for test: ");
            else if (text == "secret-pass\r")
                terminal.Emit("Sorry, try again.\r\n[sudo] password for test: ");
        });

        var ssh = new SshOptions { Host = "10.0.0.50", User = "test", Password = "secret-pass" };
        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"sudo id","session":"s1"}"""),
            Context(terminal, ssh), CancellationToken.None);

        // 密码只答一次,不反复试错。
        Assert.Equal(2, terminal.Sent.Count);
        Assert.Contains("登录密码可能不是 sudo 密码", result);
        Assert.DoesNotContain("secret-pass", result);
    }

    [Fact]
    public async Task RunCommandWithoutSavedPasswordExplainsSudoStop()
    {
        var terminal = new FakeTerminal();
        terminal.SetScreen("test@ubuntu:~$ ");
        terminal.OnSend(text =>
        {
            if (text.StartsWith("sudo id"))
                terminal.Emit("sudo id\r\n[sudo] password for test: ");
        });

        var ssh = new SshOptions { Host = "10.0.0.50", User = "test" };
        var result = await TerminalTools.ExecuteAsync(
            Call("run_command", """{"command":"sudo id","session":"s1"}"""),
            Context(terminal, ssh), CancellationToken.None);

        Assert.Single(terminal.Sent);
        Assert.Contains("没有保存登录密码", result);
    }

    private sealed class FakeTerminal : IAgentTerminal
    {
        private readonly List<Action<string>> _onSend = new();
        private string _screen = "";

        public List<string> Sent { get; } = new();
        public DateTime LastOutputUtc { get; private set; } = DateTime.UtcNow;

        public event Action<string>? TextWritten;

        public void OnSend(Action<string> handler) => _onSend.Add(handler);

        public void SetScreen(string screen) => _screen = screen;

        public void Emit(string text)
        {
            LastOutputUtc = DateTime.UtcNow;
            TextWritten?.Invoke(text);
        }

        public void Send(string text)
        {
            Sent.Add(text);
            foreach (var handler in _onSend)
                handler(text);
        }

        public string ScreenText(int lines) => _screen;
    }
}
