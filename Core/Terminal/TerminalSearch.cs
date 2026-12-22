using System.Text;
using System.Text.RegularExpressions;

namespace TalosDesk.Terminal;

/// <summary>一处命中:起始行号(0 = 最早的历史行)、起止列与结束行,列按屏幕格算,含两端。</summary>
public readonly record struct SearchHit(int Row, int StartCol, int EndRow, int EndCol)
{
    /// <summary>单行命中占用的格数。</summary>
    public int Width => EndCol - StartCol + 1;

    public bool SpansLines => EndRow > Row;
}

/// <summary>查找方式。默认仍是原来的"不分大小写的固定子串、不跨行"。</summary>
public readonly record struct TerminalSearchOptions(bool Regex = false, bool CrossLine = false, bool WholeWord = false);

/// <summary>
/// 在 VtScreen 现有的格子里找子串/正则,历史与当前屏幕一起找。
///
/// 为什么不干脆对 RowText 做 IndexOf:宽字符占两格,RowText 把第二格(continuation)丢掉以后,
/// 字符串下标和屏幕列号就对不上了。一行里只要出现过一个中文,它后面所有命中的高亮都会偏出去。
/// 所以这里一边取字符一边记下它来自哪一列。
/// </summary>
public static class TerminalSearch
{
    /// <summary>命中上限。真到这一步说明查的是 "e" 这种遍地都是的东西,再多也翻不完。</summary>
    private const int MaxHits = 5000;

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    public static List<SearchHit> Find(VtScreen screen, string query, TerminalSearchOptions options = default)
    {
        var hits = new List<SearchHit>();
        if (string.IsNullOrEmpty(query))
            return hits;

        var buffer = Build(screen, options);
        if (buffer.Text.Length == 0)
            return hits;

        var text = buffer.Text.ToString();
        if (options.Regex)
        {
            Regex regex;
            try
            {
                var regexOptions = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
                if (options.CrossLine)
                    regexOptions |= RegexOptions.Multiline | RegexOptions.Singleline;
                regex = new Regex(query, regexOptions, TimeSpan.FromSeconds(1));
            }
            catch (ArgumentException)
            {
                return hits; // 正则写错了:当作没有命中,不把界面弄崩
            }

            try
            {
                if (options.CrossLine)
                {
                    FindRegex(regex, buffer, text, 0, buffer.Text.Length, options.WholeWord, hits);
                }
                else
                {
                    foreach (var (start, length) in buffer.Lines)
                    {
                        FindRegex(regex, buffer, text, start, length, options.WholeWord, hits);
                        if (hits.Count >= MaxHits)
                            return hits;
                    }
                }
            }
            catch (RegexMatchTimeoutException)
            {
                // 回溯炸了:保留已找到的,别把界面卡住
            }

            return hits;
        }

        if (options.CrossLine)
        {
            FindPlain(text, buffer, 0, buffer.Text.Length, query, options.WholeWord, hits);
        }
        else
        {
            foreach (var (start, length) in buffer.Lines)
            {
                FindPlain(text, buffer, start, length, query, options.WholeWord, hits);
                if (hits.Count >= MaxHits)
                    return hits;
            }
        }

        return hits;
    }

    private sealed class Buffer
    {
        public readonly StringBuilder Text = new();
        public readonly List<int> Rows = new();
        public readonly List<int> StartCols = new();
        public readonly List<int> EndCols = new();

        /// <summary>非跨行模式下每一行在 Text 里的起止(不含分隔符)。</summary>
        public readonly List<(int Start, int Length)> Lines = new();

        public void Append(char ch, int row, int startCol, int endCol)
        {
            Text.Append(ch);
            Rows.Add(row);
            StartCols.Add(startCol);
            EndCols.Add(endCol);
        }
    }

