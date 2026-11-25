using System.Net.Http;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>瞬时错误重试:哪些错值得重、退避延时怎么算。判定是纯函数,钉死。</summary>
public class ChatRetryTests
{
    [Theory]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(503, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(404, false)]
    public void ClassifiesHttpErrors(int status, bool transient)
    {
        var ex = new ChatHttpException(status, "body");
        Assert.Equal(transient, ChatRetry.IsTransient(ex));
    }

    [Fact]
    public void NetworkErrorsAreTransientButTimeoutIsNot()
    {
        Assert.True(ChatRetry.IsTransient(new HttpRequestException("connection reset")));
        Assert.True(ChatRetry.IsTransient(new System.IO.IOException("stream closed")));
        // 超时已经白等了一轮,再等代价太大,不重。
        Assert.False(ChatRetry.IsTransient(new InvalidOperationException("请求模型超时")));
        Assert.False(ChatRetry.IsTransient(new OperationCanceledException()));
    }

    [Fact]
    public void BackoffIncreasesWithoutRetryAfter()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), ChatRetry.DelayFor(1, null));
        Assert.Equal(TimeSpan.FromSeconds(3), ChatRetry.DelayFor(2, null));
    }

    [Fact]
    public void RetryAfterWinsAndIsClamped()
    {
        Assert.Equal(TimeSpan.FromSeconds(7), ChatRetry.DelayFor(1, 7));
        Assert.Equal(TimeSpan.FromSeconds(1), ChatRetry.DelayFor(1, 0));
        Assert.Equal(TimeSpan.FromSeconds(30), ChatRetry.DelayFor(1, 600));
    }
}