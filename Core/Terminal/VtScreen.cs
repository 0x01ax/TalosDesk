using System.Text;

namespace TalosDesk.Terminal;

/// <summary>
/// 一格的字体属性(位标志)。
///
/// 【为什么要单独存,而不是解析时就烘进颜色】
/// 粗体在传统终端里还有一层含义:把 8 基础色提亮一档。
/// 但如果解析时就把颜色改成亮色,<c>\x1b[1;31m</c> 和 <c>\x1b[31;1m</c>
/// 会得到不同结果,<c>\x1b[22m</c> 关掉粗体后颜色也变不回来。
/// 所以颜色永远存原始下标,粗体单独记一位,渲染时再合起来算。
/// </summary>
[Flags]
public enum CellFlags : byte
{
    None = 0,
    Bold = 1 << 0,
    Dim = 1 << 1,
    Italic = 1 << 2,
    Underline = 1 << 3,
    Strike = 1 << 4,
    Conceal = 1 << 5,
}

/// <summary>
/// 一格屏幕。颜色 0 表示「跟随主题默认」,渲染层据此换成主题色。
/// <see cref="Ch"/> 为 '\0' 表示这是宽字符的后半格,不画。
/// </summary>
public readonly struct Cell
{
    // 【字段按对齐大小排列】uint 在前、char/byte 在后,整个结构 12 字节。
    // 原来 char 在头会多出 2 字节对齐填充变成 16 字节:回滚历史每行一个数组,
    // 200 列时一整屏 102KB 还会落进 LOH;缩到 12 字节后省 1/4 且回到小对象堆。
    public readonly uint Fg;
    public readonly uint Bg;
    public readonly char Ch;
    public readonly CellFlags Flags;
    public readonly bool Inverse;

    public Cell(char ch, uint fg = 0, uint bg = 0, bool inverse = false, CellFlags flags = CellFlags.None)
    {
        Ch = ch;
        Fg = fg;
        Bg = bg;
        Inverse = inverse;
        Flags = flags;
    }

    public static readonly Cell Blank = new(' ');
    public static readonly Cell Continuation = new('\0');

    public bool IsContinuation => Ch == '\0';
}

/// <summary>
/// VT 屏幕缓冲 + 回滚历史。
///
/// 控制序列只实现「让 shell 与常见 TUI 正常显示」所需的那部分:
/// 光标定位、清屏清行、插入删除、滚屏、SGR 颜色、保存恢复光标。
/// 鼠标上报、括号粘贴、同步刷新这类交互协议不在这里做。
/// </summary>
public sealed class VtScreen
{
    /// <summary>历史行上限。终端只是「能往回翻」,不是日志库,再多就该落文件了。</summary>
    private const int MaxHistory = 5000;

    private enum State
    {
        Ground,
        Esc,
        Csi,
        Osc,
        OscEsc,
        Dcs,
        DcsEsc,
        Charset,
    }

    // Linux 终端的 16 色在深色背景下的常用取值,与主题保持同一色系。
    //
    // 【★ 这里存的是「调色板下标」,不是最终 RGB】
    // 以前 SGR 颜色在解析时就烘成了 RGB 存进格子,渲染时直接用。
    // 那样一来 ANSI 的白色(0xFFFFFF)就固定是白的 —— 换到浅色主题,
    // 白字画在白底上,整屏看不见东西。
    //
    // 所以这里存下标,渲染时才去当前主题的调色板里取色。
    // 主题一换,已经画在屏幕上的内容也跟着变 —— 这才是换主题该有的样子。
    private static readonly uint[] Ansi =
    {
        0x1C1F26, 0xE06C75, 0x98C379, 0xE5C07B, 0x61AFEF, 0xC678DD, 0x56B6C2, 0xD7DAE0,
        0x5C6370, 0xFF7B86, 0xB5E890, 0xFFD68A, 0x7CC4FF, 0xDDA0F0, 0x6FD6E0, 0xFFFFFF,
    };

    /// <summary>
    /// 标記「这个颜色是调色板下标,不是直接 RGB」的高位。
    ///
    /// 真彩(38;2;r;g;b)和 256 色的立方部分都是直接 RGB,不带这个标记。
    /// </summary>
    private const uint AnsiFlag = 0x8000_0000;

    /// <summary>把 16 色里的下标编码成「带标记的颜色值」。</summary>
    public static uint AnsiColor(int index) => AnsiFlag | (uint)index;

    /// <summary>这个颜色值是不是「16 色调色板下标」。</summary>
    public static bool IsAnsiColor(uint color) => (color & AnsiFlag) != 0;

    /// <summary>取出调色板下标。</summary>
    public static int AnsiIndex(uint color) => (int)(color & ~AnsiFlag);

    /// <summary>16 色调色板的下标 → RGB(不含标记)。</summary>
    public static uint AnsiRgb(int index) => Ansi[index];

    private Cell[] _cells = Array.Empty<Cell>();
    private int _cols = 80;
    private int _rows = 24;
    private int _x;
    private int _y;

    private uint _fg;
    private uint _bg;
    private CellFlags _flags;
    private bool _inverse;

    private readonly List<Cell[]> _history = new(MaxHistory);

    // ---- 备用屏(vim / less / top 全屏 TUI 用 ?1049h 切进来)----
    //
    // 不实现它的话,vim 直接画在主屏上:滚动历史被刷成 vim 的界面碎片,
    // 退出时 :q 的最后画面留在屏上跟 shell 提示符叠在一起。
    // 备用屏是一张独立空白网格:进入时换过去、滚屏不落历史;
    // 退出时换回主网格,连进入前的光标位置一起还原。
    private Cell[]? _mainCells;
    private bool _altScreen;
    private int _altEnterX;
    private int _altEnterY;

