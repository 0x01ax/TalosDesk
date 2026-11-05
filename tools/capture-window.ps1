# 只截应用窗口自己,不截整个桌面 —— 用于验证 UI 变更后的实际渲染。
param(
    [string]$ProcessName = 'TalosDesk',
    [string]$Out = 'window.png',
    [int]$DelayMs = 700,
    # 指了标题就截那个窗口(比如模态对话框),否则截主窗口。
    [string]$WindowTitle = ''
)

Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
using System.Text;
public static class WinCap {
    [StructLayout(LayoutKind.Sequential)]
    public struct RECT { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT r);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr param);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowTextW(IntPtr h, StringBuilder text, int count);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr param);
    public static IntPtr ByTitle(uint target, string title) {
        IntPtr found = IntPtr.Zero;
        EnumWindows((h, p) => {
            uint pid; GetWindowThreadProcessId(h, out pid);
            if (pid != target || !IsWindowVisible(h)) return true;
            var sb = new StringBuilder(256);
            GetWindowTextW(h, sb, 256);
            if (sb.ToString() == title) { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }
}
"@

$proc = Get-Process -Name $ProcessName -ErrorAction Stop | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { throw "没找到带窗口的 $ProcessName 进程" }

$hWnd = $proc.MainWindowHandle
if ($WindowTitle) {
    $hWnd = [WinCap]::ByTitle([uint32]$proc.Id, $WindowTitle)
    if ($hWnd -eq [IntPtr]::Zero) { throw "没找到标题为 $WindowTitle 的窗口" }
}
[WinCap]::ShowWindow($hWnd, 9) | Out-Null   # SW_RESTORE
[WinCap]::SetForegroundWindow($hWnd) | Out-Null
Start-Sleep -Milliseconds $DelayMs

$rect = New-Object 'WinCap+RECT'
[WinCap]::GetWindowRect($hWnd, [ref]$rect) | Out-Null
$width = $rect.Right - $rect.Left
$height = $rect.Bottom - $rect.Top
if ($width -le 0 -or $height -le 0) { throw "窗口尺寸异常: ${width}x${height}" }

$bmp = New-Object System.Drawing.Bitmap $width, $height
$gfx = [System.Drawing.Graphics]::FromImage($bmp)

# PrintWindow 抓的是窗口自己的绘制内容,不管它是否被其他窗口盖住。
# CopyFromScreen 会拿到前台窗口的像素,后台截图时会截错窗口。
$hdc = $gfx.GetHdc()
try {
    $ok = [WinCap]::PrintWindow($hWnd, $hdc, 2)   # PW_RENDERFULLCONTENT
} finally {
    $gfx.ReleaseHdc($hdc)
}

if (-not $ok) {
    Write-Warning 'PrintWindow 失败,回退到屏幕拷贝(需保证窗口在前台)'
    [WinCap]::SetForegroundWindow($hWnd) | Out-Null
    Start-Sleep -Milliseconds $DelayMs
    $gfx.CopyFromScreen($rect.Left, $rect.Top, 0, 0, $bmp.Size)
}
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)
$gfx.Dispose()
$bmp.Dispose()

"$Out  ${width}x${height}"
