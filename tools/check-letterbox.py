"""比较两张窗口截图:找出 RDP 画面块的包围盒,看有没有上下留白。

判据:画面块是「有内容」的区域,四周的黑边就是留白(letterbox)。
修好之前远端分辨率没跟上,画面被缩到 0.7479,上下各留 107px 黑边;
修好之后缩放比是 1.0,留白应该是 0。

用法: python tools/check-letterbox.py <之前png> <之后png>
"""
import sys
import importlib.util
from pathlib import Path

_spec = importlib.util.spec_from_file_location(
    "analyze_resize", Path(__file__).with_name("analyze-resize.py"))
_mod = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_mod)
read_png = _mod.read_png


def content_box(path):
    w, h, c, px = read_png(path)
    top, bottom, left, right = None, None, None, None
    for y in range(h):
        row_has = False
        for x in range(0, w, 2):
            i = (y * w + x) * c
            if px[i] > 24 or px[i + 1] > 24 or px[i + 2] > 24:
                row_has = True
                break
        if row_has:
            if top is None:
                top = y
            bottom = y

    # 左右边界:只看画面块那一段行
    for x in range(w):
        col_has = False
        for y in range(top or 0, (bottom or 0) + 1, 2):
            i = (y * w + x) * c
            if px[i] > 24 or px[i + 1] > 24 or px[i + 2] > 24:
                col_has = True
                break
        if col_has:
            if left is None:
                left = x
            right = x

    return (w, h, left, top, right, bottom)


def main():
    for path in sys.argv[1:]:
        w, h, l, t, r, b = content_box(path)
        print(f'{path}')
        print(f'  窗口 {w}x{h}   有内容的区域 x={l}..{r} y={t}..{b}')
        print(f'  内容块 {r - l + 1}x{b - t + 1}')


if __name__ == '__main__':
    main()
