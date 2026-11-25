using System.IO;
using System.IO.Compression;
using System.Text;
using TalosDesk.Agent.Knowledge;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 资料解析:txt/csv 直读转换,docx 自解 zip+XML。
/// 全部用临时目录里构造的文件,测完即删。
/// </summary>
public class DocumentParserTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "talos-parser-" + Guid.NewGuid().ToString("N")[..8]);

    public DocumentParserTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, content, Encoding.UTF8);
        return path;
    }

    [Theory]
    [InlineData("note.txt")]
    [InlineData("note.md")]
    [InlineData("note.log")]
    [InlineData("note.json")]
    public void PlainFormatsReadAsIs(string name)
    {
        var path = Write(name, "第一行\n第二行");
        Assert.Equal("第一行\n第二行", DocumentParser.ExtractText(path));
    }

    [Fact]
    public void CsvCellsBecomePipeSeparatedText()
    {
        var path = Write("hosts.csv", "名称,地址\nweb-01,10.0.0.1");
        Assert.Equal("名称 | 地址\nweb-01 | 10.0.0.1", DocumentParser.ExtractText(path));
    }

    [Fact]
    public void DocxExtractsParagraphsTabsAndBreaks()
    {
        var path = Path.Combine(_dir, "manual.docx");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("""
                <?xml version="1.0" encoding="UTF-8"?>
                <w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main">
                  <w:body>
                    <w:p><w:r><w:t>重启步骤</w:t></w:r></w:p>
                    <w:p><w:r><w:t>甲</w:t><w:tab/><w:t>乙</w:t><w:br/><w:t>丙</w:t></w:r></w:p>
                  </w:body>
                </w:document>
                """);
        }

        var text = DocumentParser.ExtractText(path);

        Assert.Contains("重启步骤", text);
        Assert.Contains("甲\t乙", text);
        Assert.Contains("丙", text);
        // 段落要分行,不能糊成一坨。
        Assert.Contains("重启步骤" + Environment.NewLine, text);
    }

    [Fact]
    public void DocxWithoutDocumentXmlIsRejected()
    {
        var path = Path.Combine(_dir, "fake.docx");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
            archive.CreateEntry("别的.txt");

        var ex = Assert.Throws<InvalidOperationException>(() => DocumentParser.ExtractText(path));
        Assert.Contains("word/document.xml", ex.Message);
    }

    [Fact]
    public void EmptyDocxIsRejected()
    {
        var path = Path.Combine(_dir, "empty.docx");
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            var entry = archive.CreateEntry("word/document.xml");
            using var writer = new StreamWriter(entry.Open(), Encoding.UTF8);
            writer.Write("""<w:document xmlns:w="http://schemas.openxmlformats.org/wordprocessingml/2006/main"><w:body/></w:document>""");
        }

        Assert.Throws<InvalidOperationException>(() => DocumentParser.ExtractText(path));
    }

    [Fact]
    public void UnsupportedExtensionIsRejectedWithReason()
    {
        var path = Write("tool.exe", "二进制");
        var ex = Assert.Throws<InvalidOperationException>(() => DocumentParser.ExtractText(path));
        Assert.Contains(".exe", ex.Message);
    }

    [Fact]
    public void SupportedExtensionsCoverThePlan()
    {
        Assert.Equal(
            new[] { ".txt", ".md", ".log", ".csv", ".json", ".xml", ".yaml", ".yml",
                ".ini", ".conf", ".config", ".html", ".htm", ".pdf", ".docx" },
            DocumentParser.SupportedExtensions);
    }

    [Fact]
    public void GbkFileWithoutBomReadsAsChinese()
    {
        // 中文 Windows 导出的 ANSI(GBK)文件:无 BOM,硬按 UTF-8 读会整篇乱码。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Path.Combine(_dir, "gbk.log");
        File.WriteAllBytes(path, Encoding.GetEncoding("GB18030").GetBytes("端口转发失败"));
        Assert.Equal("端口转发失败", DocumentParser.ExtractText(path));
    }

    [Fact]
    public void CsvQuotedFieldKeepsInnerCommaAndQuote()
    {
        // 带引号字段里的逗号不是列分隔,"" 是一个字面引号。
        var path = Write("q.csv", "名称,备注\nweb-01,\"内网,主用\"\nweb-02,\"他说\"\"好\"\"\"");
        var text = DocumentParser.ExtractText(path);
        Assert.Contains("web-01 | 内网,主用", text);
        Assert.Contains("web-02 | 他说\"好\"", text);
    }

    [Fact]
    public void HtmlStripsTagsAndDecodesEntities()
    {
        var path = Write("p.html", "<html><head><style>x{}</style></head><body><p>甲&nbsp;乙</p><script>bad()</script></body></html>");
        var text = DocumentParser.ExtractText(path);
        Assert.Contains("甲", text);
        Assert.DoesNotContain("bad()", text);
        Assert.DoesNotContain("<p>", text);
    }
}