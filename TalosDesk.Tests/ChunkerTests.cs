using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>分块与切词:重叠保上下文、边界优先、中文 bigram。</summary>
public class ChunkerTests
{
    [Fact]
    public void EmptyTextGivesNoChunks() =>
        Assert.Empty(Chunker.Split("   \n  "));

    [Fact]
    public void ShortTextStaysOneChunk()
    {
        var chunks = Chunker.Split("一段不长的运维记录。");
        Assert.Single(chunks);
        Assert.Equal("一段不长的运维记录。", chunks[0]);
    }

    [Fact]
    public void LongTextSplitsWithOverlap()
    {
        // 无边界可找的长文:硬切 800,下一块回头重叠 100。
        var text = string.Concat(Enumerable.Range(0, 2000).Select(i => (char)('a' + i % 26)));
        var chunks = Chunker.Split(text);

        Assert.True(chunks.Count >= 3);
        Assert.Equal(800, chunks[0].Length);
        Assert.Equal(chunks[0][700..], chunks[1][..100]);
        Assert.All(chunks, c => Assert.InRange(c.Length, 1, 800));
    }

    [Fact]
    public void SplitPrefersSentenceBoundary()
    {
        // 句号落在前半段之后:刀口应落在句号后,而不是硬切在 800。
        var text = new string('x', 500) + "。" + new string('y', 600);
        var chunks = Chunker.Split(text);

        Assert.Equal(501, chunks[0].Length);
        Assert.EndsWith("。", chunks[0]);
    }

    [Fact]
    public void EveryCharacterIsCovered()
    {
        var text = string.Concat(Enumerable.Range(0, 3000).Select(i => (char)('a' + i % 26)));
        var chunks = Chunker.Split(text);

        // 重叠拼接后应能还原全文(块间重叠 100)。
        var merged = chunks[0] + string.Concat(chunks.Skip(1).Select(c => c[100..]));
        Assert.Equal(text, merged);
    }

    [Theory]
    [InlineData("SSH port 22", new[] { "ssh", "port", "22" })]
    [InlineData("端口转发", new[] { "端口", "口转", "转发" })]
    [InlineData("改", new[] { "改" })]
    [InlineData("nginx_status", new[] { "nginx_status" })]
    public void TokenizeSplitsWordsAndCjkBigrams(string input, string[] expected) =>
        Assert.Equal(expected, Chunker.Tokenize(input));

    [Fact]
    public void MixedTextFlushesBothSides()
    {
        var tokens = Chunker.Tokenize("改port号");
        Assert.Equal(new[] { "改", "port", "号" }, tokens);
    }

    [Fact]
    public void PunctuationIsDropped() =>
        Assert.Equal(new[] { "ls", "la" }, Chunker.Tokenize("ls -la!"));
}