    private State _state = State.Ground;
    private readonly StringBuilder _param = new(32);
    private readonly StringBuilder _osc = new(128);
    private readonly StringBuilder _dcs = new(64);
    private readonly TerminalTextDecoder _textDecoder = new();
    private char[] _chars = new char[4096];
    private int _savedX;
    private int _savedY;

    // ---- 滚动区(DECSTBM ␛[r)----
    //
    // vim/less/top 会把上下边界设成「正文区」,让滚屏不碰状态栏。
    // 不认这条命令时它们照样发,结果就是滚屏把状态栏一起推走,画面看着像花屏。
    // 默认整屏,所以没设过边界的程序行为与以前完全一致。
    private int _scrollTop;
    private int _scrollBottom;

    /// <summary>DECAWM(?7):关掉时写到最后一列不换行,停在原格覆盖。</summary>
    private bool _autowrap = true;

    // ---- 字符集(␛( 0 = DEC 特殊图形集)----
    //
    // ncurses 在 TERM=xterm-256color 下画边框走的是这套「借 ASCII 画线」的老约定:
    // ␛(0 之后 lqqk 就是 ┌──┐。不认它,apt/dialog/mc 的边框全变成一串字母。
    private char _charsetSlot;
    private bool _g0Graphics;
    private bool _g1Graphics;
    private bool _shiftOut;

    public int Revision { get; private set; }

    public int Cols => _cols;
    public int Rows => _rows;
    public int CursorX => _x;
    public int CursorY => _y;

    /// <summary>备用屏里不回滚历史(vim 画面不该进回滚),所以历史行数报 0。</summary>
    public int HistoryCount => _altScreen ? 0 : _history.Count;
    public int TotalRows => HistoryCount + _rows;
    public bool AltScreen => _altScreen;

    /// <summary>DECCKM(?1h):置真时光标键走应用模式(SS3),vim 里方向键靠它。</summary>
    public bool ApplicationCursorKeys { get; private set; }

    /// <summary>?25l 藏光标:全屏 TUI 自己画界面,真光标 blinking 在中间很碍眼。</summary>
    public bool CursorVisible { get; private set; } = true;

    /// <summary>?2004h:粘贴要包 200~/201~,vim 插入模式才不会被自动缩进搞成楼梯。</summary>
    public bool BracketedPaste { get; private set; }

    // ---- 鼠标上报(xterm 协议,vim 的 mouse / less 的点击全靠它)----
    //
    // 1000 只报按下/抬起,1002 加拖拽,1003 连空手移动也报,1006 换 SGR 编码。
    // 应用没开上报时鼠标归终端自己(选区/回滚),开了才翻译成序列发给对端。
    public bool MouseClicks { get; private set; }
    public bool MouseDrag { get; private set; }
    public bool MouseAnyMove { get; private set; }
    public bool MouseSgr { get; private set; }

    /// <summary>DECSCUSR(CSI Ps SP q)的光标形状:vim 切插入模式会把它改成竖条。</summary>
    public int CursorShape { get; private set; } = 0;

    /// <summary>
    /// 对端查询的应答出口(CPR/DA/OSC 颜色/DECRQSS)。
    ///
    /// vim 启动会连发 ␛[6n、␛[>c、␛]10;?、␛P$q 一串查询:不应答的话它的
    /// 真彩/光标形状探测只能干等超时,表现出来就是「进 vim 卡一下」。
    /// </summary>
    public event Action<string>? Reply;

    /// <summary>
    /// 可打印文本钩子:会话日志录制走这里。只含可见字符与换行,不含 VT 序列 ——
    /// 录下来的是能直接读的明文日志,不是裸字节流。每批 Feed 触发一次;
    /// 没人订阅时不采集,零开销。
    /// </summary>
    public event Action<string>? TextWritten;
    private StringBuilder? _capture;

    /// <summary>
    /// shell 报了它自己的工作目录(OSC 7)。文件面板据此跟着 <c>cd</c> 走。
    ///
    /// 【谁会报】
    /// 这是对端的事:bash 要看 PROMPT_COMMAND、zsh 靠 chpwd 钩子、部分 tmux/sshd 会替它转发。
    /// 不报就什么都不发生 —— 屏幕照旧,面板停在原地,不会为了这个往用户 shell 里塞东西
    /// (那种注入会在终端上显示出来,等于每次开窗都打扰一次)。
    /// </summary>
    public event Action<string>? WorkingDirectory;

    /// <summary>OSC 10/11 颜色查询的应答值(RGB),宿主按当前主题填。</summary>
    public uint DefaultForeground { get; set; } = 0xD7DAE0;
    public uint DefaultBackground { get; set; } = 0x282C34;

    public VtScreen(int cols, int rows)
    {
        _cols = Math.Max(2, cols);
        _rows = Math.Max(2, rows);
        _cells = NewGrid(_cols * _rows);
        _scrollBottom = _rows - 1;
    }

    private static Cell[] NewGrid(int count)
    {
        var cells = new Cell[count];
        Array.Fill(cells, Cell.Blank);
        return cells;
    }

