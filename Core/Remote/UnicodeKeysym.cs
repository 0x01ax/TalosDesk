namespace TalosDesk.Remote;

/// <summary>
/// 单个字符 → X11 keysym(注入文本用),与具体 UI 框架无关。
///
/// 可打印 ASCII / Latin-1 的 keysym 和码点同值,直接用;其余走 X11 的
/// Unicode keysym(0x01000000 | 码点)—— 中文、表情这类没有物理键位的字符
/// 在 VNC 里只能这样送,服务端会把它映射到对应字符。
/// 控制字符返回 0:它们该走键位通道(Enter/Tab),不能当文本再发一遍。
/// </summary>
internal static class UnicodeKeysym
{
    /// <summary>返回 0 表示这个字符不能当文本发。</summary>
    public static int FromChar(int codepoint)
    {
        if (codepoint < 0x20 || codepoint is >= 0x7F and <= 0x9F)
            return 0;
        return codepoint <= 0xFF ? codepoint : 0x01000000 | codepoint;
    }
}
