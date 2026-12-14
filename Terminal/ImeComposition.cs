using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace TalosDesk.Terminal;

/// <summary>
/// 输入法(IME)组字接入 —— 让自绘终端也能敲中文。
///
/// 【为什么不能只靠 TextInput】
/// WPF 的组字只交给 TextBoxBase 那一系:自绘的 FrameworkElement 收不到
/// TextInputStart/Update/TextInput,<see cref="TerminalControl.OnTextInput"/> 拿得到的
/// 只有键盘直接产生的字符(英文字母、符号)。中文在终端里表现出来就是「被吞掉」:
/// 候选窗不认这个控件,选完字也没有任何东西上屏。
///
/// 【怎么接】
/// 1. <see cref="InputMethod.SetIsInputMethodSuspended"/> 挂起 WPF 自己的 IME 处理 ——
///    它那套文本存储只喂 TextBoxBase,留着只会把组字留在半路;
/// 2. 在窗口过程里接 WM_IME_*:WM_IME_COMPOSITION 带 GCS_RESULTSTR 就是「选完字」,
///    用 ImmGetCompositionStringW 取出整串,一次交给终端(与粘贴同一条路,编码都是 UTF-8);
/// 3. 每条组字消息都按终端光标位置调 ImmSetCompositionWindow —— 不定位的话
///    组字窗和候选窗会钉在窗口左上角,看着就像「输入法没反应」。
///
/// 【只管自己的焦点】
/// 焦点在助手面板、查找框这些真输入框里时这里一律让路,不碰它们的 IME。
/// </summary>
internal sealed class ImeComposition : IDisposable
{
    // imm32.h:窗口过程里的输入法消息。
    private const int WM_IME_STARTCOMPOSITION = 0x010D;
    private const int WM_IME_COMPOSITION = 0x010F;

    // imm32.h:GCS_RESULTSTR —— 组字结束后的整串(要的就是这个)。
    // 组字中途的 GCS_COMPSTR 不上屏:拼音该显示在输入法自己的组字窗里。
    private const int GCS_RESULTSTR = 0x0800;

    // imm32.h:COMPOSITIONFORM.dwStyle。CFS_POINT 表示只给一个光标点。
    private const int CFS_POINT = 0x0002;

    private readonly TerminalControl _owner;
    private HwndSource? _source;
    private bool _attached;

    internal ImeComposition(TerminalControl owner) => _owner = owner;

    /// <summary>
    /// 挂到窗口过程上。必须在控件已连到 PresentationSource 之后调(Loaded 之后即可)。
    /// 已经挂在同一个窗口上时重复调用无副作用;换了窗口(会话拖到独立窗口)会改挂到新的。
    /// </summary>
    internal void Attach()
    {
        if (PresentationSource.FromVisual(_owner) is not HwndSource source)
            return;

        if (_attached && ReferenceEquals(_source, source))
            return;

        Dispose();

        // 挂起放这儿:控件的 IME 处理由本类全权负责,与 WPF 的文本存储互不干扰。
        InputMethod.SetIsInputMethodSuspended(_owner, true);

        _source = source;
        _source.AddHook(WndProc);
        _attached = true;
    }

    public void Dispose()
    {
        if (!_attached)
            return;

        _source?.RemoveHook(WndProc);
        _source = null;
        _attached = false;
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 焦点不在终端上时组字归别人的输入框,这里一个消息都不碰。
        if (!_owner.IsKeyboardFocusWithin)
            return IntPtr.Zero;

        switch (msg)
        {
            case WM_IME_STARTCOMPOSITION:
            case WM_IME_COMPOSITION:
                MoveCompositionWindow(hwnd);
                if (msg == WM_IME_COMPOSITION && (lParam.ToInt32() & GCS_RESULTSTR) != 0)
                    Commit(hwnd);
                break;
        }

        // 不标 handled:我们自己不吃消息链,只是顺手把文本取走。
        return IntPtr.Zero;
    }

    /// <summary>选完字:整串交给终端。</summary>
    private void Commit(IntPtr hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc == IntPtr.Zero)
            return;

        try
        {
            var text = ReadString(himc, GCS_RESULTSTR);
            if (!string.IsNullOrEmpty(text))
                _owner.OnImeCommit(text);
        }
        finally
        {
            ImmReleaseContext(hwnd, himc);
        }
    }

    /// <summary>把组字窗(和跟着它的候选窗)挪到终端光标下面。</summary>
    private void MoveCompositionWindow(IntPtr hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc == IntPtr.Zero)
            return;

        try
        {
            var (x, y) = _owner.CaretPointInWindow();
            var form = new COMPOSITIONFORM
            {
                dwStyle = CFS_POINT,
                ptCurrentPos = new POINT { X = x, Y = y },
            };
            ImmSetCompositionWindow(himc, ref form);
        }
        finally
        {
            ImmReleaseContext(hwnd, himc);
        }
    }

    /// <summary>取指定的组字串(UTF-16)。空串返回 null。</summary>
    private static string? ReadString(IntPtr himc, int flags)
    {
        // 第一次问长度,第二次取内容 —— imm32 只给了这一个两段式接口。
        var length = ImmGetCompositionStringW(himc, flags, null, 0);
        if (length <= 0)
            return null;

        var buffer = new byte[length];
        var copied = ImmGetCompositionStringW(himc, flags, buffer, length);
        if (copied <= 0)
            return null;

        var text = Encoding.Unicode.GetString(buffer, 0, copied);
        return text.Length == 0 ? null : text;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    // COMPOSITIONFORM 只用到 CFS_POINT 那一段,但整块结构必须给全 ——
    // imm32 会按完整尺寸读,截断过去就是踩后面的栈。
    [StructLayout(LayoutKind.Sequential)]
    private struct COMPOSITIONFORM
    {
        public int dwStyle;
        public POINT ptCurrentPos;
        public RECT rcArea;
    }

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    private static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    private static extern int ImmGetCompositionStringW(IntPtr hIMC, int dwIndex, [Out] byte[]? lpBuf, int dwBufLen);

    [DllImport("imm32.dll")]
    private static extern bool ImmSetCompositionWindow(IntPtr hIMC, ref COMPOSITIONFORM lpCompForm);
}
