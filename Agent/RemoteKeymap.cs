namespace TalosDesk.Agent;

/// <summary>
/// 智能体 → X11 keysym 的键位翻译。纯函数,单独钉测试。
///
/// 模型给的是「ctrl+alt+del」这种组合键文本和要敲的字符串,
/// 这里翻成 IRemoteSession.SendKey 认的 keysym 序列。
/// </summary>
public static class RemoteKeymap
{
    public const int ShiftL = 0xFFE1;
    public const int CtrlL = 0xFFE3;
    public const int AltL = 0xFFE9;
    public const int WinL = 0xFFEB;
    public const int Return = 0xFF0D;

    /// <summary>
    /// 拆组合键:修饰键列表 + 主键。主键为 0 表示没解析出来。
    /// 只认 '+' 分隔(文档里写清楚),大小写不敏感。
    /// </summary>
    public static (List<int> Modifiers, int Main) ParseCombo(string combo)
    {
        var modifiers = new List<int>();
        var main = 0;

        foreach (var raw in combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var token = raw.ToLowerInvariant();
            switch (token)
            {
                case "ctrl" or "control": modifiers.Add(CtrlL); continue;
                case "alt": modifiers.Add(AltL); continue;
                case "shift": modifiers.Add(ShiftL); continue;
                case "win" or "super" or "meta" or "cmd": modifiers.Add(WinL); continue;
            }

            var key = NamedKey(token);
            if (key != 0)
            {
                main = key;
                continue;
            }

            if (raw.Length == 1)
            {
                var (sym, needShift) = CharToKeysym(raw[0]);
                // 显式写了 shift 又敲大写时不重复追加修饰键。
                if (needShift && !modifiers.Contains(ShiftL))
                    modifiers.Add(ShiftL);
                main = sym;
            }
        }

        return (modifiers, main);
    }

    private static int NamedKey(string token) => token switch
    {
        "enter" or "return" => Return,
        "esc" or "escape" => 0xFF1B,
        "tab" => 0xFF09,
        "space" => 0x20,
        "backspace" => 0xFF08,
        "delete" or "del" => 0xFF9F,
        "insert" or "ins" => 0xFF63,
        "home" => 0xFF50,
        "end" => 0xFF57,
        "pageup" or "pgup" => 0xFF55,
        "pagedown" or "pgdn" => 0xFF56,
        "up" => 0xFF52,
        "down" => 0xFF54,
        "left" => 0xFF51,
        "right" => 0xFF53,
        "printscreen" or "prtsc" => 0xFF61,
        "apps" or "menu" => 0xFF67,
        "capslock" => 0xFFE5,
        _ when token.Length >= 2 && token[0] == 'f' && int.TryParse(token[1..], out var n) && n is >= 1 and <= 12
            => 0xFFBE + n - 1,
        _ => 0,
    };

    // Shift 态符号 → 底键。US 布局;远端布局不同时由服务端翻译。
    private const string ShiftedSymbols = "!@#$%^&*()_+{}|:\"<>?~";
    private const string BaseSymbols = "1234567890-=[]\\;',./`";

    /// <summary>
    /// 单个字符 → keysym + 是否要按 Shift。
    /// 非 ASCII 走 X11 的 Unicode keysym(0x01000000 | 码点),中文也能敲。
    /// </summary>
    public static (int Keysym, bool NeedShift) CharToKeysym(char c)
    {
        if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            return (c, false);

        if (c is >= 'A' and <= 'Z')
            return (char.ToLowerInvariant(c), true);

        var shifted = ShiftedSymbols.IndexOf(c);
        if (shifted >= 0)
            return (BaseSymbols[shifted], true);

        return c switch
        {
            '\n' or '\r' => (Return, false),
            '\t' => (0xFF09, false),
            ' ' => (0x20, false),
            _ when c < 0x80 => (c, false),
            _ => (0x01000000 | c, false),
        };
    }
}