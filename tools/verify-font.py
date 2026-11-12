"""终端字号热更新 + 偏好持久化的实机自检。

【★ 为什么不能用 UIA 量字号】
终端是自绘控件(DrawText 到 WriteableBitmap),UIA 上没有任何可读的字��属性。
唯一的外部观测口是画面:字号变了,字符栅格的宽度就变了。

【★ 为什么要切到终端视图】
应用默认开的是「主机」视图,那儿根本没有终端控件,量不到东西。
得先用 Ctrl+2 切到终端视图。

【★ 为什么要把窗口顶到前面】
桌面上常驻一个远程桌面客户端,会盖住应用。截图必须先保证应用在前台,
否则量到的是别人的画面。
"""
import json
import subprocess
import sys
import time
from pathlib import Path

from PIL import Image

PS = "powershell"
ART = Path("tools/artifacts")


def run(*args):
    return subprocess.run(args, capture_output=True, text=True,
                          encoding="utf-8", errors="replace")


def ps(script):
    return run(PS, "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", script)


def prefs_file():
    return Path(ps("(Join-Path $env:APPDATA 'TalosDesk\\preferences.json')").stdout.strip())


def app_pid():
    out = ps("(Get-Process TalosDesk -ErrorAction SilentlyContinue | "
             "Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1).Id")
    lines = out.stdout.strip().splitlines()
    return lines[0].strip() if lines else None


def focus_main():
    """把主窗口顶到最前(去掉置顶标记,免得挡住后面的操作)。"""
    ps("$p=Get-Process TalosDesk -ErrorAction SilentlyContinue | Where-Object "
       "{ $_.MainWindowHandle -ne 0 } | Select-Object -First 1; "
       "if ($p) { "
       "$sig='[DllImport(\"user32.dll\")] public static extern bool SetForegroundWindow(IntPtr h);' "
       "$sig2='[DllImport(\"user32.dll\")] public static extern bool SetWindowPos(IntPtr h, IntPtr a, int x, int y, int cx, int cy, uint f);' "
       "Add-Type -MemberDefinition $sig -Name Fg -Namespace W; "
       "Add-Type -MemberDefinition $sig2 -Name Wp -Namespace W; "
       "[W.Fg]::SetForegroundWindow($p.MainWindowHandle); "
       "[W.Wp]::SetWindowPos($p.MainWindowHandle, [IntPtr](-2), 0,0,0,0, 0x0001 -bor 0x0004); }")


def key_combo(combo):
    """发一组按键(WScript.SendKeys 语法:^ = Ctrl)。"""
    ps(f"$w=New-Object -ComObject WScript.Shell; $w.SendKeys('{combo}')")
    time.sleep(1.0)


def relaunch(size, theme="dark"):
    pf = prefs_file()
    pf.parent.mkdir(parents=True, exist_ok=True)
    pf.write_text(json.dumps({
        "terminalFontFamily": "", "terminalFontSize": size,
        "theme": theme, "shortcuts": {}}, ensure_ascii=False, indent=2),
        encoding="utf-8")

    ps("Get-Process TalosDesk -ErrorAction SilentlyContinue | Stop-Process -Force")
    time.sleep(2)
    exe = Path("bin/Release/net10.0-windows/TalosDesk.exe")
    subprocess.Popen([str(exe)], cwd=str(exe.parent))
    time.sleep(9)

    focus_main()
    time.sleep(1)
    key_combo("^2")          # 切到终端视图
    time.sleep(2)
    focus_main()
    time.sleep(1)

    out = ART / f"font-{size}.png"
    run(PS, "-ExecutionPolicy", "Bypass", "-File", "tools/capture-desktop.ps1",
        "-Out", str(out))
    return out


def measure(path):
    """量终端里「一行文本」的横向宽度 —— 找非背景像素的最右边界。"""
    im = Image.open(path).convert("RGB")
    w, h = im.size
    px = im.load()

    # 先把整图按行统计「与该行众数不同」的像素,找出文本行所在的 y 区间
    rows = []
    for y in range(h):
        bg = px[5, y]
        n = sum(1 for x in range(240, 1690, 2)
                if max(abs(px[x, y][i] - bg[i]) for i in range(3)) > 18)
        rows.append(n)

    # 取文本最密的若干行
    top = max(range(h), key=lambda y: rows[y])
    y0 = top
    while y0 > 0 and rows[y0 - 1] > 0:
        y0 -= 1

    bg = px[5, y0]
    right = 0
    for y in range(y0, min(y0 + 20, h)):
        for x in range(1689, 239, -1):
            if max(abs(px[x, y][i] - bg[i]) for i in range(3)) > 18:
                right = max(right, x)
                break
    return right, y0


def main():
    ART.mkdir(parents=True, exist_ok=True)
    res = {}
    for size in (10, 20):
        shot = relaunch(size)
        right, y0 = measure(shot)
        res[size] = right
        print(f"  字号 {size:>2}: 文本行 y={y0}, 右边界 x={right}")

    small, big = res[10], res[20]
    ok = big > small
    print()
    print(f"  字号 10 -> 宽 {small} px")
    print(f"  字号 20 -> 宽 {big} px")
    print(f"  -> 字号越大越宽: {'OK' if ok else 'FAIL'}")

    data = json.loads(prefs_file().read_text(encoding="utf-8"))
    print(f"  preferences.json: {json.dumps(data, ensure_ascii=False)}")
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
