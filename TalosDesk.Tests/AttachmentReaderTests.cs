using System.IO;
using System.Text;
using TalosDesk.Agent;
using Xunit;

namespace TalosDesk.Tests;

/// <summary>
/// 对话附件的读取口径:GBK 日志不许乱码、二进制不许混进上下文、超长必须截断并注明。
/// 附件进的是上下文窗口,这里的每条都是硬约束。
/// </summary>
public sealed class AttachmentReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "talos-attach-" + Guid.NewGuid().ToString("N"));

    public AttachmentReaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_dir, recursive: true);
        }
        catch (IOException)
        {
            // 临时目录清不掉不影响结论
        }
    }

    private string Write(string name, byte[] bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    [Fact]
    public void GbkLogWithoutBomReadsAsChinese()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var path = Write("agent.log", Encoding.GetEncoding("GB18030").GetBytes("端口转发失败:连接被拒绝"));

        var text = AttachmentReader.ReadText(path);

        Assert.Contains("端口转发失败", text);
    }

    [Fact]
    public void BinaryFileIsRejected()
    {
        var path = Write("blob.bin", new byte[] { 0x50, 0x4B, 0x03, 0x04, 0x00, 0x01, 0x02 });

        var ex = Assert.Throws<InvalidOperationException>(() => AttachmentReader.ReadText(path));

        Assert.Contains("不是文本文件", ex.Message);
    }

    [Fact]
    public void OversizedTextIsTruncatedWithNote()
    {
        var path = Write("big.log", Encoding.UTF8.GetBytes(new string('A', AttachmentReader.MaxTextChars + 5000)));

        var text = AttachmentReader.ReadText(path);

        Assert.StartsWith(new string('A', 100), text);
        Assert.Contains("附件超长", text);
        // 预留了说明文字的位置,长度不会正好等于上限
        Assert.InRange(text.Length, AttachmentReader.MaxTextChars, AttachmentReader.MaxTextChars + 200);
    }

    [Fact]
    public void EmptyFileIsNotTreatedAsBinary()
    {
        var path = Write("empty.log", Array.Empty<byte>());

        Assert.Equal("", AttachmentReader.ReadText(path));
    }

    [Theory]
    [InlineData("a.log", false, true)]
    [InlineData("a.PNG", true, false)]
    [InlineData("a.cs", false, true)]
    [InlineData("a.exe", false, false)]
    public void FileKindsAreClassifiedByExtension(string name, bool image, bool text)
    {
        Assert.Equal(image, AttachmentReader.IsImage(name));
        Assert.Equal(text, AttachmentReader.IsText(name));
    }
}
