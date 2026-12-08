using TalosDesk.Terminal;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 终端逐行重绘的比对表。这里钉的是「该重画的必须重画」——
/// 漏画一行就是永久花屏,而多画一行只是多花点 CPU。
/// </summary>
public class RowRenderCacheTests
{
    private static Cell[] Text(string text)
    {
        var cells = new Cell[text.Length];
        for (var i = 0; i < text.Length; i++)
            cells[i] = new Cell(text[i]);
        return cells;
    }

    [Fact]
    public void FreshCacheRendersEverySlot()
    {
        var cache = new RowRenderCache();
        cache.Resize(3);

        for (var slot = 0; slot < 3; slot++)
            Assert.True(cache.NeedsRender(slot, slot, Text("abc")));
    }

    [Fact]
    public void UnchangedRowIsSkipped()
    {
        var cache = new RowRenderCache();
        cache.Resize(2);

        var row = Text("hello");
        cache.Store(0, 10, row);

        Assert.False(cache.NeedsRender(0, 10, Text("hello")));
    }

    [Fact]
    public void OneChangedCellForcesRender()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        cache.Store(0, 0, Text("hello"));

        Assert.True(cache.NeedsRender(0, 0, Text("hellp")));
    }

    [Theory]
    [InlineData(1u, 0u, false)]
    [InlineData(0u, 0x102030u, false)]
    [InlineData(0u, 0u, true)]
    public void ColourOrInverseChangeForcesRender(uint fg, uint bg, bool inverse)
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        var plain = new[] { new Cell('a'), new Cell('b') };
        cache.Store(0, 0, plain);

        // 字符一模一样,只有 SGR 属性变了 —— 这种最容易被「只比字符」的写法漏掉。
        var styled = new[] { new Cell('a', fg, bg, inverse), new Cell('b') };
        Assert.True(cache.NeedsRender(0, 0, styled));
    }

    [Fact]
    public void AttributeChangeForcesRender()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        var plain = new[] { new Cell('a'), new Cell('b') };
        cache.Store(0, 0, plain);

        // 字符与颜色都没变,只有粗体/下划线开了 —— 字形和装饰线都得重画。
        var styled = new[]
        {
            new Cell('a', flags: CellFlags.Bold), new Cell('b', flags: CellFlags.Underline),
        };
        Assert.True(cache.NeedsRender(0, 0, styled));
    }

    [Fact]
    public void StoreReusesTheSnapshotBuffer()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        cache.Store(0, 0, Text("abc"));
        // 同长度再存一次:走的是复用缓冲那条路,必须真的把新内容拷进去。
        cache.Store(0, 0, Text("abd"));

        Assert.False(cache.NeedsRender(0, 0, Text("abd")));
        Assert.True(cache.NeedsRender(0, 0, Text("abc")));
    }

    [Fact]
    public void ShiftedAbsoluteRowIsRendered()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        cache.Store(0, 100, Text("same"));

        // 滚了一行:同一个格子位置换成了另一行历史。哪怕内容碰巧一样,按行号也得重画。
        Assert.True(cache.NeedsRender(0, 101, Text("same")));
    }

    [Fact]
    public void ResizeInvalidatesEverything()
    {
        var cache = new RowRenderCache();
        cache.Resize(2);
        cache.Store(0, 0, Text("keep"));
        cache.Store(1, 1, Text("keep"));

        cache.Resize(4);

        // 行数一变,行视觉是新建的:旧记录必须不能再让它们「跳过」。
        for (var slot = 0; slot < 4; slot++)
            Assert.True(cache.NeedsRender(slot, slot, Text("keep")));
    }

    [Fact]
    public void InvalidateAllForcesFullRedraw()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);
        cache.Store(0, 0, Text("abc"));

        cache.InvalidateAll();

        Assert.True(cache.NeedsRender(0, 0, Text("abc")));
    }

    [Fact]
    public void RowWidthChangeForcesRender()
    {
        var cache = new RowRenderCache();
        cache.Resize(1);

        cache.Store(0, 0, Text("abc"));

        // 列数变了(窗口横向拉伸):同样的前缀,行变长了也得重画。
        Assert.True(cache.NeedsRender(0, 0, Text("abcdef")));
    }

    [Fact]
    public void SlotOutsideTheCacheIsAlwaysRendered()
    {
        var cache = new RowRenderCache();
        cache.Resize(2);

        // 防御性约定:越界一律重画,绝不因为「没记录」而跳过。
        Assert.True(cache.NeedsRender(5, 5, Text("x")));
    }
}
