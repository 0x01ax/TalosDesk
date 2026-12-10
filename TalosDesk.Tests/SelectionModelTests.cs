using TalosDesk.Views;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 双栏列表的选中模型。
///
/// 这套规矩用户是靠肌肉记忆使的:Ctrl 加一个、Shift 拉一段、裸击只留一个。
/// 任何一条走样,用户都不会去查文档,只会觉得「这个文件管理器不好用」。
/// </summary>
public class SelectionModelTests
{
    [Fact]
    public void PlainClickKeepsOnlyThatRow()
    {
        var model = new SelectionModel();
        model.Click(3, 10, ctrl: false, shift: false);
        model.Click(5, 10, ctrl: false, shift: false);

        Assert.Equal(1, model.Count);
        Assert.True(model.Contains(5));
        Assert.False(model.Contains(3));
        Assert.Equal(5, model.Anchor);
    }

    [Fact]
    public void CtrlClickAddsThenRemoves()
    {
        var model = new SelectionModel();
        model.Click(2, 10, ctrl: false, shift: false);
        model.Click(4, 10, ctrl: true, shift: false);

        Assert.Equal(2, model.Count);
        Assert.True(model.Contains(2));
        Assert.True(model.Contains(4));

        model.Click(2, 10, ctrl: true, shift: false);

        Assert.Equal(1, model.Count);
        Assert.False(model.Contains(2));
        Assert.True(model.Contains(4));
    }

    /// <summary>Shift 连按两次必须还是「从同一个起点量到当前行」——锚点不许跟着走。</summary>
    [Fact]
    public void ShiftClickExtendsFromAnchorAndKeepsIt()
    {
        var model = new SelectionModel();
        model.Click(2, 10, ctrl: false, shift: false);
        model.Click(6, 10, ctrl: false, shift: true);

        Assert.Equal(new[] { 2, 3, 4, 5, 6 }, model.Ordered());
        Assert.Equal(2, model.Anchor);

        // 往回缩到 4:锚点仍是 2,选段变成 2..4,而不是 2..6 加 4。
        model.Click(4, 10, ctrl: false, shift: true);

        Assert.Equal(new[] { 2, 3, 4 }, model.Ordered());
        Assert.Equal(2, model.Anchor);
    }

    [Fact]
    public void ShiftClickAboveAnchorSelectsBackwards()
    {
        var model = new SelectionModel();
        model.Click(5, 10, ctrl: false, shift: false);
        model.Click(2, 10, ctrl: false, shift: true);

        Assert.Equal(new[] { 2, 3, 4, 5 }, model.Ordered());
    }

    /// <summary>Shift 之前没点过任何行(锚点 -1)时,退化成裸击,不能抛也不能全选。</summary>
    [Fact]
    public void ShiftWithoutAnchorBehavesLikePlainClick()
    {
        var model = new SelectionModel();
        model.Click(3, 10, ctrl: false, shift: true);

        Assert.Equal(new[] { 3 }, model.Ordered());
        Assert.Equal(3, model.Anchor);
    }

    /// <summary>点「..」或删完最后一行的空白处:索引不在清单里,选区必须清空。</summary>
    [Theory]
    [InlineData(-1)]
    [InlineData(10)]
    public void ClickOutsideTheListClears(int index)
    {
        var model = new SelectionModel();
        model.Click(4, 10, ctrl: false, shift: false);

        model.Click(index, 10, ctrl: false, shift: false);

        Assert.True(model.IsEmpty);
        Assert.Equal(-1, model.Anchor);
    }

    [Fact]
    public void SelectAllCoversEverythingInOrder()
    {
        var model = new SelectionModel();
        model.SelectAll(4);

        Assert.Equal(4, model.Count);
        Assert.Equal(new[] { 0, 1, 2, 3 }, model.Ordered());
        Assert.Equal(0, model.Anchor);
    }

    [Fact]
    public void SelectAllOnEmptyListStaysEmpty()
    {
        var model = new SelectionModel();
        model.SelectAll(0);

        Assert.True(model.IsEmpty);
        Assert.Equal(-1, model.Anchor);
        Assert.Empty(model.Ordered());
    }

    /// <summary>换目录:索引指向的是另一批东西了,只能清空。</summary>
    [Fact]
    public void ResetForgetsSelectionAndAnchor()
    {
        var model = new SelectionModel();
        model.Click(1, 5, ctrl: false, shift: false);
        model.Click(3, 5, ctrl: true, shift: false);

        model.Reset();

        Assert.True(model.IsEmpty);
        Assert.Equal(-1, model.Anchor);
    }

    /// <summary>哈希表里的顺序不可信,Ordered 必须是清单顺序。</summary>
    [Fact]
    public void OrderedFollowsRowOrderNotInsertionOrder()
    {
        var model = new SelectionModel();
        model.Click(7, 20, ctrl: false, shift: false);
        model.Click(1, 20, ctrl: true, shift: false);
        model.Click(12, 20, ctrl: true, shift: false);

        Assert.Equal(new[] { 1, 7, 12 }, model.Ordered());
    }
}
