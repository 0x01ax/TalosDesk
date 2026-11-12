using System.Text;

namespace TalosDesk.Terminal;

/// <summary>
/// 一格屏幕。颜色 0 表示「跟随主题默认」,渲染层据此换成主题色。
/// <see cref="Ch"/> 为 '\0' 表示这是宽字符的后半格,不画。
/// </summary>
public readonly struct Cell
{
    public readonly char Ch;
    public readonly uint Fg;
    public readonly uint Bg;
    public readonly bool Inverse;

    public Cell(char ch, uint fg = 0, uint bg = 0, bool inverse = false)
    {
        Ch = ch;
        Fg = fg;
        Bg = bg;
        Inverse = inverse;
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
    private bool _bold;
    private bool _inverse;

    private readonly List<Cell[]> _history = new(MaxHistory);

    private State _state = State.Ground;
    private readonly StringBuilder _param = new(32);
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private char[] _chars = new char[4096];
    private int _savedX;
    private int _savedY;

    public int Revision { get; private set; }

    public int Cols => _cols;
    public int Rows => _rows;
    public int CursorX => _x;
    public int CursorY => _y;
    public int HistoryCount => _history.Count;
    public int TotalRows => _history.Count + _rows;

    public VtScreen(int cols, int rows)
    {
        _cols = Math.Max(2, cols);
        _rows = Math.Max(2, rows);
        _cells = NewGrid(_cols * _rows);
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

        _cells = next;
        _cols = cols;
        _rows = rows;
        _x = Math.Clamp(_x, 0, cols - 1);
        _y = Math.Clamp(_y, 0, rows - 1);
        Revision++;
    }

    /// <summary>清屏。默认连历史一起清(切会话时用),保持会话内换命令不清历史。</summary>
    public void Reset(bool clearHistory = true)
    {
        Array.Fill(_cells, Cell.Blank);
        _x = 0;
        _y = 0;
        _state = State.Ground;
        _param.Clear();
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

        var needed = bytes.Length + 8;
        if (_chars.Length < needed)
            _chars = new char[needed];

        // Decoder 是有状态的:多字节字符被切在两次读取之间时能接上。
        var produced = _decoder.GetChars(bytes, _chars.AsSpan(), flush: false);
        for (var i = 0; i < produced; i++)
            FeedChar(_chars[i]);

        Revision++;
    }

    public ReadOnlySpan<Cell> RowAt(int absoluteRow)
    {
        if (absoluteRow < 0)
            return ReadOnlySpan<Cell>.Empty;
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
                break;
            case State.Charset:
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
                break;
            case '\b':
                if (_x > 0)
                    _x--;
                break;
            case '\t':
                _x = Math.Min(_cols - 1, (_x / 8 + 1) * 8);
                break;
            case '\a':
            case '\0':
            case '\x7f':
                break;
            default:
                if (c < ' ')
                    break;
                Put(c);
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
                _state = State.Osc;
                break;
            case '(':
            case ')':
            case '*':
            case '+':
            case '#':
            case '%':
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
                if (_y == 0)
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

    /// <summary>OSC 里是窗口标题、超链接这类信息,屏幕不关心,整段丢掉。</summary>
    private void Osc(char c)
    {
        if (c == '\a')
        {
            _state = State.Ground;
            return;
        }

        if (c == '\x1b')
            _state = State.OscEsc;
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
        // 私有模式(?25h 这类)只影响渲染与输入协议,先整体忽略。
        var isPrivate = raw.Length > 0 && (raw[0] is '?' or '>' or '=' or '<');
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
            case 'S':
                ScrollUp();
                break;
            case 'T':
                ScrollDown();
                break;
            case 'm':
                ApplySgr(parts);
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
        _bold = false;
        _inverse = false;
    }

    private void ApplySgr(string[] parts)
    {
        if (parts.Length == 0)
        {
            ResetAttributes();
            return;
        }

        for (var i = 0; i < parts.Length; i++)
        {
            var code = parts[i].Length == 0 ? 0 : (int.TryParse(parts[i], out var v) ? v : 0);

            if (code == 38 || code == 48)
            {
                if (!TryExtendedColor(parts, ref i, out var color))
                    break;
                if (code == 38)
                    _fg = color;
                else
                    _bg = color;
                continue;
            }

            switch (code)
            {
                case 0:
                    ResetAttributes();
                    break;
                case 1:
                    _bold = true;
                    break;
                case 22:
                    _bold = false;
                    break;
                case 7:
                    _inverse = true;
                    break;
                case 27:
                    _inverse = false;
                    break;
                case >= 30 and <= 37:
                    // 粗体把 8 色提亮一档,这是传统终端的约定。
                    _fg = AnsiColor((_bold ? 8 : 0) + (code - 30));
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
            // 宽字符放不下最后一列:先换行,再整字落到下一行,避免半个字。
            _x = 0;
            LineFeed();
        }

        _cells[_y * _cols + _x] = new Cell(c, _fg, _bg, _inverse);
        if (width == 2 && _x + 1 < _cols)
            _cells[_y * _cols + _x + 1] = Cell.Continuation;

        _x += width;
        if (_x >= _cols)
        {
            _x = 0;
            LineFeed();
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

    private void LineFeed()
    {
        if (_y >= _rows - 1)
            ScrollUp();
        else
            _y++;
    }

    private void ScrollUp()
    {
        PushHistory();
        Array.Copy(_cells, _cols, _cells, 0, _cols * (_rows - 1));
        Array.Fill(_cells, Cell.Blank, _cols * (_rows - 1), _cols);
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
        Array.Copy(_cells, 0, _cells, _cols, _cols * (_rows - 1));
        Array.Fill(_cells, Cell.Blank, 0, _cols);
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
                // 只清回滚,不动屏幕 —— 与 xterm 的 ED 3 一致。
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

    private void InsertLines(int count)
    {
        count = Math.Min(count, _rows - _y);
        var tail = (_rows - _y - count) * _cols;
        Array.Copy(_cells, _y * _cols, _cells, (_y + count) * _cols, tail);
        Array.Fill(_cells, Cell.Blank, _y * _cols, count * _cols);
    }

    private void DeleteLines(int count)
    {
        count = Math.Min(count, _rows - _y);
        var tail = (_rows - _y - count) * _cols;
        Array.Copy(_cells, (_y + count) * _cols, _cells, _y * _cols, tail);
        Array.Fill(_cells, Cell.Blank, (_rows - count) * _cols, count * _cols);
    }
}
