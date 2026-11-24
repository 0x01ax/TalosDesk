namespace TalosDesk.Terminal;

/// <summary>
/// xterm 鼠标协议的序列编码。vim 的 :set mouse=a、less 的点击、mc 的拖拽
/// 全走这套:应用开 ?1000/?1002/?1003 之后,终端把按下/抬起/移动/滚轮翻译成
/// 序列发过去;?1006 决定用新式 SGR 还是老式三字节编码。
///
/// 【为什么单独一个文件】编码规则细(按钮位、运动位、滚轮位、坐标偏移、
/// 老式编码的 223 上限),混在控件里没法单测;纯函数摆这里,用例直接钉死。
/// </summary>
internal static class TerminalMouseSeq
{
    /// <summary>按钮号:0 左 1 中 2 右。</summary>
    public const int Left = 0;
    public const int Middle = 1;
    public const int Right = 2;

    /// <summary>
    /// 按下/抬起/移动的统一编码。col/row 是 1 起的屏内单元格坐标。
    ///
    /// motion=true 表示这是一条移动报告(按钮位要加 32);按住拖拽时
    /// button 传按住的键,空手移动(1003)传 3。
    /// </summary>
    public static string Encode(int button, bool pressed, bool motion, int col, int row, bool sgr)
    {
        var cb = button + (motion ? 32 : 0);
        if (sgr)
            return pressed || motion
                ? $"\x1b[<{cb};{col};{row}M"
                : $"\x1b[<{button};{col};{row}m";

        // 老式编码:抬起统一报 3;坐标 +32 且单字节封顶 255,即坐标上限 223。
        var legacy = motion ? cb : (pressed ? cb : 3);
        return "\x1b[M" + (char)(32 + legacy)
               + (char)(32 + Math.Clamp(col, 1, 223))
               + (char)(32 + Math.Clamp(row, 1, 223));
    }

    /// <summary>滚轮:上=64 下=65。滚轮没有「抬起」,SGR 里也用 M 结尾。</summary>
    public static string Wheel(bool up, int col, int row, bool sgr)
    {
        var cb = 64 + (up ? 0 : 1);
        if (sgr)
            return $"\x1b[<{cb};{col};{row}M";

        return "\x1b[M" + (char)(32 + cb)
               + (char)(32 + Math.Clamp(col, 1, 223))
               + (char)(32 + Math.Clamp(row, 1, 223));
    }
}
