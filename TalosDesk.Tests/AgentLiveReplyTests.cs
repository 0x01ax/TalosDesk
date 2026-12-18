using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 流式回复的空白增量:模型只调工具前常发 "\n\n",不能凭纯空白内容建气泡/思考卡,
/// 否则屏上会留下空白圆角框(历史重画时本来就不画空白消息,只有实时流式会残留)。
/// </summary>
public class AgentLiveReplyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\n\n")]
    [InlineData(" \r\n\t")]
    public void BlankAccumulationDoesNotCreateWidget(string? accumulated)
    {
        Assert.False(LiveReplyGate.ShouldCreate(accumulated));
    }

    [Theory]
    [InlineData("开始检查")]
    [InlineData("\n\n开始检查")]
    [InlineData("  sudo 需要密码")]
    public void VisibleAccumulationCreatesWidget(string accumulated)
    {
        Assert.True(LiveReplyGate.ShouldCreate(accumulated));
    }
}
