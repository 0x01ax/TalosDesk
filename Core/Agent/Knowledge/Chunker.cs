using System.Text;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 分块与切词。纯函数,单独钉测试。
///
/// 分块约 800 字符、重叠 100,优先在段落/句子边界下刀 ——
/// 重叠是为了保住跨块的上下文,边界优先是为了不把一句话拦腰切断。
/// </summary>
public static class Chunker
{
    public static IReadOnlyList<string> Split(string text, int size = 800, int overlap = 100)
    {
        var normalized = text.ReplaceLineEndings("\n").Trim();
        if (normalized.Length == 0)
            return Array.Empty<string>();

        var chunks = new List<string>();
        var start = 0;

        while (start < normalized.Length)
        {
            var end = Math.Min(start + size, normalized.Length);

            if (end < normalized.Length)
            {
                // 在后半段里找最近的段落/句子边界;找不到就硬切。
                var cut = LastBoundary(normalized, start + size / 2, end);
                if (cut > start)
                    end = cut;
            }

            var chunk = normalized[start..end].Trim();
            if (chunk.Length > 0)
                chunks.Add(chunk);

            if (end >= normalized.Length)
                break;

            var next = end - overlap;
            start = next > start ? next : end;
        }

        return chunks;
    }

    private static int LastBoundary(string text, int from, int to)
    {
        for (var i = to - 1; i >= from; i--)
        {
            if (text[i] is '\n' or '。' or '！' or '？' or '.' or ';' or '；')
                return i + 1;
        }
        return -1;
    }

    /// <summary>
    /// 检索切词:英文/数字按词,中文按二元组(bigram)。
    /// 中文没有空格分词,二元组是零依赖下命中率与体积的平衡点 ——
    /// 「端口转发」切成「端口」「口转」「转发」,查询词同样切,就能对上。
    /// </summary>
    public static IReadOnlyList<string> Tokenize(string text)
    {
        var tokens = new List<string>();
        var word = new StringBuilder();
        var cjk = new StringBuilder();

        void FlushWord()
        {
            if (word.Length > 0)
            {
                tokens.Add(word.ToString());
                word.Clear();
            }
        }

        void FlushCjk()
        {
            if (cjk.Length == 1)
            {
                tokens.Add(cjk.ToString());
            }
            else if (cjk.Length > 1)
            {
                var run = cjk.ToString();
                for (var i = 0; i + 1 < run.Length; i++)
                    tokens.Add(run.Substring(i, 2));
            }
            cjk.Clear();
        }

        foreach (var c in text.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_')
            {
                FlushCjk();
                word.Append(c);
            }
            else if (c >= 0x4E00 && c <= 0x9FFF)
            {
                FlushWord();
                cjk.Append(c);
            }
            else
            {
                FlushWord();
                FlushCjk();
            }
        }

        FlushWord();
        FlushCjk();
        return tokens;
    }
}