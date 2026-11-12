"""主题切换的实机验收:逐个主题点过去,每一步都取桌面像素做断言。

【★ 为什么不看截图】
截图要人眼看,颜色差一点就看漏了。这里直接取像素断言 RGB,
深/浅/高对比三套的主背景色是写死的常量,可以直接比。

【★ 为什么先摆窗口再截】
对话框必须在前台且不被主窗口盖住,否则截到的是主窗口,会误判。
"""
import subprocess
import sys
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).parent))
from dominant import close, dominant  # noqa: E402

PS = "powershell"
LEFT, TOP = 300, 200

# 主题名 -> (Unicode 码点, 期望主背景色)
THEMES = [
    ("dark", "6DF1,8272", (18, 20, 24)),
    ("light", "6D45,8272", (247, 248, 250)),
    ("contrast", "9AD8,5BF9,6BD4", (0, 0, 0)),
]


def run(*args):
    return subprocess.run(args, capture_output=True, text=True, encoding="utf-8", errors="replace")


def main():
    pid = None
    out = run(PS, "-NoProfile", "-Command",
              "(Get-Process TalosDesk -ErrorAction SilentlyContinue | "
              "Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1).Id")
    pid = out.stdout.strip().splitlines()[0].strip() if out.stdout.strip() else None
    if not pid:
        print("no TalosDesk process")
        return 2

    art = Path("tools/artifacts")
    art.mkdir(parents=True, exist_ok=True)
    desktop = art / "verify-desktop.png"
    dialog = art / "verify-dialog.png"

    failures = []
    for name, codes, want in THEMES:
        r = run(PS, "-ExecutionPolicy", "Bypass", "-File", "tools/uia-click-name.ps1",
                "-ProcessId", pid, "-Kind", "Text", "-NameCodes", codes)
        print(f"  {name}: {r.stdout.strip()}")
        time.sleep(1.5)

        run(PS, "-ExecutionPolicy", "Bypass", "-File", "tools/place-dialog.ps1",
            "-Left", str(LEFT), "-Top", str(TOP))
        time.sleep(0.8)

        run(PS, "-ExecutionPolicy", "Bypass", "-File", "tools/capture-region.ps1",
            "-Out", str(dialog), "-Left", str(LEFT), "-Top", str(TOP),
            "-Width", "620", "-Height", "560")
        run(PS, "-ExecutionPolicy", "Bypass", "-File", "tools/capture-desktop.ps1",
            "-Out", str(desktop))

        d_rgb, d_n, d_total = dominant(dialog)
        m_rgb, m_n, m_total = dominant(desktop)

        ok_d = close(d_rgb, want, tol=8)
        ok_m = close(m_rgb, want, tol=8)
        print(f"  {name}: dialog={d_rgb} ({d_n}/{d_total}) main={m_rgb} ({m_n}/{m_total}) want={want}")
        if not ok_d:
            failures.append(f"{name}: dialog {d_rgb} != {want}")
        if not ok_m:
            failures.append(f"{name}: main {m_rgb} != {want}")

    if failures:
        print("\nFAILED:")
        for f in failures:
            print("  " + f)
        return 1
    print("\nALL THEME CHECKS PASS")
    return 0


if __name__ == "__main__":
    sys.exit(main())