    private static Buffer Build(VtScreen screen, TerminalSearchOptions options)
    {
        var buffer = new Buffer();
        var capacity = Math.Max(screen.Cols, 1);
        var chars = new char[capacity];
        var columns = new int[capacity];
        var endColumns = new int[capacity];

        for (var rowIndex = 0; rowIndex < screen.TotalRows; rowIndex++)
        {
            var row = screen.RowAt(rowIndex);
            var count = 0;
            for (var col = 0; col < row.Length && count < capacity; col++)
            {
                if (row[col].IsContinuation)
                    continue;
                chars[count] = row[col].Ch;
                columns[count] = col;
                // 命中的末尾是宽字符时,把它的后半格一起算进来,不然高亮会缺半个字。
                endColumns[count] = col + 1 < row.Length && row[col + 1].IsContinuation ? col + 1 : col;
                count++;
            }

            // 行尾空白不参与匹配:否则查一个空格,每行空行都算命中。
            while (count > 0 && chars[count - 1] == ' ')
                count--;

            if (!options.CrossLine)
            {
                var lineStart = buffer.Text.Length;
                AppendRow(buffer, chars, columns, endColumns, count, rowIndex);
                buffer.Lines.Add((lineStart, count));
                continue;
            }

            AppendRow(buffer, chars, columns, endColumns, count, rowIndex);

            if (options.Regex)
            {
                // 写满整行的是自动折行,拼成同一个逻辑行;否则补一个换行给正则当 \n 用。
                var fullRow = row.Length > 0 && row[^1].Ch != ' ';
                if (!fullRow)
                    buffer.Append('\n', -1, -1, -1);
            }
        }

        return buffer;
    }

    private static void AppendRow(Buffer buffer, char[] chars, int[] columns, int[] endColumns, int count, int rowIndex)
    {
        for (var i = 0; i < count; i++)
            buffer.Append(chars[i], rowIndex, columns[i], endColumns[i]);
    }

    private static void FindPlain(string text, Buffer buffer, int start, int length, string query, bool wholeWord,
        List<SearchHit> hits)
    {
        if (length < query.Length)
            return;

        var end = start + length;
        var from = start;
        while (from + query.Length <= end)
        {
            var found = text.AsSpan(from, end - from).IndexOf(query.AsSpan(), StringComparison.OrdinalIgnoreCase);
            if (found < 0)
                break;

            var matchStart = from + found;
            var matchEnd = matchStart + query.Length;
            if (wholeWord && !IsWholeWord(text, matchStart, matchEnd, start, end))
            {
                from = matchStart + 1;
                continue;
            }

            AddHit(buffer, hits, matchStart, matchEnd - 1);
            if (hits.Count >= MaxHits)
                return;

            // 不重叠往后找:"aaa" 里查 "aa" 只算一处,翻起来才不会原地打转。
            from = matchEnd;
        }
    }

    private static void FindRegex(Regex regex, Buffer buffer, string text, int start, int length, bool wholeWord,
        List<SearchHit> hits)
    {
        if (length == 0)
            return;

        var end = start + length;
        foreach (var match in regex.EnumerateMatches(text.AsSpan(start, length)))
        {
            if (match.Length == 0)
                continue;

            var matchStart = start + match.Index;
            var matchEnd = matchStart + match.Length;

            // 匹配里带的换行没有格子可画,收到两端真正落在格子上的字符。
            var first = matchStart;
            while (first < matchEnd && buffer.Rows[first] < 0)
                first++;
            var last = matchEnd - 1;
            while (last >= first && buffer.Rows[last] < 0)
                last--;
            if (first > last)
                continue;

            if (wholeWord && !IsWholeWord(text, first, last + 1, start, end))
                continue;

            AddHit(buffer, hits, first, last);
            if (hits.Count >= MaxHits)
                return;
        }
    }

    private static bool IsWholeWord(string text, int start, int endExclusive, int boundStart, int boundEnd)
    {
        if (start > boundStart && IsWordChar(text[start - 1]))
            return false;
        if (endExclusive < boundEnd && IsWordChar(text[endExclusive]))
            return false;
        return true;
    }

    private static void AddHit(Buffer buffer, List<SearchHit> hits, int first, int last)
    {
        hits.Add(new SearchHit(
            buffer.Rows[first],
            buffer.StartCols[first],
            buffer.Rows[last],
            buffer.EndCols[last]));
    }
}
