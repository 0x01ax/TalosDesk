using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>run_command 增量采集的纯逻辑:提示符基线/收尾判定/采集上限。</summary>
public class CommandOutputTests
{
    [Fact]
    public void PromptLineOfTakesLastNonEmptyLineTrimmed()
    {
        var screen = "上一行输出\r\nroot@host:~# \r\n";
        Assert.Equal("root@host:~#", CommandOutput.PromptLineOf(screen));
        Assert.Null(CommandOutput.PromptLineOf("  \r\n\t"));
    }

    [Theory]
    [InlineData("root@host:~#", '#')]
    [InlineData("user@box:~$", '$')]
    [InlineData("PS C:\\Users\\admin>", '>')]
    [InlineData("host% ", '%')]
    [InlineData("❯ ", '❯')]
    [InlineData("没有结尾符", null)]
    [InlineData("", null)]
    public void SigilOfRecognizesCommonPromptEndings(string line, char? expected)
    {
        Assert.Equal(expected, CommandOutput.SigilOf(line));
    }

    [Fact]
    public void PromptReturnedMatchesExactLine()
    {
        var output = new CommandOutput();
        output.Append("line1\r\nline2\r\nroot@host:~# ");
        Assert.True(output.PromptReturned("root@host:~#", '#'));
    }

    [Fact]
    public void PromptReturnedAcceptsChangedDirectoryWithSameSigil()
    {
        var output = new CommandOutput();
        // cd 之后提示符中段变了,结尾符没变 —— 仍算收尾。
        output.Append("output\r\nroot@host:/etc# ");
        Assert.True(output.PromptReturned("root@host:~#", '#'));
    }

    [Fact]
    public void LongOutputLineEndingWithSigilIsNotPrompt()
    {
        var output = new CommandOutput();
        output.Append(new string('x', 200) + ">");
        Assert.False(output.PromptReturned("PS C:\\>", '>'));
    }

    [Fact]
    public void EchoedCommandLineIsNotPrompt()
    {
        var output = new CommandOutput();
        output.Append("PS C:\\> 1..60 | ForEach-Object { \"line$_\" }\r\n");
        Assert.False(output.PromptReturned("PS C:\\>", '>'));
    }

    [Fact]
    public void EmptyCaptureHasNoPrompt()
    {
        var output = new CommandOutput();
        Assert.False(output.HasText);
        Assert.False(output.PromptReturned("root@host:~#", '#'));
        Assert.Equal("", output.LastLine());
    }

    [Fact]
    public void AppendCapKeepsTail()
    {
        var output = new CommandOutput();
        output.Append(new string('H', 200_000));
        output.Append(new string('T', 100_000));
        var snapshot = output.Snapshot();
        // 300k 超上限:裁掉最前 44k,保住尾部 256k(156k H + 100k T)。
        Assert.Equal(256_000, snapshot.Length);
        Assert.EndsWith(new string('T', 1000), snapshot);
        Assert.StartsWith("HHHHHHHHHH", snapshot);
    }

    [Fact]
    public void LastLineSkipsTrailingBlankLines()
    {
        var output = new CommandOutput();
        output.Append("a\r\nb\r\n\r\n  \r\n");
        Assert.Equal("b", output.LastLine());
    }
}