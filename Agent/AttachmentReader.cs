using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TalosDesk.Agent.Knowledge;

namespace TalosDesk.Agent;

/// <summary>对话附件:一张图或一个文本文件(日志/配置/代码都算)。</summary>
public sealed record ChatAttachment(string Path, bool IsImage)
{
    public string Name => System.IO.Path.GetFileName(Path);
}

/// <summary>
/// 附件读取:文本按 BOM / UTF-8 / GB18030 智能解码并限长;图片等比缩到 1600 宽再交给视觉模型。
/// 限长是硬约束 —— 附件进的是对话上下文,不是本地磁盘:一整份 40 MB 的日志贴进去只会把窗口顶爆。
/// </summary>
public static class AttachmentReader
{
    /// <summary>单个附件最多带多少字符进上下文(约 8k tokens)。</summary>
    public const int MaxTextChars = 24_000;

    /// <summary>文本附件文件大小上限(读进内存前先拒)。</summary>
    private const long MaxTextBytes = 8 * 1024 * 1024;

    /// <summary>图片文件大小上限;正常截图远小于它。</summary>
    private const long MaxImageBytes = 30 * 1024 * 1024;

    private static readonly string[] ImageExtensions =
        { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

    public static bool IsImage(string path) =>
        ImageExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>文本附件的扩展名白名单:抓错文件(二进制/可执行)时不至于贴一屏乱码进上下文。</summary>
    private static readonly string[] TextExtensions =
    {
        ".txt", ".log", ".md", ".csv", ".json", ".xml", ".yaml", ".yml", ".ini", ".conf",
        ".config", ".cs", ".ps1", ".bat", ".cmd", ".sh", ".py", ".go", ".js", ".ts",
        ".sql", ".html", ".htm", ".css", ".toml", ".properties", ".env",
    };

    public static bool IsText(string path) =>
        TextExtensions.Contains(System.IO.Path.GetExtension(path).ToLowerInvariant());

    /// <summary>文件选择器的过滤串。</summary>
    public const string FileDialogFilter =
        "日志与文本|*.txt;*.log;*.md;*.csv;*.json;*.xml;*.yaml;*.yml;*.ini;*.conf;*.config;*.cs;*.ps1;*.sh;*.py|"
        + "图片|*.png;*.jpg;*.jpeg;*.bmp;*.gif|所有文件|*.*";

    /// <summary>
    /// 读文本附件:大小先拒,内容再判二进制,最后智能解码 + 限长。
    /// 解不出来(比如加密/压缩包)抛带原因异常,由面板提示用户。
    /// </summary>
    public static string ReadText(string path)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxTextBytes)
            throw new InvalidOperationException(
                $"文件过大({length / 1024 / 1024} MB),文本附件上限 {MaxTextBytes / 1024 / 1024} MB");

        var bytes = File.ReadAllBytes(path);
        if (LooksBinary(bytes))
            throw new InvalidOperationException("这不是文本文件,无法作为附件发送");

        // 复用知识库那套解码:BOM 优先,无 BOM 先严格 UTF-8,失败回退 GB18030。
        var text = DocumentParser.ReadTextSmart(path);
        return Truncate(text);
    }

    /// <summary>超长截断:留前 <see cref="MaxTextChars"/> 字符并注明总量,让模型知道后面还有。</summary>
    internal static string Truncate(string text) =>
        text.Length <= MaxTextChars
            ? text
            : text[..MaxTextChars] + $"\n…(附件超长,这里只有前 {MaxTextChars:N0} 字符;原件共 {text.Length:N0} 字符)";

    /// <summary>
    /// 二进制判定:出现 NUL 直接算;控制字符超过 5% 也算。
    /// 只抽样前 4KB,大日志不用整篇扫。
    /// </summary>
    internal static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var sample = Math.Min(bytes.Length, 4096);
        if (sample == 0)
            return false;

        var weird = 0;
        for (var i = 0; i < sample; i++)
        {
            var b = bytes[i];
            if (b == 0)
                return true;
            if (b < 0x09 || (b > 0x0D && b < 0x20))
                weird++;
        }

        return weird * 20 > sample;
    }

    /// <summary>
    /// 图片解码 + 等比缩到 1600 宽以内(省 token 也省带宽),统一输出 PNG。
    /// 交给视觉模型的就是这份字节。
    /// </summary>
    public static byte[] PrepareImage(string path)
    {
        var length = new FileInfo(path).Length;
        if (length > MaxImageBytes)
            throw new InvalidOperationException(
                $"图片过大({length / 1024 / 1024} MB),上限 {MaxImageBytes / 1024 / 1024} MB");

        BitmapDecoder decoder;
        try
        {
            decoder = BitmapDecoder.Create(
                new Uri(path), BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException("这张图读不出来(格式不支持或文件已损坏)", ex);
        }

        var frame = decoder.Frames[0];
        BitmapSource output = frame;
        if (frame.PixelWidth > 1600)
        {
            var scale = 1600.0 / frame.PixelWidth;
            output = new TransformedBitmap(frame, new ScaleTransform(scale, scale));
        }

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(output));
        using var stream = new MemoryStream();
        encoder.Save(stream);
        return stream.ToArray();
    }
}
