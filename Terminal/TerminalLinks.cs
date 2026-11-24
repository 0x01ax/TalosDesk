namespace TalosDesk.Terminal;

/// <summary>
/// 终端行里的 URL 识别(Ctrl+点击打开链接用)。
///
/// 纯函数、不碰控件:给一行可见文本和鼠标所在列,回答"这一列是不是压在一条
/// http/https 链接上"。只认带 scheme 的 —— www.xxx 这种裸域名歧义太大
/// (文件名、版本号都长得像),各家终端也只把带 scheme 的当链接。
/// </summary>
internal static class TerminalLinks
{
    /// <summary>
    /// 找 col 所在列压着的链接。命中时给出链接文本和它在行内的列区间(画下划线用)。
    /// </summary>
    internal static bool TryGetUrlAt(string rowText, int col, out string url, out int startCol, out int endCol)
    {
        url = string.Empty;
        startCol = -1;
        endCol = -1;

        if (string.IsNullOrEmpty(rowText) || col < 0 || col >= rowText.Length || !IsUrlChar(rowText[col]))
            return false;

        // 先取 col 所在的"词":向两边长到空白或引号/尖括号这类明确的边界为止。
        var start = col;
        while (start > 0 && IsUrlChar(rowText[start - 1]))
            start--;
        var end = col;
        while (end + 1 < rowText.Length && IsUrlChar(rowText[end + 1]))
            end++;

        // scheme 必须在词的开头,或紧跟在开括号后面 —— "(http://x)" 是文章里的常见形态,
        // 但 "xhttp://" 这种词中冒出来的不算。
        var schemeStart = -1;
        var schemeLength = 0;
        for (var i = start; i + 7 <= end + 1; i++)
        {
            var len = SchemeLengthAt(rowText, i);
            if (len == 0)
                continue;
            if (i != start && rowText[i - 1] is not ('(' or '[' or '{'))
                continue;
            schemeStart = i;
            schemeLength = len;
            break;
        }

        if (schemeStart < 0)
            return false;

        // 行尾的标点不算链接的一部分:"见 http://x/y。" 的句号、"(http://x)" 的右括号。
        var last = end;
        while (last > schemeStart + schemeLength && IsTrailingPunct(rowText[last]))
            last--;

        // scheme 后面至少还要有一个主机字符;鼠标也得落在裁完的区间里。
        if (last <= schemeStart + schemeLength || col < schemeStart || col > last)
            return false;

        url = rowText[schemeStart..(last + 1)];
        startCol = schemeStart;
        endCol = last;
        return true;
    }

    private static int SchemeLengthAt(string text, int i)
    {
        if (i + 8 <= text.Length && string.Compare(text, i, "https://", 0, 8, StringComparison.OrdinalIgnoreCase) == 0)
            return 8;
        if (i + 7 <= text.Length && string.Compare(text, i, "http://", 0, 7, StringComparison.OrdinalIgnoreCase) == 0)
            return 7;
        return 0;
    }

    /// <summary>能出现在链接里的字符:非空白,且不是引号/尖括号/反引号这类明确的包裹符。</summary>
    private static bool IsUrlChar(char c) =>
        !char.IsWhiteSpace(c) && c is not ('"' or '\'' or '<' or '>' or '`' or '|' or '\\' or '^');

    private static bool IsTrailingPunct(char c) =>
        c is '.' or ',' or ';' or ':' or '!' or '?' or ')' or ']' or '}' or '\'' or '"';
}