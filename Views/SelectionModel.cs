namespace TalosDesk.Views;

/// <summary>
/// 双栏文件列表的选中模型:一堆行索引 + 选中集合 + 一个 Shift 锚点。
///
/// 【为什么单独拿出来】
/// 这套「Ctrl 逐个加减 / Shift 从锚点选一段 / 裸击只留当前行」的规矩,
/// SFTP 页面和会话底部那条文件面板各要一份。以前是各自写一遍 ——
/// 两份代码迟早会走样(一边 Shift 保留锚点、另一边不保留,用户的肌肉记忆就废了)。
/// 抽出来之后行为只有一处,还能直接测。
///
/// 【为什么用索引不用行对象】
/// 行对象是 WPF 的 Border,带着可视树和线程亲和;拿它当键既不好测,
/// 也会让「列表重建后旧选中项还在」这种 bug 查不出来。索引很笨,
/// 但列表一变就该清空 —— 这恰好是我们要的语义(见 <see cref="Reset"/>)。
/// </summary>
internal sealed class SelectionModel
{
    private readonly HashSet<int> _selected = new();

    /// <summary>Shift 选段的起点。没有选中时是 -1。</summary>
    public int Anchor { get; private set; } = -1;

    public int Count => _selected.Count;

    public bool IsEmpty => _selected.Count == 0;

    public bool Contains(int index) => _selected.Contains(index);

    /// <summary>
    /// 列表重建(换目录、刷新)后调用。
    ///
    /// 索引只在当前这一份行清单里有效:换了目录还留着旧索引,
    /// 用户按「下载」就会下到隔壁目录里同名的那个文件 —— 宁可清空。
    /// </summary>
    public void Reset()
    {
        _selected.Clear();
        Anchor = -1;
    }

    /// <summary>
    /// 单击某一行。<paramref name="index"/> 为负表示点的是「..」这类导航行(或空白):
    /// 清空选区,与资源管理器一致。
    /// </summary>
    public void Click(int index, int count, bool ctrl, bool shift)
    {
        if (index < 0 || index >= count)
        {
            Reset();
            return;
        }

        if (shift && Anchor >= 0)
        {
            // 【Shift 不动锚点】
            // 连按几次 Shift 时,选区要一直从同一个起点量到当前行 ——
            // 锚点跟着动的话,第二次 Shift 就成了「从上一行开始」。
            _selected.Clear();
            var (lo, hi) = Anchor <= index ? (Anchor, index) : (index, Anchor);
            for (var i = lo; i <= hi; i++)
                _selected.Add(i);
            return;
        }

        if (ctrl)
        {
            if (!_selected.Remove(index))
                _selected.Add(index);
            Anchor = index;
            return;
        }

        _selected.Clear();
        _selected.Add(index);
        Anchor = index;
    }

    /// <summary>Ctrl+A:整栏全选。</summary>
    public void SelectAll(int count)
    {
        _selected.Clear();
        for (var i = 0; i < count; i++)
            _selected.Add(i);

        Anchor = count > 0 ? 0 : -1;
    }

    /// <summary>按行清单顺序把选中的索引交出去 —— 批量传输要稳定顺序,不能是哈希表的随机序。</summary>
    public IReadOnlyList<int> Ordered()
    {
        var indices = new int[_selected.Count];
        _selected.CopyTo(indices);
        Array.Sort(indices);
        return indices;
    }
}