    public void Resize(int cols, int rows)
    {
        cols = Math.Max(2, cols);
        rows = Math.Max(2, rows);
        if (cols == _cols && rows == _rows)
            return;

        var next = NewGrid(cols * rows);
        var copyRows = Math.Min(rows, _rows);
        var copyCols = Math.Min(cols, _cols);
        for (var y = 0; y < copyRows; y++)
            Array.Copy(_cells, y * _cols, next, y * cols, copyCols);

        // 备用屏期间主网格也要跟着新尺寸重建,不然退出备用屏时格子数对不上。
        if (_altScreen && _mainCells is { } main)
        {
            var nextMain = NewGrid(cols * rows);
            for (var y = 0; y < copyRows; y++)
                Array.Copy(main, y * _cols, nextMain, y * cols, copyCols);
            _mainCells = nextMain;
        }

        _cells = next;
        _cols = cols;
        _rows = rows;
        // 尺寸一变,旧边界可能比新屏还高,一律恢复整屏 —— 否则滚屏会写到格子外面。
        _scrollTop = 0;
        _scrollBottom = rows - 1;
        _x = Math.Clamp(_x, 0, cols - 1);
        _y = Math.Clamp(_y, 0, rows - 1);
        Revision++;
    }

    /// <summary>清屏。默认连历史一起清(切会话时用),保持会话内换命令不清历史。</summary>
    public void Reset(bool clearHistory = true)
    {
        LeaveAltScreen(false);
        ApplicationCursorKeys = false;
        CursorVisible = true;
        BracketedPaste = false;
        MouseClicks = false;
        MouseDrag = false;
        MouseAnyMove = false;
        MouseSgr = false;
        CursorShape = 0;
        _autowrap = true;
        _scrollTop = 0;
        _scrollBottom = _rows - 1;
        _g0Graphics = false;
        _g1Graphics = false;
        _shiftOut = false;
        Array.Fill(_cells, Cell.Blank);
        _x = 0;
        _y = 0;
        _state = State.Ground;
        _param.Clear();
        _textDecoder.Reset();
        _savedX = 0;
        _savedY = 0;
        ResetAttributes();
        if (clearHistory)
            _history.Clear();
        Revision++;
    }

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return;

        var needed = bytes.Length + 16;
        if (_chars.Length < needed)
            _chars = new char[needed];

        // 有状态解码:UTF-8 跨包续接;网络设备 GBK 中文输出自动识别回退,避免满屏 U+FFFD。
        var produced = _textDecoder.Decode(bytes, _chars.AsSpan());
        var sink = TextWritten;
        _capture = sink is null ? null : new StringBuilder(produced);
        for (var i = 0; i < produced; i++)
            FeedChar(_chars[i]);
        if (sink is not null && _capture is { Length: > 0 } captured)
            sink(captured.ToString());
        _capture = null;

