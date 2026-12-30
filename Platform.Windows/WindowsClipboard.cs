using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using TalosDesk.TalosLink;

namespace TalosDesk.PlatformSupport;

/// <summary>工作进程所在交互会话内的系统剪贴板文本读写（CF_UNICODETEXT）。</summary>
internal sealed class WindowsClipboard : ITalosHostClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x2;

    public string? GetText()
    {
        if (!TryOpen()) return null;
        try
        {
            var handle = GetClipboardData(CfUnicodeText);
            if (handle == 0) return null;
            var pointer = GlobalLock(handle);
            if (pointer == 0) return null;
            try { return Marshal.PtrToStringUni(pointer); }
            finally { GlobalUnlock(handle); }
        }
        finally { CloseClipboard(); }
    }

    public void SetText(string text)
    {
        if (!TryOpen()) throw new InvalidOperationException("剪贴板正被其他程序占用");
        try
        {
            if (!EmptyClipboard()) throw new Win32Exception(Marshal.GetLastWin32Error());
            var bytes = Encoding.Unicode.GetBytes(text);
            var handle = GlobalAlloc(GmemMoveable, (nuint)(bytes.Length + 2));
            if (handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
            var transferred = false;
            try
            {
                var pointer = GlobalLock(handle);
                if (pointer == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                try
                {
                    Marshal.Copy(bytes, 0, pointer, bytes.Length);
                    Marshal.WriteInt16(pointer, bytes.Length, 0);
                }
                finally { GlobalUnlock(handle); }
                if (SetClipboardData(CfUnicodeText, handle) == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
                transferred = true;
            }
            finally { if (!transferred) GlobalFree(handle); }
        }
        finally { CloseClipboard(); }
    }

    /// <summary>剪贴板常被其他程序瞬时占用：短暂重试避免一次失败就丢同步。</summary>
    private static bool TryOpen()
    {
        for (var i = 0; i < 5; i++)
        {
            if (OpenClipboard(0)) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool CloseClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern bool EmptyClipboard();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint GetClipboardData(uint format);
    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetClipboardData(uint format, nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalAlloc(uint flags, nuint bytes);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalLock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GlobalUnlock(nint memory);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern nint GlobalFree(nint memory);
}
