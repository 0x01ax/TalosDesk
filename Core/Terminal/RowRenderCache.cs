namespace TalosDesk.Terminal;

/// <summary>
/// 逐行重绘的比对表:记下「这一行现在画的是什么」,下一帧只有真变了才让上层重画。
///
/// 【为什么不是脏标记】
/// 脏标记要在 VT 解析器每个改动格子的地方上报,漏一处就是永久花屏。这里反过来:
/// 每帧拿网格里的实际内容与「上次画出来的内容」比,一样就跳过。
/// 比对是一行几十个结构体的比较,画一行却是几十次 FormattedText 构造 + 绘制调用,
/// 差着一个数量级。顺带的好处是回滚历史被裁掉(绝对行号整体挪位)也不会错:
/// 内容一样就说明画面上本来就是它,跳过的前提永远成立。
/// </summary>
internal sealed class RowRenderCache
{
    /// <summary>没画过的行。用不可能出现的负行号做哨兵。</summary>
    private const int UnknownRow = int.MinValue;

    private int[] _absolute = Array.Empty<int>();
    private Cell[][] _snapshot = Array.Empty<Cell[]>();

    /// <summary>当前跟踪的行数(等于网格行数)。</summary>
    public int Count => _absolute.Length;

    /// <summary>把跟踪行数调成 <paramref name="count"/>。行数一变,所有行都当作没画过。</summary>
    public void Resize(int count)
    {
        count = Math.Max(0, count);
        if (count == Count)
            return;

        _absolute = new int[count];
        _snapshot = new Cell[count][];
        Array.Fill(_absolute, UnknownRow);
    }

    /// <summary>窗口尺寸、DPI、主题色变了:全部作废,下一帧整屏重画。</summary>
    public void InvalidateAll()
    {
        Array.Fill(_absolute, UnknownRow);
        Array.Clear(_snapshot);
    }

    public bool NeedsRender(int slot, int absolute, ReadOnlySpan<Cell> row)
    {
        if ((uint)slot >= (uint)Count)
            return true;
        if (_absolute[slot] != absolute)
            return true;

        var snapshot = _snapshot[slot];
        return snapshot is null || !Same(row, snapshot);
    }

    public void Store(int slot, int absolute, ReadOnlySpan<Cell> row)
    {
        if ((uint)slot >= (uint)Count)
            return;

        _absolute[slot] = absolute;

        // 缓冲能复用就复用:一整屏全变时,每帧 50 行 × 200 列的新数组会把 GC 拖下水。
        var snapshot = _snapshot[slot];
        if (snapshot is null || snapshot.Length != row.Length)
            _snapshot[slot] = row.ToArray();
        else
            row.CopyTo(snapshot);
    }

    /// <summary>
    /// 逐字段比。不直接用 <c>SequenceEqual</c>:<see cref="Cell"/> 没实现
    /// <see cref="IEquatable{T}"/>,走默认比较器会对每个格子装箱再反射比字段。
    /// </summary>
    private static bool Same(ReadOnlySpan<Cell> row, Cell[] snapshot)
    {
        if (row.Length != snapshot.Length)
            return false;

        for (var i = 0; i < snapshot.Length; i++)
        {
            var a = row[i];
            var b = snapshot[i];
            if (a.Ch != b.Ch || a.Fg != b.Fg || a.Bg != b.Bg || a.Inverse != b.Inverse
                || a.Flags != b.Flags)
                return false;
        }

        return true;
    }
}
