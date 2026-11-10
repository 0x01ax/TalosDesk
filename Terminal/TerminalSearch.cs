namespace TalosDesk.Terminal;

/// <summary>一处命中:绝对行号(0 = 最早的历史行),起始与结束列都按屏幕格算,含两端。</summary>
public readonly record struct SearchHit(int Row, int StartCol, int EndCol)
{
    /// <summary>覆盖的格数,画高亮时直接乘格宽。</summary>
    public int Width => EndCol - StartCol + 1;
}

/// <summary>
/// 在 VtScreen 现有的格子里找子串,历史与当前屏幕一起找。
///
/// 为什么不干脆对 RowText 做 IndexOf:宽字符占两格,RowText 把第二格(continuation)丢掉以后,
/// 字符串下标和屏幕列号就对不上了。一行里只要出现过一个中文,它后面所有命中的高亮都会偏出去。
/// 所以这里一边取字符一边记下它来自哪一列。
/// </summary>
public static class TerminalSearch
{
    /// <summary>命中上限。真到这一步说明查的是 "e" 这种遍地都是的东西,再多也翻不完。</summary>
    private const int MaxHits = 5000;

    public static List<SearchHit> Find(VtScreen screen, string query)
    {
        var hits = new List<SearchHit>();
        if (string.IsNullOrEmpty(query))
            return hits;

        var capacity = Math.Max(screen.Cols, 1);
        var chars = new char[capacity];
        var columns = new int[capacity];

        for (var rowIndex = 0; rowIndex < screen.TotalRows; rowIndex++)
        {
            var row = screen.RowAt(rowIndex);
            if (row.IsEmpty)
                continue;

            var count = 0;
            for (var col = 0; col < row.Length && count < capacity; col++)
            {
                if (row[col].IsContinuation)
                    continue;
                chars[count] = row[col].Ch;
                columns[count] = col;
                count++;
            }

            // 行尾空白不参与匹配:否则查一个空格,每行空行都算命中。
            while (count > 0 && chars[count - 1] == ' ')
                count--;

            if (count < query.Length)
                continue;

            var text = new ReadOnlySpan<char>(chars, 0, count);
            var from = 0;
            while (from + query.Length <= count)
            {
                var found = text[from..].IndexOf(query, StringComparison.OrdinalIgnoreCase);
                if (found < 0)
                    break;

                var start = from + found;
                var last = start + query.Length - 1;

                // 命中的末尾是宽字符时,把它的后半格一起算进来,不然高亮会缺半个字。
                var endCol = columns[last];
                if (endCol + 1 < row.Length && row[endCol + 1].IsContinuation)
                    endCol++;

                hits.Add(new SearchHit(rowIndex, columns[start], endCol));
                if (hits.Count >= MaxHits)
                    return hits;

                // 不重叠往后找:"aaa" 里查 "aa" 只算一处,翻起来才不会原地打转。
                from = start + query.Length;
            }
        }

        return hits;
    }
}
