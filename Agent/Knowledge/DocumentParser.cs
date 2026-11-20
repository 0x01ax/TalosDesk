using System.IO;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using UglyToad.PdfPig;

namespace TalosDesk.Agent.Knowledge;

/// <summary>
/// 上传资料 → 纯文本。全格式支持:
/// txt/md/log/json 直读;csv 按行转文本;PDF 走 PdfPig;docx 自解 zip+XML(零依赖)。
/// 解析失败抛带原因的异常,由管理窗口显示给用户。
/// </summary>
public static class DocumentParser
{
    public static readonly string[] SupportedExtensions =
        { ".txt", ".md", ".log", ".csv", ".json", ".pdf", ".docx" };

    /// <summary>文件选择器的过滤串。</summary>
    public const string FileDialogFilter =
        "支持的资料|*.txt;*.md;*.log;*.csv;*.json;*.pdf;*.docx|所有文件|*.*";

    public static string ExtractText(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => ExtractPdf(path),
            ".docx" => ExtractDocx(path),
            ".csv" => ExtractCsv(path),
            ".txt" or ".md" or ".log" or ".json" => File.ReadAllText(path, Encoding.UTF8),
            _ => throw new InvalidOperationException($"不支持的格式: {ext}(支持 txt/md/log/csv/json/pdf/docx)"),
        };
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

    /// <summary>csv 按行转文本:单元格用「 | 」分隔,检索时列名与值都能命中。</summary>
    private static string ExtractCsv(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        return string.Join("\n", lines.Select(line => line.Replace(",", " | ")));
    }
}