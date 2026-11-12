"""判定 resize 之后画布右侧那一条是不是「老帧的残留」。

做法:拿 resize 之前的画面和之后的画面,比一比 resize 后画面右侧那条
(旧画布宽度 - 新画布宽度)的内容,跟之前画面同一块区域是不是一模一样。

一模一样 = 那条根本没被重画,是老帧留下来的脏像素。

用法: python tools/check-stale.py <改之前的png> <改之后的png> <旧宽> <新宽>
"""
import sys
import importlib.util
from pathlib import Path

_spec = importlib.util.spec_from_file_location(
    "analyze_resize", Path(__file__).with_name("analyze-resize.py"))
_mod = importlib.util.module_from_spec(_spec)
_spec.loader.exec_module(_mod)
read_png = _mod.read_png


def main():
    before_path, after_path = sys.argv[1], sys.argv[2]
    old_w, new_w = int(sys.argv[3]), int(sys.argv[4])

    bw, bh, bc, bpx = read_png(before_path)
    aw, ah, ac, apx = read_png(after_path)
    print(f'before {bw}x{bh}   after {aw}x{ah}')

    if aw != old_w:
        print(f'! after canvas width is {aw}, not old width {old_w} -- already fixed shape')
        return 0

    band = old_w - new_w
    print(f'extra {band} columns on the right (new canvas only reaches {new_w})')

    same = 0
    diff = 0
    for y in range(0, min(bh, ah), 3):
        for x in range(new_w, old_w):
            bi = (y * bw + x) * bc
            ai = (y * aw + x) * ac
            if bpx[bi:bi + 3] == apx[ai:ai + 3]:
                same += 1
            else:
                diff += 1

    total = same + diff
    if total == 0:
        return 0

    print(f'  same region before vs after: identical {same}/{total} = {same / total:.1%}')
    if same / total > 0.5:
        print('  -> VERDICT: right band is OLD-FRAME residue, never repainted (the bug)')
    else:
        print('  -> VERDICT: right band was repainted, not residue')


if __name__ == '__main__':
    main()