        Revision++;
    }

    public ReadOnlySpan<Cell> RowAt(int absoluteRow)
    {
        if (absoluteRow < 0)
            return ReadOnlySpan<Cell>.Empty;
        if (_altScreen)
        {
            // 备用屏没有历史:绝对行号就是屏内行号。
            return absoluteRow >= _rows ? ReadOnlySpan<Cell>.Empty : _cells.AsSpan(absoluteRow * _cols, _cols);
        }
        if (absoluteRow < _history.Count)
            return _history[absoluteRow];
        var live = absoluteRow - _history.Count;
        if (live >= _rows)
            return ReadOnlySpan<Cell>.Empty;
        return _cells.AsSpan(live * _cols, _cols);
    }

    /// <summary>取某一行的可见文本,用于复制。行尾空白裁掉。</summary>
    public string RowText(int absoluteRow)
    {
        var row = RowAt(absoluteRow);
        if (row.IsEmpty)
            return string.Empty;

        var sb = new StringBuilder(row.Length);
        foreach (var cell in row)
        {
            if (cell.IsContinuation)
                continue;
            sb.Append(cell.Ch);
        }

        var end = sb.Length;
        while (end > 0 && sb[end - 1] == ' ')
            end--;
        sb.Length = end;
        return sb.ToString();
    }

    private void FeedChar(char c)
    {
        switch (_state)
        {
            case State.Ground:
                Ground(c);
                break;
            case State.Esc:
                Esc(c);
                break;
            case State.Csi:
                Csi(c);
                break;
            case State.Osc:
                Osc(c);
                break;
            case State.OscEsc:
                _state = c == '\\' ? State.Ground : (c == '\x1b' ? State.OscEsc : State.Osc);
                if (_state == State.Ground)
                    FinishOsc();
                break;
            case State.Dcs:
                Dcs(c);
                break;
            case State.DcsEsc:
                if (c == '\\')
                {
                    FinishDcs();
                    _state = State.Ground;
                }
                else
                {
                    _state = c == '\x1b' ? State.DcsEsc : State.Dcs;
                }
                break;
            case State.Charset:
                ApplyCharset(c);
                _state = State.Ground;
                break;
        }
    }

    private void Ground(char c)
    {
        switch (c)
        {
            case '\x1b':
                _state = State.Esc;
                break;
            case '\r':
                _x = 0;
                break;
            case '\n':
                LineFeed();
                _capture?.Append('\n');
                break;
            case '\b':
                if (_x > 0)
                    _x--;
                break;
            case '\t':
                _x = Math.Min(_cols - 1, (_x / 8 + 1) * 8);
                _capture?.Append('\t');
                break;
            case '\a':
            case '\0':
            case '\x7f':
                break;
            case '\x0e': // SO:后续输出走 G1
                _shiftOut = true;
                break;
            case '\x0f': // SI:切回 G0
                _shiftOut = false;
                break;
            default:
                if (c < ' ')
                    break;
                // 图形字符集把 ASCII 可打印区借去画线:先翻成 Unicode 再落格。
                var printable = GraphicsChar(c);
                _capture?.Append(printable);
                Put(printable);
                break;
        }
    }

    private void Esc(char c)
    {
        switch (c)
        {
            case '[':
                _param.Clear();
                _state = State.Csi;
                break;
            case ']':
                _osc.Clear();
                _state = State.Osc;
                break;
            case 'P':
                _dcs.Clear();
                _state = State.Dcs;
                break;
            case '(':
            case ')':
            case '*':
            case '+':
            case '#':
            case '%':
                // 记下是哪个 G 集被指定:␛( 0 是 G0 换成 DEC 特殊图形集(制表线),
                // ␛( B 又换回 ASCII。槽位不记下来就分不出这两个。
                _charsetSlot = c;
                _state = State.Charset;
                break;
            case '7':
                _savedX = _x;
                _savedY = _y;
                _state = State.Ground;
                break;
            case '8':
                _x = Math.Clamp(_savedX, 0, _cols - 1);
                _y = Math.Clamp(_savedY, 0, _rows - 1);
                _state = State.Ground;
                break;
            case 'D':
                LineFeed();
                _state = State.Ground;
                break;
            case 'E':
                _x = 0;
                LineFeed();
                _state = State.Ground;
                break;
            case 'M':
                // RI:在滚动区顶行再上移就是整区下滚。
                if (_y == _scrollTop)
                    ScrollDown();
                else
                    _y--;
                _state = State.Ground;
                break;
            case 'c':
                Reset();
                break;
            default:
                _state = State.Ground;
                break;
        }
    }

    /// <summary>
    /// OSC 里是窗口标题、超链接这类信息,屏幕不关心;但 10/11/12 带 ? 的是
    /// 前景/背景/光标颜色查询,不应答 vim 的真彩探测就会干等超时。
    /// </summary>
    private void Osc(char c)
    {
        if (c == '\a')
        {
            FinishOsc();
            _state = State.Ground;
            return;
        }

        if (c == '\x1b')
        {
            _state = State.OscEsc;
            return;
        }

        // 上限按 URI 放宽:窗口标题很短,但 OSC 7 带着整条路径,
        // 256 会把长目录截断,截断后的路径拿去列目录必然失败。
        if (_osc.Length < 2048)
            _osc.Append(c);
    }

    private void FinishOsc()
    {
        var payload = _osc.ToString();
        _osc.Clear();

        // OSC 7 是「当前目录」,和下面那串颜色查询毫无关系 —— 先分流,
        // 免得它的 "7;" 前缀被当成未知参数白白丢掉。
        if (payload.StartsWith("7;", StringComparison.Ordinal))
        {
            if (FileUriPath(payload[2..]) is { } directory)
                WorkingDirectory?.Invoke(directory);
            return;
        }

        var semi = payload.IndexOf(';');
        if (semi <= 0 || semi == payload.Length - 1 || payload[(semi + 1)..] != "?")
            return;

        var rgb = payload[..semi] switch
        {
            "10" => DefaultForeground,
            "11" => DefaultBackground,
            "12" => DefaultForeground,
            _ => (uint?)null,
        };
        if (rgb is not { } value)
            return;

        Reply?.Invoke($"\x1b]{payload[..semi]};rgb:{(value >> 16) & 0xFF:x4}/{(value >> 8) & 0xFF:x4}/{value & 0xFF:x4}\x07");
    }

    /// <summary>
    /// OSC 7 的 <c>file://host/path</c> → 远端绝对路径。
    ///
    /// 【只认 file 方案】规范允许别的 scheme,但那不是文件路径,
    /// 拿去列目录只会得到一串失败 —— 不如当作没收到。
    ///
    /// 【要还原 %xx】shell 报的是转义过的 URI,真实目录名里可能有空格、中文。
    ///
    /// 【要统一尾斜杠】面板拿这个值跟「当前路径」比对去重,
    /// 带不带尾斜杠得是同一个字符串,否则同一个目录会被当成新目录反复刷新。
    /// </summary>
    private static string? FileUriPath(string uri)
    {
        const string Scheme = "file://";
        if (!uri.StartsWith(Scheme, StringComparison.OrdinalIgnoreCase))
            return null;

        // file://host/path:host 可以是空的(本机),第一个 '/' 之后才是路径。
        var rest = uri[Scheme.Length..];
        var slash = rest.IndexOf('/');
        if (slash < 0)
            return null;

        string path;
        try
        {
            path = Uri.UnescapeDataString(rest[slash..]);
        }
        catch (UriFormatException)
        {
            return null;
        }

        if (path.Length == 0 || path[0] != '/')
            return null;

        path = path.TrimEnd('/');
        return path.Length == 0 ? "/" : path;
    }

    /// <summary>DCS 只服务 DECRQSS(␛P$q …␛\):vim 用它问光标形状/边距。</summary>
    private void Dcs(char c)
    {
        if (c == '\x1b')
        {
            _state = State.DcsEsc;
            return;
        }

        if (_dcs.Length < 64)
            _dcs.Append(c);
    }

    private void FinishDcs()
    {
        var payload = _dcs.ToString();
        _dcs.Clear();

        if (!payload.StartsWith("$q", StringComparison.Ordinal))
            return;

        var reply = payload[2..] switch
        {
            // DECRQSS 的 Pt 带控制序列的中间字符:DECSCUSR 是「SP q」。
            " q" or "q" => $"\x1bP1$r{CursorShape} q\x1b\\",
            "m" => "\x1bP1$r0m\x1b\\",
            "r" => $"\x1bP1$r{_scrollTop + 1};{_scrollBottom + 1}r\x1b\\",
            _ => null,
        };
        if (reply is not null)
            Reply?.Invoke(reply);
        else
            Reply?.Invoke("\x1bP0$r\x1b\\");
    }

    private void Csi(char c)
    {
        if (c is >= '\x20' and <= '\x3f')
        {
            if (_param.Length < 96)
                _param.Append(c);
            return;
        }

        if (c is >= '\x40' and <= '\x7e')
        {
            ExecuteCsi(c, _param.ToString());
            _param.Clear();
            _state = State.Ground;
            return;
        }

        // 非法中间字符:整条序列作废,避免把后面正常输出也吞掉。
        _param.Clear();
        _state = State.Ground;
    }

    private void ExecuteCsi(char final, string raw)
    {
        // 私有模式(?25h 这类)只影响渲染与输入协议,以前整体忽略 ——
        // vim/less 全靠 ?1049/?25/?2004 这几条活,忽略就是「vim 不好用」的一半原因。
        var isPrivate = raw.Length > 0 && (raw[0] is '?' or '>' or '=' or '<');
        var marker = isPrivate ? raw[0] : '\0';
        if (isPrivate)
            raw = raw[1..];

        var parts = raw.Length == 0 ? Array.Empty<string>() : raw.Split(';');

        int Arg(int index, int fallback = 1)
        {
            if (index >= parts.Length)
                return fallback;
            var s = parts[index];
            if (s.Length == 0)
                return fallback;
            return int.TryParse(s, out var v) ? v : fallback;
        }

        int Count(int index) => Math.Max(1, Arg(index));

        switch (final)
        {
            case 'h' when isPrivate:
                foreach (var p in parts) ApplyPrivateMode(p, true);
                return;
            case 'l' when isPrivate:
                foreach (var p in parts) ApplyPrivateMode(p, false);
                return;
            case 'H':
            case 'f':
                _y = Math.Clamp(Math.Max(1, Arg(0)) - 1, 0, _rows - 1);
                _x = Math.Clamp(Math.Max(1, Arg(1)) - 1, 0, _cols - 1);
                break;
            case 'A':
                _y = Math.Max(0, _y - Count(0));
                break;
            case 'B':
                _y = Math.Min(_rows - 1, _y + Count(0));
                break;
            case 'C':
                _x = Math.Min(_cols - 1, _x + Count(0));
                break;
            case 'D':
                _x = Math.Max(0, _x - Count(0));
                break;
            case 'E':
                _y = Math.Min(_rows - 1, _y + Count(0));
                _x = 0;
                break;
            case 'F':
                _y = Math.Max(0, _y - Count(0));
                _x = 0;
                break;
            case 'G':
            case '`':
                _x = Math.Clamp(Math.Max(1, Arg(0)) - 1, 0, _cols - 1);
                break;
            case 'd':
                _y = Math.Clamp(Math.Max(1, Arg(0)) - 1, 0, _rows - 1);
                break;
            case 'J':
                EraseDisplay(Arg(0, 0));
                break;
            case 'K':
                EraseLine(Arg(0, 0));
                break;
            case 'X':
                EraseChars(Count(0));
                break;
            case 'P':
                DeleteChars(Count(0));
                break;
            case '@':
                InsertChars(Count(0));
                break;
            case 'L':
                InsertLines(Count(0));
                break;
            case 'M':
                DeleteLines(Count(0));
                break;
            case 'r' when !isPrivate:
                // DECSTBM:上下滚动边界。不传参就是恢复整屏。光标跟着回左上角。
                var top = Math.Clamp(Math.Max(1, Arg(0)) - 1, 0, _rows - 2);
                var bottom = Math.Clamp(Arg(1, _rows) - 1, top + 1, _rows - 1);
                _scrollTop = top;
                _scrollBottom = bottom;
                _x = 0;
                _y = _scrollTop;
                break;
            case 's' when !isPrivate: // SCOSC:与 ␛7 共用同一组存位
                _savedX = _x;
                _savedY = _y;
                break;
            case 'u' when !isPrivate: // SCORC
                _x = Math.Clamp(_savedX, 0, _cols - 1);
                _y = Math.Clamp(_savedY, 0, _rows - 1);
                break;
            case 'b': // REP:把上一格字符再重复几次
                RepeatLastChar(Count(0));
                break;
            case 'S':
                ScrollUp();
                break;
            case 'T':
                ScrollDown();
                break;
            case 'm':
                ApplySgr(raw);
                break;
            case 'n': // 设备状态查询:5=状态 OK,6=光标位置报告(CPR)
                if (!isPrivate && Arg(0, 0) == 6)
                    Reply?.Invoke($"\x1b[{_y + 1};{_x + 1}R");
                else if (!isPrivate && Arg(0, 0) == 5)
                    Reply?.Invoke("\x1b[0n");
                break;
            case 'c': // 设备属性查询:DA1(裸 c)/ DA2(>c),vim 靠它认终端
                if (marker == '>')
                    Reply?.Invoke("\x1b[>1;95;0c");
                else if (marker == '\0')
                    Reply?.Invoke("\x1b[?62;1;2;6;9c");
                break;
            case 'q' when raw.EndsWith(' '): // DECSCUSR:CSI Ps SP q 光标形状
                CursorShape = Arg(0, 0);
                break;
            default:
                break;
        }
    }

    // ---- SGR ----

    private void ResetAttributes()
    {
        _fg = 0;
        _bg = 0;
        _flags = CellFlags.None;
        _inverse = false;
    }

    /// <summary>
    /// SGR(CSI … m)。两种写法都要认:
    ///   · 分号形式 38;5;196 —— 最常见的
    ///   · 冒号子参数 38:5:196、38:2::r:g:b、4:3 —— kitty/vim/新版 coreutils 会发
    ///
    /// 【认不出的参数只跳过,不能整条重置】
    /// 以前解析失败一律当成 0(重置),于是一台机器只要有一条我们不认识的 SGR,
    /// 前面的颜色就被抹掉,看起来像「这个系统上颜色全丢了」—— Ubuntu 上尤其明显。
    /// 按 ECMA-48,未知参数本来就该忽略。
    /// </summary>
    private void ApplySgr(string raw)
    {
        if (raw.Length == 0)
        {
            ResetAttributes();
            return;
        }

        var groups = raw.Split(';');
        for (var i = 0; i < groups.Length; i++)
        {
            var sub = groups[i].Split(':');
            // 空参数按 0 算(CSI m 与 CSI 0 m 等价);非数字一律跳过。
            var code = sub[0].Length == 0 ? 0 : (int.TryParse(sub[0], out var v) ? v : -1);
            if (code < 0)
                continue;

            if (code is 38 or 48)
            {
                uint color;
                if (sub.Length > 1)
                {
                    if (!TryColonColor(sub, out color))
                        continue;
                }
                else if (!TryExtendedColor(groups, ref i, out color))
                {
                    break;
                }

                if (code == 38)
                    _fg = color;
                else
                    _bg = color;
                continue;
            }

            // 4:3 是「弯线下划线」;子参数样式的我们不画,但下划线本身得开。
            if (code == 4 && sub.Length > 1)
            {
                var style = sub[1].Length == 0 ? 1 : (int.TryParse(sub[1], out var s) ? s : 1);
                if (style == 0)
                    _flags &= ~CellFlags.Underline;
                else
                    _flags |= CellFlags.Underline;
                continue;
            }

            switch (code)
            {
                case 0:
                    ResetAttributes();
                    break;
                // 1-9 是「开」,22-29 是对应的「关」。成对处理,漏一个就会出现
                // 「颜色关不掉」这种看起来像花屏的 bug。
                case 1:
                    _flags |= CellFlags.Bold;
                    break;
                case 2:
                    _flags |= CellFlags.Dim;
                    break;
                case 3:
                    _flags |= CellFlags.Italic;
                    break;
                case 4:
                case 21: // 双下划线按单下划线画
                    _flags |= CellFlags.Underline;
                    break;
                case 5:
                case 6: // 闪烁:终端里一律不闪,当普通文字
                    break;
                case 7:
                    _inverse = true;
                    break;
                case 8:
                    _flags |= CellFlags.Conceal;
                    break;
                case 9:
                    _flags |= CellFlags.Strike;
                    break;
                case 22:
                    _flags &= ~(CellFlags.Bold | CellFlags.Dim);
                    break;
                case 23:
                    _flags &= ~CellFlags.Italic;
                    break;
                case 24:
                    _flags &= ~CellFlags.Underline;
                    break;
                case 25:
                    break;
                case 27:
                    _inverse = false;
                    break;
                case 28:
                    _flags &= ~CellFlags.Conceal;
                    break;
                case 29:
                    _flags &= ~CellFlags.Strike;
                    break;
                case >= 30 and <= 37:
                    // 只存基础下标;粗体提亮在渲染时叠加,和 SGR 的先后顺序无关。
                    _fg = AnsiColor(code - 30);
                    break;
                case 39:
                    _fg = 0;
                    break;
                case >= 40 and <= 47:
                    _bg = AnsiColor(code - 40);
                    break;
                case 49:
                    _bg = 0;
                    break;
                case >= 90 and <= 97:
                    _fg = AnsiColor(8 + (code - 90));
                    break;
                case >= 100 and <= 107:
                    _bg = AnsiColor(8 + (code - 100));
                    break;
            }
        }
    }

    /// <summary>
    /// 冒号写法的扩展色:「38:5:n」与「38:2:r:g:b」。
    /// 真彩还有「38:2::r:g:b」这种带色彩空间占位的写法(sub[2] 为空),两种都认。
    /// </summary>
    private static bool TryColonColor(string[] sub, out uint color)
    {
        color = 0;
        if (sub.Length < 2 || !int.TryParse(sub[1], out var mode))
            return false;

        if (mode == 5)
        {
            if (sub.Length < 3 || !int.TryParse(sub[2], out var n))
                return false;
            color = Palette256(n);
            return true;
        }

        if (mode != 2 || sub.Length < 4)
            return false;

        var start = sub[2].Length == 0 ? 3 : 2;
        if (sub.Length < start + 3
            || !int.TryParse(sub[start], out var r)
            || !int.TryParse(sub[start + 1], out var g)
            || !int.TryParse(sub[start + 2], out var b))
            return false;

        color = Rgb(r, g, b);
        return true;
    }

    /// <summary>38;5;n(256 色)与 38;2;r;g;b(真彩)。</summary>
    private static bool TryExtendedColor(string[] parts, ref int index, out uint color)
    {
        color = 0;
        if (index + 1 >= parts.Length)
            return false;

        if (!int.TryParse(parts[index + 1], out var mode))
            return false;

        if (mode == 5)
        {
            if (index + 2 >= parts.Length || !int.TryParse(parts[index + 2], out var n))
                return false;
            color = Palette256(n);
            index += 2;
            return true;
        }

        if (mode == 2 && index + 4 < parts.Length
            && int.TryParse(parts[index + 2], out var r)
            && int.TryParse(parts[index + 3], out var g)
            && int.TryParse(parts[index + 4], out var b))
        {
            color = Rgb(r, g, b);
            index += 4;
            return true;
        }

        return false;
    }

    private static uint Palette256(int n)
    {
        if (n < 0)
            return 0;
        // 前 16 个走调色板下标,后面的立方/灰阶是算出来的固定 RGB。
        if (n < 16)
            return AnsiColor(n);
        if (n < 232)
        {
            n -= 16;
            return Rgb(Level(n / 36), Level(n % 36 / 6), Level(n % 6));
        }

        var gray = 8 + (n - 232) * 10;
        return Rgb(gray, gray, gray);
    }

    private static int Level(int v) => v == 0 ? 0 : 55 + v * 40;

    private static uint Rgb(int r, int g, int b) =>
        (uint)((Math.Clamp(r, 0, 255) << 16) | (Math.Clamp(g, 0, 255) << 8) | Math.Clamp(b, 0, 255));

    // ---- 写入 ----

    private void Put(char c)
    {
        var width = DisplayWidth(c);
        if (width == 2 && _x == _cols - 1)
        {
            if (!_autowrap)
                return; // 关掉自动换行时最后一列放不下宽字符:寯可整字丢,也不能凭空多一行

            // 宽字符放不下最后一列:先换行,再整字落到下一行,避免半个字。
            _x = 0;
            LineFeed();
        }

        _cells[_y * _cols + _x] = new Cell(c, _fg, _bg, _inverse, _flags);
        if (width == 2 && _x + 1 < _cols)
            _cells[_y * _cols + _x + 1] = Cell.Continuation;

        _x += width;
        if (_x >= _cols)
        {
            if (_autowrap)
            {
                _x = 0;
                LineFeed();
            }
            else
            {
                // ?7l:写到最后一列就钉在那里,后面的字覆盖它。
                _x = _cols - 1;
            }
        }
    }

    /// <summary>终端显示宽度:中日韩与全角标点占两格。</summary>
    private static int DisplayWidth(char c) => c switch
    {
        >= '\u1100' and <= '\u115f' => 2,
        >= '\u2e80' and <= '\ua4cf' => 2,
        >= '\uac00' and <= '\ud7a3' => 2,
        >= '\uf900' and <= '\ufaff' => 2,
        >= '\ufe30' and <= '\ufe6f' => 2,
        >= '\uff00' and <= '\uff60' => 2,
        >= '\uffe0' and <= '\uffe6' => 2,
        _ => 1,
    };

    /// <summary>
    /// ␛( / ␛) 后面的设计符:只有 '0' 是 DEC 特殊图形集,
    /// 其余(B、A、U 这些)都按普通 ASCII 处理。
    /// </summary>
    private void ApplyCharset(char designator)
    {
        var graphics = designator == '0';
        switch (_charsetSlot)
        {
            case '(':
                _g0Graphics = graphics;
                break;
            case ')':
                _g1Graphics = graphics;
                break;
        }
    }

    /// <summary>
    /// DEC Special Graphics:DEC 把 0x60-0x7E 这一段可打印 ASCII 借去画制表线,
    /// 所以 ␛(0 之后的 lqqk 在屏上应该是 ┌──┐。
    /// 表里没有的字符原样返回。
    /// </summary>
    private char GraphicsChar(char c)
    {
        if (c < '`' || c > '~' || !(_shiftOut ? _g1Graphics : _g0Graphics))
            return c;

        return c switch
        {
            '`' => '◆',
            'a' => '▒',
            'f' => '°',
            'g' => '±',
            'j' => '┘',
            'k' => '┐',
            'l' => '┌',
            'm' => '└',
            'n' => '┼',
            'o' => '⎺',
            'p' => '⎻',
            'q' => '─',
            'r' => '⎼',
            's' => '⎽',
            't' => '├',
            'u' => '┤',
            'v' => '┴',
            'w' => '┬',
            'x' => '│',
            'y' => '≤',
            'z' => '≥',
            '{' => 'π',
            '|' => '≠',
            '}' => '£',
            '~' => '·',
            _ => c,
        };
    }

    /// <summary>CSI Ps b(REP):把上一格字符再重复几次,少数 TUI 用它画横线。</summary>
    private void RepeatLastChar(int count)
    {
        if (_x <= 0 || _y < 0 || _y >= _rows)
            return;

        var last = _cells[_y * _cols + _x - 1];
        if (last.IsContinuation)
            return;

        for (var i = 0; i < count; i++)
            Put(last.Ch);
    }

    private void LineFeed()
    {
        if (_y == _scrollBottom)
        {
            ScrollUp();
            return;
        }

        // 越出滚动区下边界时不再下移:光标停在屏底,不滚屏。
        if (_y < _rows - 1)
            _y++;
    }

    /// <summary>
    /// 滚动区里整体上滚一行。滚动区由 DECSTBM 定,默认整屏。
    /// 只有整屏滚才进回滚历史:局部滚动区里滚的是 TUI 的半屏,不该污染回滚。
    /// </summary>
    private void ScrollUp()
    {
        // 备用屏(vim 画面)滚屏不进回滚历史,否则退出后回滚里全是 TUI 碎片。
        if (!_altScreen && _scrollTop == 0 && _scrollBottom == _rows - 1)
            PushHistory();

        var start = _scrollTop * _cols;
        var span = (_scrollBottom - _scrollTop) * _cols;
        if (span > 0)
            Array.Copy(_cells, start + _cols, _cells, start, span);
        Array.Fill(_cells, Cell.Blank, _scrollBottom * _cols, _cols);
    }

    // ---- 私有模式 ----

    /// <summary>
    /// 只认全屏 TUI 必需的那几个私有模式,其余(鼠标上报/同步刷新这类)继续忽略。
    /// 参数可能是 "1049" 也可能是带分号的复合形式,逐个套。
    /// </summary>
    private void ApplyPrivateMode(string param, bool on)
    {
        if (!int.TryParse(param, out var mode))
            return;

        switch (mode)
        {
            case 1: // DECCKM:光标键应用模式
                ApplicationCursorKeys = on;
                break;
            case 7: // DECAWM:自动换行
                _autowrap = on;
                break;
            case 25: // 光标可见性
                CursorVisible = on;
                break;
            case 47:
            case 1047:
            case 1049: // 备用屏(1049 带存/恢光标)
                if (on)
                    EnterAltScreen(mode == 1049);
                else
                    LeaveAltScreen(mode == 1049);
                break;
            case 2004: // 括号粘贴
                BracketedPaste = on;
                break;
            case 1000: // 鼠标点击上报
                MouseClicks = on;
                break;
            case 1002: // 加拖拽
                MouseDrag = on;
                break;
            case 1003: // 加空手移动
                MouseAnyMove = on;
                break;
            case 1006: // SGR 编码
                MouseSgr = on;
                break;
        }
    }

    private void EnterAltScreen(bool saveCursor)
    {
        if (_altScreen)
            return;

        if (saveCursor)
        {
            _altEnterX = _x;
            _altEnterY = _y;
        }

        _mainCells = _cells;
        _cells = NewGrid(_cols * _rows);
        _altScreen = true;
        if (saveCursor)
        {
            _x = 0;
            _y = 0;
        }

        Revision++;
    }

    private void LeaveAltScreen(bool restoreCursor)
    {
        if (!_altScreen || _mainCells is null)
            return;

        _cells = _mainCells;
        _mainCells = null;
        _altScreen = false;
        if (restoreCursor)
        {
            _x = Math.Clamp(_altEnterX, 0, _cols - 1);
            _y = Math.Clamp(_altEnterY, 0, _rows - 1);
        }

        Revision++;
    }

    private void PushHistory()
    {
        var row = new Cell[_cols];
        Array.Copy(_cells, 0, row, 0, _cols);
        _history.Add(row);
        if (_history.Count > MaxHistory)
            _history.RemoveRange(0, _history.Count - MaxHistory);
    }

    private void ScrollDown()
    {
        var start = _scrollTop * _cols;
        var span = (_scrollBottom - _scrollTop) * _cols;
        if (span > 0)
            Array.Copy(_cells, start, _cells, start + _cols, span);
        Array.Fill(_cells, Cell.Blank, start, _cols);
    }

    private void EraseDisplay(int mode)
    {
        switch (mode)
        {
            case 1:
                Array.Fill(_cells, Cell.Blank, 0, _y * _cols + _x + 1);
                break;
            case 2:
                Array.Fill(_cells, Cell.Blank);
                break;
            case 3:
                // 只清回滚,不动屏幕 —— 与 xterm 的 ED 3 一致。备用屏没历史可清。
                if (!_altScreen)
                    _history.Clear();
                break;
            default:
                Array.Fill(_cells, Cell.Blank, _y * _cols + _x, _cols * _rows - (_y * _cols + _x));
                break;
        }
    }

    private void EraseLine(int mode)
    {
        var start = _y * _cols;
        switch (mode)
        {
            case 1:
                Array.Fill(_cells, Cell.Blank, start, _x + 1);
                break;
            case 2:
                Array.Fill(_cells, Cell.Blank, start, _cols);
                break;
            default:
                Array.Fill(_cells, Cell.Blank, start + _x, _cols - _x);
                break;
        }
    }

    private void EraseChars(int count)
    {
        Array.Fill(_cells, Cell.Blank, _y * _cols + _x, Math.Min(count, _cols - _x));
    }

    private void DeleteChars(int count)
    {
        var start = _y * _cols + _x;
        var span = _cols - _x;
        count = Math.Min(count, span);
        Array.Copy(_cells, start + count, _cells, start, span - count);
        Array.Fill(_cells, Cell.Blank, _y * _cols + _cols - count, count);
    }

    private void InsertChars(int count)
    {
        var start = _y * _cols + _x;
        var span = _cols - _x;
        count = Math.Min(count, span);
        Array.Copy(_cells, start, _cells, start + count, span - count);
        Array.Fill(_cells, Cell.Blank, start, count);
    }

    /// <summary>IL:在光标行插入空行。只在滚动区内生效 —— 否则会把状态栏顶下去。</summary>
    private void InsertLines(int count)
    {
        if (_y < _scrollTop || _y > _scrollBottom)
            return;

        count = Math.Min(count, _scrollBottom - _y + 1);
        var tail = (_scrollBottom - _y + 1 - count) * _cols;
        Array.Copy(_cells, _y * _cols, _cells, (_y + count) * _cols, tail);
        Array.Fill(_cells, Cell.Blank, _y * _cols, count * _cols);
    }

    /// <summary>DL:删除光标行。同样只动滚动区。</summary>
    private void DeleteLines(int count)
    {
        if (_y < _scrollTop || _y > _scrollBottom)
            return;

        count = Math.Min(count, _scrollBottom - _y + 1);
        var tail = (_scrollBottom - _y + 1 - count) * _cols;
        Array.Copy(_cells, (_y + count) * _cols, _cells, _y * _cols, tail);
        Array.Fill(_cells, Cell.Blank, (_scrollBottom - count + 1) * _cols, count * _cols);
    }
}
