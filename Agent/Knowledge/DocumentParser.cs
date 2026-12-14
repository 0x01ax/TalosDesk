using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 上传资料 → 纯文本。
/// txt/md/log/json/xml/yaml/ini 等纯文本直读;csv 引号感知逐行转文本;
/// html 去标签;PDF 走 PdfPig;docx 自解 zip+XML(零依赖)。
/// 解析失败抛带原因的异常,由管理窗口显示给用户。
/// </summary>
public static class DocumentParser
{
    static DocumentParser()
    {
        // GBK/GB18030 在 .NET 里要单独注册 provider,否则 GetEncoding 直接抛。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
    }

    public static readonly string[] SupportedExtensions =
        { ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yaml", ".yml",
          ".ini", ".conf", ".config", ".html", ".htm", ".pdf", ".docx" };

    /// <summary>文件选择器的过滤串。</summary>
    public const string FileDialogFilter =
        "支持的资料|*.txt;*.md;*.log;*.csv;*.json;*.xml;*.yaml;*.yml;*.ini;*.conf;*.config;*.html;*.htm;*.pdf;*.docx|所有文件|*.*";

    /// <summary>这个扩展名能入库吗(拖拽/文件夹批量导入时逐个问)。</summary>
    public static bool IsSupported(string path) =>
        SupportedExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    /// <summary>单文件大小护栏:整读入内存,超大文件先拒,免得撑爆进程。</summary>
    private const long MaxFileBytes = 64 * 1024 * 1024;

    public static string ExtractText(string path)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxFileBytes)
            throw new InvalidOperationException(
                $"文件过大({length / 1024 / 1024} MB),超过 {MaxFileBytes / 1024 / 1024} MB 上限,请先拆分再入库");

        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => ExtractPdf(path),
            ".docx" => ExtractDocx(path),
            ".csv" => ExtractCsv(path),
            ".html" or ".htm" => HtmlToText(ReadTextSmart(path)),
            ".txt" or ".md" or ".log" or ".json" or ".xml" or ".yaml" or ".yml"
                or ".ini" or ".conf" or ".config" => ReadTextSmart(path),
            _ => throw new InvalidOperationException(
                $"不支持的格式: {ext}(支持 {string.Join("/", SupportedExtensions.Select(e => e.TrimStart('.')))})"),
        };
    }

    /// <summary>内容指纹(SHA256)。入库去重:同内容重复导入只留一份。</summary>
    public static string ContentHash(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    /// <summary>
    /// 智能读文本:BOM 优先;无 BOM 先按严格 UTF-8 试,解不出来再回退 GB18030。
    ///
    /// 【为什么需要它】运维资料常见 Windows 中文 ANSI(GBK)导出的日志/文档,
    /// 硬按 UTF-8 读会整篇乱码 —— 乱码入库后检索永远命中不了,比读不出来更糟。
    /// </summary>
    internal static string ReadTextSmart(string path)
    {
        var bytes = File.ReadAllBytes(path);

        // BOM 是最权威的信号,先看它。
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);

        // 无 BOM:严格 UTF-8(遇非法序列直接抛)。能通过就是真 UTF-8。
        try
        {
            return new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            // 不是合法 UTF-8 → 大概率是中文 ANSI。GB18030 是 GBK/GB2312 的超集。
            return Encoding.GetEncoding("GB18030").GetString(bytes);
        }
    }

    private static string ExtractPdf(string path)
    {
        using var document = PdfDocument.Open(path);
        var builder = new StringBuilder();
        foreach (var page in document.GetPages())
        {
            builder.AppendLine(page.Text);
        }

        var text = builder.ToString();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("该 PDF 没有可提取的文本(可能是扫描版,暂不支持图片 OCR)");
        return text;
    }

    /// <summary>
    /// docx 就是一个 zip:word/document.xml 里 w:p 是段落、w:t 是文本。
    /// 只取正文,不碰页眉页脚批注 —— 知识库要的是内容,不是排版。
    /// </summary>
    private static string ExtractDocx(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var entry = archive.GetEntry("word/document.xml")
            ?? throw new InvalidOperationException("不是有效的 docx 文件(缺少 word/document.xml)");

        using var stream = entry.Open();
        var xml = XDocument.Load(stream);
        XNamespace w = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

        var builder = new StringBuilder();
        foreach (var paragraph in xml.Descendants(w + "p"))
        {
            foreach (var node in paragraph.Descendants())
            {
                if (node.Name == w + "t")
                    builder.Append(node.Value);
                else if (node.Name == w + "tab")
                    builder.Append('\t');
                else if (node.Name == w + "br")
                    builder.AppendLine();
            }
            builder.AppendLine();
        }

        var text = builder.ToString();
        if (string.IsNullOrWhiteSpace(text))
            throw new InvalidOperationException("该 docx 没有正文文本");
        return text;
    }

    /// <summary>
    /// csv 按行转文本:单元格用「 | 」分隔,检索时列名与值都能命中。
    /// 引号感知 —— 带引号字段里的逗号/换行不再被当成列分隔/行结束。
    /// </summary>
    private static string ExtractCsv(string path)
    {
        var rows = ParseCsv(ReadTextSmart(path));
        return string.Join("\n", rows.Select(row => string.Join(" | ", row)));
    }

    /// <summary>
    /// 引号感知的 CSV 解析:双引号包裹的字段里可以有逗号与换行,
    /// 字段内两个双引号("")表示一个字面引号。返回行 × 列。
    /// </summary>
    internal static List<string[]> ParseCsv(string text)
    {
        var rows = new List<string[]>();
        var row = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        void EndField()
        {
            row.Add(field.ToString());
            field.Clear();
        }

        void EndRow()
        {
            EndField();
            // 整行空(尾换行造成的空行)不进结果。
            if (row.Count > 1 || row[0].Length > 0)
                rows.Add(row.ToArray());
            row = new List<string>();
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"')
                {
                    // 两个连续引号 = 一个字面引号;否则引号段结束。
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
            }
            else if (c == ',')
            {
                EndField();
            }
            else if (c is '\r' or '\n')
            {
                // \r\n 当一个换行处理。
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    i++;
                EndRow();
            }
            else
            {
                field.Append(c);
            }
        }

        // 收尾:最后一行没有尾换行也要落。
        if (field.Length > 0 || row.Count > 0)
            EndRow();

        return rows;
    }

    /// <summary>html → 文本:去 script/style 整块,去标签,解码实体,折叠空白。</summary>
    private static string HtmlToText(string html)
    {
        var noScript = Regex.Replace(html, "<(script|style)[^>]*>.*?</\\1>", " ",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        // 块级标签换成换行,保住段落结构,其余标签换成空格。
        var blocks = Regex.Replace(noScript, "</(p|div|li|tr|h[1-6]|br)>", "\n", RegexOptions.IgnoreCase);
        var noTags = Regex.Replace(blocks, "<[^>]+>", " ");
        var decoded = System.Net.WebUtility.HtmlDecode(noTags);
        return Regex.Replace(decoded, @"[ \t]+", " ");
    }
}
