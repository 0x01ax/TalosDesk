"""把截图变成一张能「读」的字符地图。

肉眼看不了的图(没有渲染通道时)靠这个判断布局:
  · 先把像素归到若干个颜色族
  · 再打成粗网格,每个格子一个字符
  · 顺手报出明显的矩形区域(分隔线、面板边界)

用法: python tools/imgmap.py <图> [列数]
"""
import sys
from collections import Counter

from PIL import Image


def classify(r, g, b):
    """把像素归到一个颜色族。"""
    mx, mn = max(r, g, b), min(r, g, b)
    sat = mx - mn
    lum = (r * 299 + g * 587 + b * 114) // 1000

    if lum < 40:
        return ' '          # 近黑:面板底色 / 桌面底
    if sat < 18:
        if lum > 200:
            return '#'      # 白:白底窗口
        if lum > 120:
            return '='      # 中灰:浅色文字/边框
        if lum > 60:
            return '+'      # 深灰:中灰内容
        return '.'          # 暗灰
    # 有彩色
    if r > g and r > b:
        return 'R' if lum > 110 else 'r'   # 红
    if b > r and b > g:
        return 'B' if lum > 110 else 'b'   # 蓝
    if g >= r and g > b:
        return 'G' if lum > 110 else 'g'   # 绿
    return 'Y' if lum > 110 else 'y'       # 黄/青等


def build(path, cols=110):
    im = Image.open(path).convert('RGB')
    w, h = im.size
    step = max(1, w // cols)
    gw = (w + step - 1) // step
    gh = (h + step - 1) // step

    rows = []
    for gy in range(gh):
        line = ''
        for gx in range(gw):
            x0, y0 = gx * step, gy * step
            counts = Counter()
            for y in range(y0, min(y0 + step, h), max(1, step // 2)):
                for x in range(x0, min(x0 + step, w), max(1, step // 2)):
                    counts[classify(*im.getpixel((x, y)))] += 1
            line += counts.most_common(1)[0][0]
        rows.append(line)

    return im, w, h, step, rows


def regions(im, w, h):
    """报出「颜色突变的长直线」——分隔线、面板边界。"""
    px = im.load()
    out = []

    # 长竖线
    for x in range(w):
        col = [px[x, y] for y in range(0, h, 2)]
        c = Counter(col)
        top, n = c.most_common(1)[0]
        if n > len(col) * 0.85 and sum(top) > 60:
            out.append(('V', x, top, n / len(col)))

    # 长横线
    for y in range(h):
        row = [px[x, y] for x in range(0, w, 2)]
        c = Counter(row)
        top, n = c.most_common(1)[0]
        if n > len(row) * 0.85 and sum(top) > 60:
            out.append(('H', y, top, n / len(row)))

    return out


def main():
    path = sys.argv[1]
    cols = int(sys.argv[2]) if len(sys.argv) > 2 else 110

    im, w, h, step, rows = build(path, cols)
    print(f'{path}  {w}x{h}  step={step}  grid={len(rows[0])}x{len(rows)}')
    print('legend: blank=dark  .=dark-gray  +=mid  ==light  #=white  R/r=red B/b=blue G/g=green Y/y=other')
    print('-' * len(rows[0]))
    for i, line in enumerate(rows):
        print(f'{i * step:4d}|{line}')
    print('-' * len(rows[0]))

    print()
    print('dominant color overall:', end=' ')
    c = Counter(im.getpixel((x, y)) for y in range(0, h, 3) for x in range(0, w, 3))
    for k, v in c.most_common(6):
        print('%02x%02x%02x=%d' % (k[0], k[1], k[2], v), end='  ')
    print()

    print()
    print('long uniform lines (separators / panel edges):')
    for kind, pos, col, frac in regions(im, w, h):
        print('  %s at %4d  color %02x%02x%02x  %.0f%%' %
              (kind, pos, col[0], col[1], col[2], frac * 100))


if __name__ == '__main__':
    main()
